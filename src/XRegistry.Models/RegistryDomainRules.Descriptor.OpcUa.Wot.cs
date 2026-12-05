// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;

namespace XRegistry.Models;

/// <summary>Native DataSetMessage type and counter for the combined OPC UA/WoT profile.</summary>
/// <param name="MessageType">The exact native Part 14 DataSetMessage type.</param>
/// <param name="SequenceNumber">The native UInt32 counter, not a CloudEvents Sequence value.</param>
public sealed record DescriptorOpcUaWotMessageContext(string MessageType, uint SequenceNumber)
{
    /// <summary>Gets the reconciled UInt32 StatusCode, or null when neither representation supplies it.</summary>
    public uint? StatusCode { get; init; }
}

/// <summary>Decoded CloudEvents context for a retained OPC UA JSON NetworkMessage in the WoT profile.</summary>
/// <param name="Type">The decoded WoT event contract type.</param>
/// <param name="SourceQuery">The raw event source query, without its leading question mark or fragment.</param>
/// <param name="OpcUaSequence">The context attribute containing the native counter.</param>
public sealed record DescriptorOpcUaWotEventContext(string Type, string SourceQuery, string? OpcUaSequence)
{
    /// <summary>Gets the native type attribute when the DataSetMessage does not retain its type.</summary>
    public string? OpcUaMessageType { get; init; }
    /// <summary>Gets the event's explicit payload schema URI, if present.</summary>
    public string? DataSchema { get; init; }
    /// <summary>Gets the event's shared major metadata version, if present.</summary>
    public uint? MetadataMajorVersion { get; init; }
    /// <summary>Gets the event's shared minor metadata version, if present.</summary>
    public uint? MetadataMinorVersion { get; init; }
    /// <summary>Gets the event's optional opcuastatus context value.</summary>
    public uint? OpcUaStatus { get; init; }
}

/// <summary>The native identity and context reconciled against one Processing Descriptor.</summary>
public sealed record DescriptorOpcUaWotBinding(string ThingModelEntryName, DescriptorOpcUaWriterIdentity Writer,
    DescriptorOpcUaWotMessageContext Message, DescriptorWotPayloadSchema? PayloadSchema, DescriptorOpcUaDataSetMetadata DataSet);

public static partial class RegistryDomainRules
{
    /// <summary>Checks combined profile metadata for one retained OPC UA JSON NetworkMessage.</summary>
    /// <remarks>Supply the Processing Descriptor already selected by the event's describedby URI.
    /// This does not retrieve the Thing Model or schema or validate the wire payload.</remarks>
    public static DescriptorOpcUaWotBinding ResolveDescriptorOpcUaWotJsonBinding(RegistryJson metadata,
        RegistryJson networkMessage, DescriptorOpcUaWotEventContext eventContext, string? configuredPublisherType = null,
        string? namedThingModelEntry = null, string? namedWriterEntry = null, string? namedSchemaEntry = null,
        Func<string, ushort?, string, bool>? matchesConfiguredWriter = null,
        Func<DescriptorOpcUaWriterIdentity, string?>? readConfiguredDataSetName = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(networkMessage);
        ValidateRetainedNetworkEnvelope(networkMessage.RootElement);
        return ResolveDescriptorOpcUaWotBindingCore(metadata, networkMessage, eventContext, configuredPublisherType,
            namedThingModelEntry, namedWriterEntry, namedSchemaEntry, matchesConfiguredWriter, readConfiguredDataSetName, cancellationToken);
    }

    private static void ValidateRetainedNetworkEnvelope(JsonElement root)
    {
        var message = ReadSingleOpcUaJsonDataSetMessage(root, out var path);
        if (!root.TryGetProperty("MessageId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { Length: > 0 })
        {
            throw Invalid("A retained OPC UA NetworkMessage requires a nonempty MessageId.", "/native/MessageId");
        }
        if (!root.TryGetProperty("MessageType", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() != "ua-data")
        {
            throw Invalid("A retained OPC UA data NetworkMessage requires the ua-data MessageType.", "/native/MessageType");
        }
        if (!message.TryGetProperty("Payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("A retained OPC UA DataSetMessage requires a Payload object.", path + "/Payload");
        }
    }

    /// <summary>Checks combined profile metadata when the event carries only the DataSet payload.</summary>
    /// <remarks>
    /// The caller selects this representation explicitly. Message type, sequence, and writer identity are
    /// taken from context and the selected Descriptor, not inferred from names inside the data payload.
    /// </remarks>
    public static DescriptorOpcUaWotBinding ResolveDescriptorOpcUaWotPayloadBinding(RegistryJson metadata,
        DescriptorOpcUaWotEventContext eventContext, string? namedThingModelEntry = null, string? namedWriterEntry = null,
        string? namedSchemaEntry = null, Func<string, ushort?, string, bool>? matchesConfiguredWriter = null,
        Func<DescriptorOpcUaWriterIdentity, string?>? readConfiguredDataSetName = null,
        CancellationToken cancellationToken = default) =>
        ResolveDescriptorOpcUaWotBindingCore(metadata, null, eventContext, null, namedThingModelEntry, namedWriterEntry,
            namedSchemaEntry, matchesConfiguredWriter, readConfiguredDataSetName, cancellationToken);

    private static DescriptorOpcUaWotBinding ResolveDescriptorOpcUaWotBindingCore(RegistryJson metadata,
        RegistryJson? networkMessage, DescriptorOpcUaWotEventContext eventContext, string? configuredPublisherType,
        string? namedThingModelEntry, string? namedWriterEntry, string? namedSchemaEntry,
        Func<string, ushort?, string, bool>? matchesConfiguredWriter,
        Func<DescriptorOpcUaWriterIdentity, string?>? readConfiguredDataSetName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(eventContext);
        var (modelName, _) = SelectDescriptorThingModel(metadata, eventContext.Type, namedThingModelEntry, cancellationToken);
        var message = networkMessage is null
            ? ResolveDescriptorOpcUaWotMessageContext(eventContext.OpcUaMessageType, eventContext.OpcUaSequence)
            : ResolveDescriptorOpcUaWotJsonNetworkContext(networkMessage, eventContext.OpcUaMessageType, eventContext.OpcUaSequence);
        var source = ParseDescriptorOpcUaSourceQuery(eventContext.SourceQuery);
        var native = networkMessage is null ? null : ReadDescriptorOpcUaJsonNetworkIdentity(networkMessage, configuredPublisherType);
        var schema = SelectOpcUaPublicationSchema(metadata, eventContext.DataSchema, namedSchemaEntry, namedWriterEntry,
            eventContext.MetadataMajorVersion, eventContext.MetadataMinorVersion, cancellationToken);
        (uint? Major, uint? Minor) nativeVersions = default;
        uint? nativeStatus = null;
        if (networkMessage is not null)
        {
            var nativeHeader = ReadSingleOpcUaJsonDataSetMessage(networkMessage.RootElement, out var nativePath);
            nativeVersions = ReadNativeDataSetVersions(nativeHeader, nativePath);
            nativeStatus = ReadNativeStatus(nativeHeader, nativePath);
        }
        CheckCloudEventInteger(eventContext.OpcUaStatus, "/opcuastatus");
        var status = AgreeNativeValue(eventContext.OpcUaStatus, nativeStatus, "/opcuastatus");
        var (nativeMajor, nativeMinor) = nativeVersions;
        var major = AgreeNativeValue(eventContext.MetadataMajorVersion, nativeMajor, "/opcuametadatamajorversion");
        var minor = AgreeNativeValue(eventContext.MetadataMinorVersion, nativeMinor, "/opcuametadataminorversion");
        var writer = ResolveDescriptorOpcUaWriterIdentity(metadata, source, native, namedWriterEntry, matchesConfiguredWriter,
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var configuredName = readConfiguredDataSetName?.Invoke(writer);
        cancellationToken.ThrowIfCancellationRequested();
        var dataSet = ResolveDescriptorOpcUaDataSetMetadata(metadata, major, minor, nativeDataSetName: configuredName,
            namedEntry: namedWriterEntry, cancellationToken: cancellationToken);
        return new(modelName, writer, message with { StatusCode = status }, schema, dataSet);
    }

    private static (uint? Major, uint? Minor) ReadNativeDataSetVersions(JsonElement message, string path)
    {
        var hasMinor = message.TryGetProperty("MinorVersion", out var minor);
        if (!message.TryGetProperty("MetaDataVersion", out var version))
        {
            return (null, hasMinor ? ReadVersion(minor, path + "/MinorVersion") : null);
        }
        if (version.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The native MetaDataVersion must be a ConfigurationVersion object.", path + "/MetaDataVersion");
        }
        if (hasMinor)
        {
            throw Invalid("The native header must omit MinorVersion when MetaDataVersion is present.", path + "/MinorVersion");
        }
        return (ReadField("MajorVersion"), ReadField("MinorVersion"));

        uint ReadField(string name) => version.TryGetProperty(name, out var value)
            ? ReadVersion(value, path + "/MetaDataVersion/" + name)
            : 0; // Part 6 CompactEncoding omits default-valued structure members.

        static uint ReadVersion(JsonElement value, string field) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var parsed)
                ? parsed : throw Invalid("A native metadata version must be a UInt32.", field);
    }

    private static uint? AgreeNativeValue(uint? shared, uint? native, string path)
    {
        if (shared.HasValue && native.HasValue && shared.Value != native.Value)
        {
            throw Invalid("The event context value does not agree with the retained DataSetMessage header.", path);
        }
        return shared ?? native;
    }

    private static uint? ReadNativeStatus(JsonElement message, string path)
    {
        if (!message.TryGetProperty("Status", out var status)) { return null; }
        if (status.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("The native Status must be a StatusCode object.", path + "/Status");
        }
        uint code = 0;
        if (status.TryGetProperty("Code", out var value) &&
            (value.ValueKind != JsonValueKind.Number || !value.TryGetUInt32(out code)))
        {
            throw Invalid("The native StatusCode must be a UInt32.", path + "/Status/Code");
        }
        if (status.TryGetProperty("Symbol", out var symbol) &&
            (code == 0 || symbol.ValueKind != JsonValueKind.String || symbol.GetString() is not { Length: > 0 }))
        {
            throw Invalid("A native StatusCode symbol requires a nonzero code and a nonempty string.", path + "/Status/Symbol");
        }
        return code;
    }

    private static void CheckCloudEventInteger(uint? value, string path)
    {
        if (value > int.MaxValue)
        {
            throw Invalid("This OPC UA value exceeds the nonnegative CloudEvents Integer range.", path);
        }
    }

    /// <summary>Checks combined OPC UA/WoT context against a retained Part 14 JSON NetworkMessage.</summary>
    /// <remarks>Only the sole DataSetMessage header supplies the native message type and sequence.
    /// The enclosing NetworkMessage type and fields inside Payload are not substitutes.</remarks>
    public static DescriptorOpcUaWotMessageContext ResolveDescriptorOpcUaWotJsonNetworkContext(
        RegistryJson networkMessage, string? opcuaMessageType, string? opcuaSequence)
    {
        ArgumentNullException.ThrowIfNull(networkMessage);
        var message = ReadSingleOpcUaJsonDataSetMessage(networkMessage.RootElement, out _);
        string? nativeType = null;
        if (message.TryGetProperty("MessageType", out var retainedType))
        {
            if (retainedType.ValueKind != JsonValueKind.String)
            {
                throw Invalid("The native DataSetMessage MessageType must be a string.", "/data/MessageType");
            }
            nativeType = retainedType.GetString();
        }
        uint? nativeSequence = null;
        if (message.TryGetProperty("SequenceNumber", out var retainedSequence))
        {
            if (retainedSequence.ValueKind != JsonValueKind.Number || !retainedSequence.TryGetUInt32(out var sequence))
            {
                throw Invalid("The native DataSetMessage SequenceNumber must be a UInt32.", "/data/SequenceNumber");
            }
            nativeSequence = sequence;
        }
        return ResolveDescriptorOpcUaWotMessageContext(opcuaMessageType, opcuaSequence, nativeType, nativeSequence);
    }

    /// <summary>Checks native message type and sequence conveyance for a combined OPC UA/WoT data or event message.</summary>
    /// <remarks>Pass the decoded native header fields only if retained in the event payload. This does
    /// not inspect the payload or interpret the separate CloudEvents sequence attribute.</remarks>
    public static DescriptorOpcUaWotMessageContext ResolveDescriptorOpcUaWotMessageContext(
        string? opcuaMessageType, string? opcuaSequence, string? retainedMessageType = null,
        uint? retainedSequenceNumber = null)
    {
        if (opcuaMessageType is not null && retainedMessageType is not null)
        {
            throw Invalid("The event must omit opcuamessagetype when the DataSetMessage header supplies MessageType.",
                "/opcuamessagetype");
        }
        var type = retainedMessageType ?? opcuaMessageType;
        if (type is not ("ua-keyframe" or "ua-deltaframe" or "ua-event"))
        {
            throw Invalid("The combined profile requires a native keyframe, deltaframe, or event message type.",
                retainedMessageType is null ? "/opcuamessagetype" : "/data/MessageType");
        }
        if (opcuaSequence is null || opcuaSequence.Length is 0 or > 10 ||
            opcuaSequence.Length > 1 && opcuaSequence[0] == '0' ||
            opcuaSequence.AsSpan().IndexOfAnyExceptInRange('0', '9') >= 0 ||
            !uint.TryParse(opcuaSequence, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            throw Invalid("The combined profile requires a canonical unsigned UInt32 opcuasequence.", "/opcuasequence");
        }
        if (retainedSequenceNumber.HasValue && retainedSequenceNumber.Value != sequence)
        {
            throw Invalid("The OPC UA sequence does not agree with the retained DataSetMessage counter.", "/opcuasequence");
        }
        return new(type, sequence);
    }
}
