// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using XRegistry.Models;
using static XRegistry.Federation.MqttPacketStream;

namespace XRegistry.Federation;

internal sealed record MqttPublishPacket(MqttPublishProperties Properties, ushort? PacketIdentifier,
    bool Duplicate, ReadOnlyMemory<byte> Payload)
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);
    private const int JsonPropertiesSize = 5 + 19 + 2 + 3 + 16;
    internal long ReceivedTimestamp { get; init; }

    internal const string EventContentType = "application/cloudevents+json";

    internal static byte[] EncodeEvent(string topic, ushort identifier, ReadOnlySpan<byte> payload, int maxPacketBytes)
    {
        ArgumentOutOfRangeException.ThrowIfZero(identifier);
        if (!CatalogBindingSyntax.IsMqttTopicName(topic) || payload.IsEmpty)
        {
            throw Invalid("An event requires a concrete topic and a structured CloudEvent.");
        }
        var properties = 2 + 3 + EventContentType.Length;
        var remaining = PublishRemainingSize(s_utf8.GetByteCount(topic), properties, payload.Length);
        var size = PacketSize(remaining);
        if (size > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT event exceeds its packet byte limit.");
        }
        var frame = new byte[(int)size];
        var writer = new PacketWriter(frame);
        WriteHeader(ref writer, topic, identifier, (int)remaining, properties);
        writer.Byte(0x01);
        writer.Byte(1);
        writer.Byte(0x03);
        writer.Text(EventContentType);
        writer.Bytes(payload);
        return frame;
    }

    internal static (byte[] Frame, byte[] Correlation) EncodeRequest(string topic, string responseTopic,
        ushort packetIdentifier, uint expiry, ReadOnlySpan<byte> payload, int maxPacketBytes) =>
        EncodeRequestCore(topic, responseTopic, packetIdentifier, expiry, payload, maxPacketBytes, deployment: false);

    internal static (byte[] Frame, byte[] Correlation) EncodeDeploymentRequest(string topic, string responseTopic,
        ushort packetIdentifier, uint expiry, ReadOnlySpan<byte> payload, int maxPacketBytes) =>
        EncodeRequestCore(topic, responseTopic, packetIdentifier, expiry, payload, maxPacketBytes, deployment: true);

    private static (byte[] Frame, byte[] Correlation) EncodeRequestCore(string topic, string responseTopic,
        ushort packetIdentifier, uint expiry, ReadOnlySpan<byte> payload, int maxPacketBytes, bool deployment)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentNullException.ThrowIfNull(responseTopic);
        ArgumentOutOfRangeException.ThrowIfZero(packetIdentifier);
        ArgumentOutOfRangeException.ThrowIfZero(expiry);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        if (!CatalogBindingSyntax.IsMqttTopicName(topic) || !CatalogBindingSyntax.IsMqttTopicName(responseTopic) ||
            string.Equals(topic, responseTopic, StringComparison.Ordinal) || deployment && payload.IsEmpty)
        {
            throw Invalid("An MQTT request needs distinct concrete topics and deployment requests require a payload.");
        }

        var properties = RequestPropertiesSize(responseTopic) +
            (deployment ? 0 : 5 + "__protVer".Length + "1.0".Length) -
            (payload.IsEmpty ? 2 + 3 + "application/json".Length : 0);
        var remaining = PublishRemainingSize(s_utf8.GetByteCount(topic), properties, payload.Length);
        var size = PacketSize(remaining);
        if (size > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT request exceeds its packet byte limit.");
        }
        var correlation = deployment ? RandomNumberGenerator.GetBytes(16) : Guid.NewGuid().ToByteArray(bigEndian: true);
        var frame = new byte[(int)size];
        var writer = new PacketWriter(frame);
        WriteHeader(ref writer, topic, packetIdentifier, (int)remaining, properties);
        WriteCommonProperties(ref writer, expiry, correlation, application: !payload.IsEmpty);
        writer.Byte(0x08);
        writer.Text(responseTopic);
        if (!deployment) { WriteUserProperty(ref writer, "__protVer", "1.0"); }
        writer.Bytes(payload);
        return (frame, correlation);
    }

    // The host checks grant authorization and calculates remaining expiry before encoding.
    internal static byte[] EncodeDeploymentReply(MqttPublishProperties request, string requestTopic, string replyTopic,
        ushort packetIdentifier, uint remainingExpiry, ReadOnlySpan<byte> payload, int maxPacketBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        ArgumentOutOfRangeException.ThrowIfZero(packetIdentifier);
        if (!MqttDeploymentRequest.IsAdmitted(request, requestTopic, replyTopic) ||
            remainingExpiry == 0 || remainingExpiry > request.MessageExpiryInterval || payload.IsEmpty)
        {
            throw Invalid("The MQTT deployment reply needs an admitted exchange, remaining expiry, and nonempty JSON.");
        }
        var remaining = PublishRemainingSize(s_utf8.GetByteCount(replyTopic), JsonPropertiesSize, payload.Length);
        var size = PacketSize(remaining);
        if (size > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT deployment reply exceeds its packet byte limit.");
        }
        var frame = new byte[(int)size];
        var writer = new PacketWriter(frame);
        WriteHeader(ref writer, replyTopic, packetIdentifier, (int)remaining, JsonPropertiesSize);
        WriteCommonProperties(ref writer, remainingExpiry, request.CorrelationData.Span, application: true);
        writer.Bytes(payload);
        return frame;
    }

    // The transport must authorize the response topic and allocate a session-local packet identifier first.
    internal static byte[] EncodeReply(MqttPublishProperties request, ushort packetIdentifier, uint expiry,
        string status, ReadOnlySpan<byte> payload, int maxPacketBytes, string? transactionId = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        ArgumentOutOfRangeException.ThrowIfZero(packetIdentifier);
        var application = status == "200";
        if (request.ResponseTopic is not { } topic || !CatalogBindingSyntax.IsMqttTopicName(topic) ||
            string.Equals(topic, request.Topic, StringComparison.Ordinal))
        {
            throw Invalid("The MQTT reply needs the request's concrete Response Topic.");
        }
        if (transactionId is not null && (!application || !CatalogBindingSyntax.IsMqttString(transactionId)))
        {
            throw Invalid("Only an application reply can carry a valid transaction ID.");
        }
        var reply = new MqttPublishProperties(topic, 1, false, null, request.CorrelationData, expiry,
            application ? "application/json" : null, application ? (byte)1 : null,
            !application ? [new("__stat", status)] :
                transactionId is null ? [new("__protVer", "1.0"), new("__stat", status)] :
                    [new("__protVer", "1.0"), new("__stat", status), new("xregtxid", transactionId)]);
        if (status == "204" || !MqttEnvelope.TryValidateReply(reply, topic, request.CorrelationData.Span, payload.Length, out _))
        {
            throw Invalid("The MQTT reply payload and properties do not meet the binding contract.");
        }

        var topicBytes = s_utf8.GetByteCount(topic);
        var propertyBytes = ReplyPropertySize(application, transactionId);
        var remaining = PublishRemainingSize(topicBytes, propertyBytes, payload.Length);
        var size = PacketSize(remaining);
        if (size > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT reply exceeds its packet byte limit.");
        }
        var result = new byte[(int)size];
        var writer = new PacketWriter(result);
        WriteHeader(ref writer, topic, packetIdentifier, (int)remaining, propertyBytes);
        WriteCommonProperties(ref writer, expiry, request.CorrelationData.Span, application);
        foreach (var (name, value) in reply.UserProperties)
        {
            WriteUserProperty(ref writer, name, value);
        }
        writer.Bytes(payload);
        return result;
    }

    private static void WriteHeader(ref PacketWriter writer, string topic, ushort identifier, int remaining, int properties)
    {
        writer.Byte(0x32);
        writer.VariableInteger(remaining);
        writer.Text(topic);
        writer.UInt16(identifier);
        writer.VariableInteger(properties);
    }

    private static void WriteCommonProperties(ref PacketWriter writer, uint expiry,
        scoped ReadOnlySpan<byte> correlation, bool application)
    {
        writer.Byte(0x02);
        writer.UInt32(expiry);
        writer.Byte(0x09);
        writer.UInt16((ushort)correlation.Length);
        writer.Bytes(correlation);
        if (application)
        {
            writer.Byte(0x01);
            writer.Byte(1);
            writer.Byte(0x03);
            writer.Text("application/json");
        }
    }

    private static void WriteUserProperty(ref PacketWriter writer, string name, string value)
    {
        writer.Byte(0x26);
        writer.Text(name);
        writer.Text(value);
    }

    internal static int ReplyPayloadLimit(string responseTopic, int maxPacketBytes, int upperBound, string? transactionId = null) =>
        PayloadLimit(responseTopic, maxPacketBytes, upperBound, ReplyPropertySize(application: true, transactionId));

    internal static int DeploymentReplyPayloadLimit(string responseTopic, int maxPacketBytes, int upperBound) =>
        CatalogBindingSyntax.IsMqttTopicName(responseTopic)
            ? PayloadLimit(responseTopic, maxPacketBytes, upperBound, JsonPropertiesSize)
            : throw Invalid("The MQTT deployment reply needs a concrete configured topic.");

    internal static int DeploymentRequestPayloadLimit(string topic, string responseTopic, int maxPacketBytes, int upperBound) =>
        topic != responseTopic && CatalogBindingSyntax.IsMqttTopicName(topic) && CatalogBindingSyntax.IsMqttTopicName(responseTopic)
            ? PayloadLimit(topic, maxPacketBytes, upperBound, RequestPropertiesSize(responseTopic))
            : throw Invalid("The MQTT deployment request needs distinct configured topics.");

    private static int RequestPropertiesSize(string responseTopic) =>
        JsonPropertiesSize + 3 + s_utf8.GetByteCount(responseTopic);

    private static int PayloadLimit(string responseTopic, int maxPacketBytes, int upperBound, int propertyBytes)
    {
        var topicBytes = s_utf8.GetByteCount(responseTopic);
        var low = 0;
        var high = Math.Min(upperBound, maxPacketBytes);
        while (low < high)
        {
            var candidate = low + (int)(((long)high - low + 1) / 2);
            if (PacketSize(PublishRemainingSize(topicBytes, propertyBytes, candidate)) <= maxPacketBytes)
            {
                low = candidate;
            }
            else
            {
                high = candidate - 1;
            }
        }
        return low;
    }

    private static int ReplyPropertySize(bool application, string? transactionId)
    {
        const int envelope = 5 + 19 + 5 + 6 + 3; // Expiry, correlation and __stat.
        var transaction = transactionId is null ? 0 : 5 + "xregtxid".Length + s_utf8.GetByteCount(transactionId);
        return application ? envelope + 5 + "__protVer".Length + "1.0".Length + 2 + 3 + "application/json".Length + transaction : envelope;
    }

    private static long PublishRemainingSize(int topicBytes, int propertyBytes, int payloadBytes) =>
        2L + topicBytes + 2 + VariableIntegerSize(propertyBytes) + propertyBytes + payloadBytes;

    private static long PacketSize(long remaining) => remaining > 268_435_455
        ? long.MaxValue : remaining + 1 + VariableIntegerSize((int)remaining);

    // The supplied frame is caller-owned and must remain unchanged while the decoded packet is used.
    // This profile does not negotiate inbound topic aliases.
    internal static MqttPublishPacket Decode(ReadOnlyMemory<byte> frame, int maxPacketBytes, int maxUserProperties)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(maxUserProperties);
        if (frame.Length > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT PUBLISH packet exceeds its byte limit.");
        }

        var wire = new MqttPacketStream.Cursor(frame);
        var header = wire.Byte();
        var qos = (header >> 1) & 3;
        var duplicate = (header & 8) != 0;
        if ((header >> 4) != 3 || qos == 3 || qos == 0 && duplicate ||
            wire.VariableInteger() != wire.Remaining)
        {
            throw Invalid("Invalid MQTT PUBLISH header or remaining length.");
        }
        var topic = wire.Text();
        if (!CatalogBindingSyntax.IsMqttTopicName(topic))
        {
            throw Invalid("A delivered MQTT PUBLISH needs a concrete Topic Name.");
        }
        ushort? identifier = qos == 0 ? null : wire.UInt16();
        if (identifier == 0) { throw Invalid("An MQTT packet identifier must be nonzero."); }

        var propertyLength = wire.VariableInteger();
        var properties = new MqttPacketStream.Cursor(wire.Take(propertyLength));
        string? responseTopic = null;
        string? contentType = null;
        ReadOnlyMemory<byte> correlation = default;
        var hasCorrelation = false;
        uint? expiry = null;
        byte? format = null;
        var users = new List<KeyValuePair<string, string>>();
        while (properties.Remaining != 0)
        {
            switch (properties.VariableInteger())
            {
                case 0x01 when format is null:
                    format = properties.Byte();
                    if (format > 1) { throw Invalid("Invalid MQTT Payload Format Indicator."); }
                    break;
                case 0x02 when expiry is null:
                    expiry = BinaryPrimitives.ReadUInt32BigEndian(properties.Take(4).Span);
                    break;
                case 0x03 when contentType is null:
                    contentType = properties.Text();
                    break;
                case 0x08 when responseTopic is null:
                    responseTopic = properties.Text();
                    if (!CatalogBindingSyntax.IsMqttTopicName(responseTopic))
                    {
                        throw Invalid("Invalid MQTT Response Topic.");
                    }
                    break;
                case 0x09 when !hasCorrelation:
                    correlation = properties.Take(properties.UInt16());
                    hasCorrelation = true;
                    break;
                case 0x0b:
                    if (properties.VariableInteger() == 0) { throw Invalid("Invalid MQTT Subscription Identifier."); }
                    break;
                case 0x26:
                    if (users.Count == maxUserProperties)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded,
                            "The MQTT PUBLISH exceeds its User Property limit.");
                    }
                    users.Add(new(properties.Text(), properties.Text()));
                    break;
                default:
                    throw Invalid("An MQTT PUBLISH property is unsupported or repeated.");
            }
        }
        return new(new(topic, qos, (header & 1) != 0, responseTopic, correlation, expiry, contentType, format,
            users.AsReadOnly()), identifier, duplicate, wire.Take(wire.Remaining));
    }

    private static FederationException Invalid(string message) => new(FederationErrorCode.InvalidPackage, message);
}
