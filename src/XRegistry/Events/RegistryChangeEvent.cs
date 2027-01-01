// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.Net.Http.Headers;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace XRegistry;

/// <summary>An entity family with standardized xRegistry events.</summary>
public enum RegistryEventEntity
{
    /// <summary>Registry attributes and Group membership.</summary>
    Registry,
    /// <summary>The effective model.</summary>
    Model,
    /// <summary>The declared model source.</summary>
    ModelSource,
    /// <summary>Enabled capabilities.</summary>
    Capabilities,
    /// <summary>A Group.</summary>
    Group,
    /// <summary>A Resource, including changes to its Meta entity.</summary>
    Resource,
    /// <summary>A Version.</summary>
    Version
}

/// <summary>A standardized xRegistry entity action.</summary>
public enum RegistryEventAction
{
    /// <summary>The entity was created.</summary>
    Created,
    /// <summary>Attributes or containment changed.</summary>
    Updated,
    /// <summary>The Group or Resource deprecation object changed.</summary>
    Deprecated,
    /// <summary>The entity was deleted.</summary>
    Deleted
}

/// <summary>An immutable standardized event, prepared with its interaction rather than sent before commit.</summary>
public sealed class RegistryChangeEvent
{
    private readonly Lazy<RegistryJson> _json;

    internal RegistryChangeEvent(string source, string correlationId, DateTimeOffset time, int ordinal,
        RegistryEventEntity entity, RegistryEventAction action, string subject, string[]? changed,
        BigInteger? epoch, BigInteger? metaEpoch)
    {
        Source = source;
        CorrelationId = correlationId;
        Time = time;
        Entity = entity;
        Action = action;
        Subject = subject;
        Epoch = epoch;
        MetaEpoch = metaEpoch;
        Id = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            correlationId + ":" + ordinal.ToString(CultureInfo.InvariantCulture)));
        Changed = changed is null ? null : Array.AsReadOnly(changed);
        _json = new Lazy<RegistryJson>(Serialize);
    }

    /// <summary>Gets the event ID, unique if the host enforces Registry-lifetime correlation-ID uniqueness.</summary>
    public string Id { get; }
    /// <summary>Gets the absolute Registry-root URL, without a trailing slash.</summary>
    public string Source { get; }
    /// <summary>Gets the interaction ID, shared by every event and the associated response.</summary>
    public string CorrelationId { get; }
    /// <summary>Gets the common UTC interaction timestamp.</summary>
    public DateTimeOffset Time { get; }
    /// <summary>Gets the affected entity family.</summary>
    public RegistryEventEntity Entity { get; }
    /// <summary>Gets the action after interaction-wide precedence has been applied.</summary>
    public RegistryEventAction Action { get; }
    /// <summary>Gets the canonical Registry-relative event subject.</summary>
    public string Subject { get; }
    /// <summary>Gets the complete merged changed-name list, or null when unavailable or prohibited.</summary>
    public IReadOnlyList<string>? Changed { get; }
    /// <summary>Gets the final subject entity epoch included in event data when available.</summary>
    public BigInteger? Epoch { get; }
    /// <summary>Gets the final Resource Meta epoch included in event data when available.</summary>
    public BigInteger? MetaEpoch { get; }
    /// <summary>Gets the exact standardized CloudEvents type.</summary>
    public string Type => "io.xregistry." + EntityName(Entity) + "." + ActionName(Action);

    /// <summary>Produces an owning structured JSON CloudEvent without reflection-based serialization.</summary>
    public RegistryJson ToJson() => _json.Value;

    /// <summary>Gets the JSON payload for a CloudEvents binary-mode binding.</summary>
    public JsonElement GetPayload() => ToJson().RootElement.GetProperty("data");

    /// <summary>Creates an unsent HTTP POST carrying this CloudEvent in binary mode.</summary>
    /// <remarks>The caller owns the request and is responsible for sending it to an authorized receiver.</remarks>
    public HttpRequestMessage CreateBinaryHttpRequest(Uri receiver) =>
        CreateBinaryHttpRequest(receiver, ToJson().RootElement, CorrelationId);

    internal static HttpRequestMessage CreateBinaryHttpRequest(Uri receiver, JsonElement structured, string correlationId)
    {
        ValidateBinaryReceiver(receiver);
        return ReadStructuredEvent(structured, correlationId).CreateRequest(receiver);
    }

    internal static void ValidateBinaryReceiver(Uri receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        if (!receiver.IsAbsoluteUri || receiver.Scheme is not ("http" or "https") || receiver.Host.Length == 0 ||
            receiver.UserInfo.Length != 0 || receiver.OriginalString.Contains('#', StringComparison.Ordinal))
        {
            throw new ArgumentException("The event receiver must be an absolute HTTP(S) URL without credentials or a fragment.", nameof(receiver));
        }
    }

    internal static StructuredEvent ReadStructuredEvent(JsonElement structured, string correlationId)
    {
        if (structured.ValueKind != JsonValueKind.Object || !structured.TryGetProperty("data", out var payload) ||
            payload.ValueKind != JsonValueKind.Object || Read("specversion") != "1.0")
        {
            throw new InvalidDataException("An xRegistry event requires a structured CloudEvent 1.0 with an object payload.");
        }
        var contentType = ReadStructuredDataContentType(structured);
        var type = Read("type");
        var source = Read("source");
        var subject = Read("subject");
        var id = Read("id");
        var dataSchema = ReadDataSchema(structured);
        var time = HasCloudEventAttribute(structured, "time") ? ReadTime(structured, out _) : null;
        _ = ReadTime(payload, out var interactionTime);
        var transaction = HasCloudEventAttribute(structured, "xregtxid") ? Read("xregtxid") : null;
        if (transaction is not null && transaction != correlationId ||
            HasCloudEventAttribute(structured, "xregcorrelationid") ||
            !Matches("action", type) || !Matches("registry", source) ||
            !Matches("xid", subject) ||
            (transaction is null ? payload.TryGetProperty("txid", out _) : !Matches("txid", transaction)))
        {
            throw new InvalidDataException("The stored xRegistry event payload and interaction context disagree.");
        }
        var (entity, action, canonicalSubject) = ValidateIdentity(type, subject);
        ValidateSource(source);
        var (epoch, metaEpoch) = RegistryInteractionEvents.RequiredEpochFields(entity, action);
        CheckEpoch("epoch", epoch);
        CheckEpoch("meta.epoch", metaEpoch);
        IReadOnlyList<string>? changedNames = null;
        if (payload.TryGetProperty("changed", out var changed))
        {
            if (!RegistryInteractionEvents.AllowsChanged(entity, action) || changed.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("The stored xRegistry event contains an invalid changed list.");
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in changed.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } name ||
                    !RegistryInteractionEvents.IsChangedAttributeName(name, entity == RegistryEventEntity.Resource) ||
                    !names.Add(name))
                {
                    throw new InvalidDataException("The stored xRegistry event contains an invalid changed list.");
                }
            }
            changedNames = Array.AsReadOnly(names.ToArray());
        }
        return new(payload, contentType, dataSchema, type, source, subject, id, time, interactionTime, transaction,
            canonicalSubject, entity, action, changedNames, ReadBinaryExtensions(structured));

        string Read(string name) =>
            structured.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } text && !text.Any(char.IsControl)
                ? text : throw new InvalidDataException($"The stored CloudEvent has an invalid '{name}' attribute.");

        bool Matches(string name, string expected) =>
            payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == expected;

        void CheckEpoch(string name, bool required)
        {
            if (payload.TryGetProperty(name, out var value) != required ||
                required && !ScalarValues.Matches(RegistryValueType.UInteger, value))
            {
                throw new InvalidDataException("The stored xRegistry event contains missing or invalid epoch fields.");
            }
        }

        static string? ReadTime(JsonElement plane, out string? normalized)
        {
            normalized = null;
            if (!plane.TryGetProperty("time", out var value)) { return null; }
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
                !ScalarValues.TryTimestamp(text, out normalized))
            {
                throw new InvalidDataException("The stored xRegistry event contains an invalid timestamp.");
            }
            return text;
        }
    }

    internal static bool HasCloudEventAttribute(JsonElement structured, string name) =>
        structured.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null;

    internal static MediaTypeHeaderValue ReadStructuredDataContentType(JsonElement structured)
    {
        if (structured.TryGetProperty("data_base64", out _))
        {
            throw new InvalidDataException("An xRegistry event must use JSON object data, not data_base64.");
        }
        if (!structured.TryGetProperty("datacontenttype", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return new("application/json") { CharSet = "utf-8" };
        }
        if (value.ValueKind != JsonValueKind.String ||
            !MediaTypeHeaderValue.TryParse(value.GetString(), out var contentType) ||
            contentType.MediaType is not { } mediaType || mediaType.Contains('*', StringComparison.Ordinal) ||
            !(mediaType.EndsWith("/json", StringComparison.OrdinalIgnoreCase) ||
              mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase)) ||
            contentType.Parameters.Count(parameter => parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)) > 1 ||
            contentType.CharSet is { } charset &&
                !charset.Equals("utf-8", StringComparison.OrdinalIgnoreCase) &&
                !charset.Equals("\"utf-8\"", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("An xRegistry object payload requires a JSON datacontenttype compatible with UTF-8.");
        }
        return contentType;
    }

    private static string? ReadDataSchema(JsonElement structured)
    {
        if (!structured.TryGetProperty("dataschema", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } schema ||
            !UriSyntax.IsReference(schema, out var absolute) || !absolute)
        {
            throw new InvalidDataException("A CloudEvent dataschema must be an absolute URI.");
        }
        return schema;
    }

    private static ReadOnlyCollection<KeyValuePair<string, string>>? ReadBinaryExtensions(JsonElement structured)
    {
        List<KeyValuePair<string, string>>? extensions = null;
        foreach (var attribute in structured.EnumerateObject())
        {
            var name = attribute.Name;
            if (name is "specversion" or "type" or "source" or "subject" or "id" or "time" or
                "dataschema" or "datacontenttype" or "data" or "xregtxid")
            {
                continue;
            }
            if (name.Length == 0 || name.Any(static c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9')))
            {
                throw new InvalidDataException("A CloudEvent extension has an invalid attribute name.");
            }
            if (attribute.Value.ValueKind == JsonValueKind.Null) { continue; }
            var value = attribute.Value.ValueKind switch
            {
                JsonValueKind.String when attribute.Value.GetString() is { } text && !text.Any(char.IsControl) => text,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number when attribute.Value.TryGetInt32(out var number) => number.ToString(CultureInfo.InvariantCulture),
                _ => throw new InvalidDataException("A CloudEvent extension has no supported scalar HTTP binary representation.")
            };
            (extensions ??= []).Add(new("ce-" + name, EncodeBinaryHeader(value)));
        }
        return extensions?.AsReadOnly();
    }

    internal readonly record struct StructuredEvent(JsonElement Payload, MediaTypeHeaderValue ContentType,
        string? DataSchema, string Type, string Source, string Subject,
        string Id, string? Time, string? InteractionTime, string? Transaction,
        string CanonicalSubject, RegistryEventEntity Entity, RegistryEventAction Action, IReadOnlyList<string>? Changed,
        ReadOnlyCollection<KeyValuePair<string, string>>? Extensions)
    {
        internal HttpRequestMessage CreateRequest(Uri receiver)
        {
            var content = new ByteArrayContent(Encoding.UTF8.GetBytes(Payload.GetRawText()));
            content.Headers.ContentType = (MediaTypeHeaderValue)((ICloneable)ContentType).Clone();
            var request = new HttpRequestMessage(HttpMethod.Post, receiver) { Content = content };
            request.Headers.Add("ce-specversion", "1.0");
            request.Headers.Add("ce-type", EncodeBinaryHeader(Type));
            request.Headers.Add("ce-source", EncodeBinaryHeader(Source));
            request.Headers.Add("ce-subject", EncodeBinaryHeader(Subject));
            request.Headers.Add("ce-id", EncodeBinaryHeader(Id));
            if (DataSchema is not null) { request.Headers.Add("ce-dataschema", EncodeBinaryHeader(DataSchema)); }
            if (Time is not null) { request.Headers.Add("ce-time", EncodeBinaryHeader(Time)); }
            if (Transaction is not null) { request.Headers.Add("ce-xregtxid", EncodeBinaryHeader(Transaction)); }
            if (Extensions is not null)
            {
                foreach (var (header, value) in Extensions) { request.Headers.Add(header, value); }
            }
            return request;
        }
    }

    private static void ValidateSource(string source)
    {
        try
        {
            if (source.Length > 16384 || !Uri.TryCreate(source, UriKind.Absolute, out var uri))
            {
                throw new InvalidDataException("The stored event source is not an absolute Registry-root URL.");
            }
            _ = RegistryInteractionEvents.NormalizeSource(uri);
        }
        catch (ArgumentException exception)
        {
            throw new InvalidDataException("The stored event source is not an absolute Registry-root URL.", exception);
        }
    }

    private static (RegistryEventEntity Entity, RegistryEventAction Action, string CanonicalSubject) ValidateIdentity(
        string type, string subject)
    {
        const string prefix = "io.xregistry.";
        var suffix = type.AsSpan();
        var separator = type.StartsWith(prefix, StringComparison.Ordinal) ? suffix[prefix.Length..].IndexOf('.') : -1;
        if (separator < 0 ||
            !Enum.TryParse<RegistryEventEntity>(suffix.Slice(prefix.Length, separator), ignoreCase: true, out var entity) ||
            !Enum.TryParse<RegistryEventAction>(suffix[(prefix.Length + separator + 1)..], ignoreCase: true, out var action) ||
            !Enum.IsDefined(entity) || !Enum.IsDefined(action) ||
            !suffix.Slice(prefix.Length, separator).SequenceEqual(EntityName(entity)) ||
            !suffix[(prefix.Length + separator + 1)..].SequenceEqual(ActionName(action)) ||
            !RegistryInteractionEvents.IsSupportedAction(entity, action))
        {
            throw new InvalidDataException("The stored xRegistry event has an unsupported entity or action.");
        }
        try
        {
            return (entity, action, RegistryInteractionEvents.ValidateSubject(entity, subject));
        }
        catch (Exception exception) when (exception is ArgumentException or RegistryException)
        {
            throw new InvalidDataException("The stored xRegistry event subject does not match its entity type.", exception);
        }
    }

    private static string EncodeBinaryHeader(string value)
    {
        if (value.All(static c => c is >= '!' and <= '~' and not ('"' or '%'))) { return value; }
        const string hex = "0123456789ABCDEF";
        var encoded = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (b is >= (byte)'!' and <= (byte)'~' and not ((byte)'"' or (byte)'%'))
            {
                encoded.Append((char)b);
            }
            else
            {
                encoded.Append('%').Append(hex[b >> 4]).Append(hex[b & 15]);
            }
        }
        return encoded.ToString();
    }

    private RegistryJson Serialize() => SerializeStructured(Type, Source, Subject, Id, Time, CorrelationId, Epoch, MetaEpoch, Changed);

    internal static RegistryJson SerializeStructured(string type, string source, string subject, string id,
        DateTimeOffset time, string? transactionId, BigInteger? epoch, BigInteger? metaEpoch,
        IReadOnlyList<string>? changed) => RegistryJson.Create(writer =>
    {
        writer.WriteStartObject();
        writer.WriteString("specversion", "1.0");
        writer.WriteString("type", type);
        writer.WriteString("source", source);
        writer.WriteString("subject", subject);
        writer.WriteString("id", id);
        writer.WriteString("time", time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));
        if (transactionId is not null) { writer.WriteString("xregtxid", transactionId); }
        writer.WriteStartObject("data");
        writer.WriteString("action", type);
        writer.WriteString("registry", source);
        writer.WriteString("xid", subject);
        writer.WriteString("time", time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture));
        if (transactionId is not null) { writer.WriteString("txid", transactionId); }
        if (epoch.HasValue)
        {
            writer.WritePropertyName("epoch");
            writer.WriteRawValue(epoch.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (metaEpoch.HasValue)
        {
            writer.WritePropertyName("meta.epoch");
            writer.WriteRawValue(metaEpoch.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (changed is not null)
        {
            writer.WriteStartArray("changed");
            foreach (var name in changed)
            {
                writer.WriteStringValue(name);
            }
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    });

    private static string EntityName(RegistryEventEntity entity) => entity switch
    {
        RegistryEventEntity.Registry => "registry",
        RegistryEventEntity.Model => "model",
        RegistryEventEntity.ModelSource => "modelsource",
        RegistryEventEntity.Capabilities => "capabilities",
        RegistryEventEntity.Group => "group",
        RegistryEventEntity.Resource => "resource",
        RegistryEventEntity.Version => "version",
        _ => throw new ArgumentOutOfRangeException(nameof(entity))
    };

    private static string ActionName(RegistryEventAction action) => action switch
    {
        RegistryEventAction.Created => "created",
        RegistryEventAction.Updated => "updated",
        RegistryEventAction.Deprecated => "deprecated",
        RegistryEventAction.Deleted => "deleted",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
}
