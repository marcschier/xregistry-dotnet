// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Models;

/// <summary>Concrete properties of one Message, without payload acquisition or transport I/O.</summary>
public sealed class MessagePropertyBinding
{
    internal MessagePropertyBinding(MessageMaterializationResult definition, RegistryJson values, RegistryJson metadata)
    {
        Definition = definition;
        Values = values;
        Constraints = new(metadata);
    }

    /// <summary>The original completed definition and the provenance of its schema references.</summary>
    public MessageMaterializationResult Definition { get; }

    /// <summary>Values keyed by JSON Pointer to each declaration, not its value member.
    /// Array indexes identify individual occurrences, including duplicate header or query names.</summary>
    public RegistryJson Values { get; }

    /// <summary>The resolved declarations, including concrete array member names and protocol fields.</summary>
    public MessageDefinitionConstraints Constraints { get; }

    /// <summary>Creates the declared properties. Supply unconstrained values by declaration pointer and
    /// substitutions by variable name. All timestamp sentinels share one reading of the supplied clock.</summary>
    public static MessagePropertyBinding Create(MessageMaterializationResult definition, RegistryJson? values = null,
        RegistryJson? variables = null, TimeProvider? timeProvider = null, RegistryJsonLimits? limits = null,
        string? cloudEventsMode = null, CancellationToken cancellationToken = default) =>
        RegistryDomainRules.BindMessageProperties(definition, values, variables, timeProvider ?? TimeProvider.System,
            limits ?? new(), cloudEventsMode, cancellationToken);

    /// <summary>Checks decoded properties by declaration pointer against the supplied variable bindings.
    /// Unlike creation, validation never inserts missing properties or reads the clock.</summary>
    public static MessagePropertyBinding Validate(MessageMaterializationResult definition, RegistryJson values,
        RegistryJson? variables = null, RegistryJsonLimits? limits = null, string? cloudEventsMode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        return RegistryDomainRules.BindMessageProperties(definition, values, variables, null, limits ?? new(), cloudEventsMode, cancellationToken);
    }

    /// <summary>Encodes the ordered, raw HTTP query names and values once, without a leading question mark.</summary>
    public string GetHttpQuery()
    {
        if (!HttpProtocolSemantics.IsHttp(Constraints.Protocol))
        {
            throw new InvalidOperationException("An HTTP Message is required.");
        }
        if (Constraints.ProtocolOptions.ValueKind != JsonValueKind.Object ||
            !Constraints.ProtocolOptions.TryGetProperty("query", out var query)) { return ""; }
        var fields = new List<string>();
        foreach (var item in query.EnumerateArray())
        {
            if (!item.TryGetProperty("value", out var value)) { continue; }
            fields.Add(Uri.EscapeDataString(item.GetProperty("name").GetString()!) + "=" +
                Uri.EscapeDataString(value.GetString()!));
        }
        return string.Join('&', fields);
    }

    /// <summary>Returns the declared AMQP message-id as UInt64, Guid, owned bytes or string, or null if absent.</summary>
    public object? GetAmqpMessageId()
    {
        var property = AmqpProperty("message-id");
        if (property.ValueKind == JsonValueKind.Undefined) { return null; }
        var value = property.GetProperty("value");
        return property.GetProperty("type").GetString() switch
        {
            "ulong" => (ulong)RegistryNumber.FromElement(value).ToBigInteger(),
            "uuid" => value.GetGuid(),
            "binary" => value.GetBytesFromBase64(),
            "string" or "stringtemplate" => value.GetString(),
            _ => throw new InvalidOperationException("Unknown AMQP message-id type.")
        };
    }

    /// <summary>Returns the AMQP binary user-id, using UTF-8 for text declarations, or null if absent.</summary>
    public byte[]? GetAmqpUserId()
    {
        var property = AmqpProperty("user-id");
        if (property.ValueKind == JsonValueKind.Undefined) { return null; }
        var value = property.GetProperty("value");
        return property.GetProperty("type").ValueEquals("binary")
            ? value.GetBytesFromBase64() : Encoding.UTF8.GetBytes(value.GetString()!);
    }

    private JsonElement AmqpProperty(string name)
    {
        if (!string.Equals(Constraints.Protocol, "AMQP/1.0", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("An AMQP/1.0 Message is required.");
        }
        return Constraints.ProtocolOptions.ValueKind == JsonValueKind.Object &&
            Constraints.ProtocolOptions.TryGetProperty("properties", out var properties) &&
            properties.TryGetProperty(name, out var property) && property.TryGetProperty("value", out _) ? property : default;
    }
}
