// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace XRegistry.Models;

/// <summary>OPC UA writer identity fields, after decoding their source representation.</summary>
/// <param name="PublisherId">The canonical typed PublisherId, not the untyped JSON NetworkMessage value.</param>
/// <param name="WriterId">The native, nonzero DataSetWriterId when supplied.</param>
/// <param name="WriterName">The exact configured DataSetWriterName when supplied.</param>
public sealed record DescriptorOpcUaWriterIdentity(string? PublisherId = null, ushort? WriterId = null, string? WriterName = null);

/// <summary>Selected OPC UA DataSet metadata. Each version component is an independent UInt32.</summary>
public sealed record DescriptorOpcUaDataSetMetadata(string? Name, uint? MajorVersion, uint? MinorVersion);

public static partial class RegistryDomainRules
{
    /// <summary>Decodes OPC UA writer parameters from the raw CloudEvents source query.</summary>
    /// <remarks>Pass the query without its leading question mark or fragment. Other parameters are
    /// ignored. This does not validate the enclosing source URI-reference.</remarks>
    public static DescriptorOpcUaWriterIdentity ParseDescriptorOpcUaSourceQuery(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        CheckOpcUaSourceQueryLength(query.Length);
        string? publisher = null;
        ushort? writerId = null;
        string? writerName = null;
        foreach (var parameter in query.Split(';'))
        {
            var equals = parameter.IndexOf('=');
            var key = equals < 0 ? parameter : parameter[..equals];
            var repeated = key switch
            {
                "opcuapublisherid" => publisher is not null,
                "opcuadatasetwriterid" => writerId is not null,
                "opcuadatasetwritername" => writerName is not null,
                _ => (bool?)null
            };
            if (repeated is null) { continue; }
            var path = "/source/" + key;
            if (repeated.Value || equals < 0)
            {
                throw Invalid("A recognized OPC UA source parameter must occur once as name=value.", path);
            }
            var value = WotCloudEventSourceQuery.DecodeStandardValue(parameter[(equals + 1)..], detail => Invalid(detail, path));
            switch (key)
            {
                case "opcuapublisherid": publisher = value; break;
                case "opcuadatasetwritername": writerName = value; break;
                case "opcuadatasetwriterid":
                    if (value[0] is < '1' or > '9' || value.AsSpan().IndexOfAnyExceptInRange('0', '9') >= 0 ||
                        !ushort.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    {
                        throw Invalid("An OPC UA source writer ID must be canonical nonzero UInt16 decimal.", path);
                    }
                    writerId = id;
                    break;
            }
        }
        var identity = new DescriptorOpcUaWriterIdentity(publisher, writerId, writerName);
        ValidateIdentity(identity, "/source");
        return identity;
    }

    /// <summary>Encodes the supplied OPC UA writer parameters for a CloudEvents source query.</summary>
    /// <remarks>The result has no leading question mark or semicolon. Include only fields that should
    /// be conveyed in the query, and confirm any name and ID pairing independently.</remarks>
    public static string EncodeDescriptorOpcUaSourceQuery(DescriptorOpcUaWriterIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.PublisherId is { } publisher) { CheckOpcUaSourceQueryLength(publisher.Length); }
        if (identity.WriterName is { } name) { CheckOpcUaSourceQueryLength(name.Length); }
        ValidateIdentity(identity, "/source");
        var parameters = new List<string>(3);
        Add("opcuapublisherid", identity.PublisherId);
        Add("opcuadatasetwriterid", identity.WriterId?.ToString(CultureInfo.InvariantCulture));
        Add("opcuadatasetwritername", identity.WriterName);
        var query = string.Join(';', parameters);
        CheckOpcUaSourceQueryLength(query.Length);
        return query;

        void Add(string field, string? value)
        {
            if (value is null) { return; }
            parameters.Add(field + "=" + WotCloudEventSourceQuery.EncodeStandardValue(value,
                detail => Invalid(detail, "/source/" + field), CheckOpcUaSourceQueryLength));
        }
    }

    private static void CheckOpcUaSourceQueryLength(int length)
    {
        if (length > WotCloudEventSourceQuery.MaximumLength)
        {
            throw new RegistryException(new("limit.source-query", "/source",
                "The CloudEvents OPC UA source query exceeds 16,384 characters."));
        }
    }

    /// <summary>Reads identity fields from a Part 14 JSON NetworkMessage containing one DataSetMessage.</summary>
    /// <remarks>The JSON PublisherId is a string even when the native value is numeric. Supply the
    /// native type from trusted Publisher configuration; it is never inferred from the text. This
    /// reads identity headers only and does not validate the rest of the NetworkMessage.</remarks>
    public static DescriptorOpcUaWriterIdentity ReadDescriptorOpcUaJsonNetworkIdentity(RegistryJson networkMessage,
        string? configuredPublisherType = null)
    {
        ArgumentNullException.ThrowIfNull(networkMessage);
        var root = networkMessage.RootElement;
        var message = ReadSingleOpcUaJsonDataSetMessage(root, out var messagePath);

        string? publisher = null;
        if (root.TryGetProperty("PublisherId", out var nativePublisher))
        {
            if (nativePublisher.ValueKind != JsonValueKind.String || nativePublisher.GetString() is not { Length: > 0 } text ||
                configuredPublisherType is not ("Byte" or "UInt16" or "UInt32" or "UInt64" or "String"))
            {
                throw Invalid("The native PublisherId requires a JSON string and a configured Part 14 type.", "/native/PublisherId");
            }
            publisher = configuredPublisherType == "String"
                ? "String:" + Convert.ToBase64String(s_descriptorUtf8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
                : configuredPublisherType + ":" + text;
            if (!IsDescriptorPublisherId(publisher))
            {
                throw Invalid("The native PublisherId is invalid for its configured type.", "/native/PublisherId");
            }
        }
        ushort? writerId = null;
        if (message.TryGetProperty("DataSetWriterId", out var nativeId))
        {
            if (nativeId.ValueKind != JsonValueKind.Number || !nativeId.TryGetUInt16(out var id) || id == 0)
            {
                throw Invalid("The native DataSetWriterId must be a nonzero UInt16.", messagePath + "/DataSetWriterId");
            }
            writerId = id;
        }
        string? writerName = null;
        if (message.TryGetProperty("DataSetWriterName", out var nativeName))
        {
            if (nativeName.ValueKind != JsonValueKind.String || nativeName.GetString() is not { Length: > 0 } name)
            {
                throw Invalid("The native DataSetWriterName must be a nonempty string.", messagePath + "/DataSetWriterName");
            }
            writerName = name;
        }
        return new(publisher, writerId, writerName);
    }

    private static JsonElement ReadSingleOpcUaJsonDataSetMessage(JsonElement root, out string path)
    {
        const string messagesPath = "/native/Messages";
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Messages", out var messages))
        {
            if (messages.ValueKind == JsonValueKind.Object)
            {
                path = messagesPath;
                return messages;
            }
            if (messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() == 1 &&
                messages[0].ValueKind == JsonValueKind.Object)
            {
                path = messagesPath + "/0";
                return messages[0];
            }
        }
        throw Invalid("The OPC UA JSON NetworkMessage must contain one DataSetMessage object.", messagesPath);
    }

    /// <summary>Reconciles decoded OPC UA identities with the one applicable Processing Descriptor.</summary>
    /// <remarks>Decode native Part 14 and source query fields before calling. When a writer name
    /// is present, <paramref name="matchesConfiguredWriter"/> must confirm its uniqueness within the
    /// Publisher and its relationship to the writer ID, if present. No document is retrieved.</remarks>
    public static DescriptorOpcUaWriterIdentity ResolveDescriptorOpcUaWriterIdentity(RegistryJson metadata,
        DescriptorOpcUaWriterIdentity? source = null, DescriptorOpcUaWriterIdentity? native = null,
        string? namedEntry = null, Func<string, ushort?, string, bool>? matchesConfiguredWriter = null,
        CancellationToken cancellationToken = default)
    {
        var (_, selection) = SelectOpcUaWriterEntry(metadata, namedEntry, cancellationToken);
        ValidateIdentity(source, "/source");
        ValidateIdentity(native, "/native");
        var publisher = AgreeText("opcuapublisherid", source?.PublisherId, native?.PublisherId);
        var name = AgreeText("opcuadatasetwritername", source?.WriterName, native?.WriterName);
        ushort? descriptorId = TryField("opcuadatasetwriterid", out var value)
            ? checked((ushort)RegistryNumber.FromElement(value).ToBigInteger()) : null;
        var id = Agree(Agree(descriptorId, source?.WriterId, "opcuadatasetwriterid"), native?.WriterId, "opcuadatasetwriterid");
        if (publisher is null || id is null && name is null)
        {
            throw Invalid("The OPC UA event requires a PublisherId and at least one DataSetWriter identifier.", "/identity");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (name is not null && (matchesConfiguredWriter is null || !matchesConfiguredWriter(publisher, id, name)))
        {
            throw Invalid("The OPC UA writer identity could not be confirmed against the Publisher's configuration.", "/identity");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(publisher, id, name);

        string? AgreeText(string field, string? query, string? envelope)
        {
            var descriptor = TryField(field, out var item) ? item.GetString() : null;
            return Agree(Agree(descriptor, query, field), envelope, field);
        }

        bool TryField(string field, out JsonElement item)
        {
            item = default;
            return selection.ValueKind == JsonValueKind.Object && selection.TryGetProperty(field, out item);
        }

    }

    /// <summary>Reconciles event metadata versions and an optional native DataSet name with the selected writer entry.</summary>
    /// <remarks>Pass the decoded event versions without narrowing and the name from native metadata
    /// or approved configuration. This method does not retrieve the DataSet metadata.</remarks>
    public static DescriptorOpcUaDataSetMetadata ResolveDescriptorOpcUaDataSetMetadata(RegistryJson metadata,
        uint? eventMajorVersion = null, uint? eventMinorVersion = null, string? nativeDataSetName = null,
        string? namedEntry = null, CancellationToken cancellationToken = default)
    {
        var (_, selection) = SelectOpcUaWriterEntry(metadata, namedEntry, cancellationToken);
        var name = selection.ValueKind == JsonValueKind.Object && selection.TryGetProperty("opcuadatasetname", out var value)
            ? value.GetString() : null;
        if (nativeDataSetName is { Length: 0 })
        {
            throw Invalid("The supplied OPC UA DataSet name cannot be empty.", "/native/Name");
        }
        if (name is not null && nativeDataSetName is not null && !string.Equals(name, nativeDataSetName, StringComparison.Ordinal))
        {
            throw Invalid("The OPC UA metadata supplies conflicting DataSet names.", "/metadata/opcuadatasetname");
        }
        return new(name ?? nativeDataSetName, Version("opcuametadatamajorversion", eventMajorVersion),
            Version("opcuametadataminorversion", eventMinorVersion));

        uint? Version(string field, uint? fromEvent)
        {
            if (selection.ValueKind != JsonValueKind.Object || !selection.TryGetProperty(field, out var fromDescriptor))
            {
                return fromEvent;
            }
            var version = checked((uint)RegistryNumber.FromElement(fromDescriptor).ToBigInteger());
            if (fromEvent.HasValue && fromEvent.Value != version)
            {
                throw Invalid("The OPC UA metadata supplies conflicting DataSet versions.", "/metadata/" + field);
            }
            return version;
        }
    }

    /// <summary>Checks that an OPC UA event with a selected payload schema omits shared metadata-version fields.</summary>
    /// <remarks>The event dataschema takes precedence over Descriptor schema entries. Only the selected writer
    /// entry and event context are checked for version omission; native fields within the payload are unaffected.</remarks>
    public static void ValidateDescriptorOpcUaPublicationMetadata(RegistryJson metadata, string? dataschema = null,
        string? namedSchemaEntry = null, string? namedWriterEntry = null, uint? eventMajorVersion = null,
        uint? eventMinorVersion = null, CancellationToken cancellationToken = default) =>
        _ = SelectOpcUaPublicationSchema(metadata, dataschema, namedSchemaEntry, namedWriterEntry, eventMajorVersion,
            eventMinorVersion, cancellationToken);

    private static DescriptorWotPayloadSchema? SelectOpcUaPublicationSchema(RegistryJson metadata, string? dataschema,
        string? namedSchemaEntry, string? namedWriterEntry, uint? eventMajorVersion, uint? eventMinorVersion,
        CancellationToken cancellationToken)
    {
        CheckCloudEventInteger(eventMajorVersion, "/opcuametadatamajorversion");
        CheckCloudEventInteger(eventMinorVersion, "/opcuametadataminorversion");
        var (writerName, writer) = SelectOpcUaWriterEntry(metadata, namedWriterEntry, cancellationToken);
        var schema = SelectDescriptorPayloadSchema(metadata.RootElement, dataschema, namedSchemaEntry, required: false, cancellationToken);
        if (schema is null) { return null; }
        Check("opcuametadatamajorversion", eventMajorVersion);
        Check("opcuametadataminorversion", eventMinorVersion);
        return schema;

        void Check(string field, uint? value)
        {
            if (value.HasValue)
            {
                throw Invalid("An OPC UA event with a payload schema must omit metadata versions from its context.", "/" + field);
            }
            if (writer.ValueKind == JsonValueKind.Object && writer.TryGetProperty(field, out _))
            {
                throw Invalid("An OPC UA event with a payload schema must omit metadata versions from its selected writer entry.",
                    "/entries/" + writerName!.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal) + "/" + field);
            }
        }
    }

    private static (string? Name, JsonElement Entry) SelectOpcUaWriterEntry(RegistryJson metadata, string? namedEntry,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ValidateDescriptorMetadata(metadata.RootElement, cancellationToken);
        var entries = metadata.RootElement.GetProperty("entries");
        if (namedEntry is not null)
        {
            if (entries.TryGetProperty(namedEntry, out var named) && IsWriter(named)) { return (namedEntry, named); }
            throw Invalid("The named OPC UA writer entry is missing or has the wrong class.", "/entries");
        }
        (string? Name, JsonElement Entry) selection = default;
        foreach (var entry in entries.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsWriter(entry.Value)) { continue; }
            if (selection.Name is not null)
            {
                throw Invalid("More than one OPC UA writer entry matches; select one by name.", "/entries");
            }
            selection = (entry.Name, entry.Value);
        }
        return selection;

        static bool IsWriter(JsonElement entry) => entry.GetProperty("class").GetString() == "opcuawriter";
    }

    private static void ValidateIdentity(DescriptorOpcUaWriterIdentity? identity, string path)
    {
        if (identity?.PublisherId is { } publisher && !IsDescriptorPublisherId(publisher))
        {
            throw Invalid("The supplied OPC UA PublisherId is not canonical.", path + "/opcuapublisherid");
        }
        if (identity?.WriterId == 0)
        {
            throw Invalid("The supplied OPC UA DataSetWriterId cannot be zero.", path + "/opcuadatasetwriterid");
        }
        if (identity?.WriterName is { Length: 0 })
        {
            throw Invalid("The supplied OPC UA DataSetWriterName cannot be empty.", path + "/opcuadatasetwritername");
        }
    }

    private static T? Agree<T>(T? first, T? second, string field) where T : class =>
        first is not null && second is not null && !EqualityComparer<T>.Default.Equals(first, second)
            ? throw Invalid("The OPC UA metadata supplies conflicting native identities.", "/identity/" + field)
            : first ?? second;

    private static ushort? Agree(ushort? first, ushort? second, string field) =>
        first.HasValue && second.HasValue && first.Value != second.Value
            ? throw Invalid("The OPC UA metadata supplies conflicting native identities.", "/identity/" + field)
            : first ?? second;
}
