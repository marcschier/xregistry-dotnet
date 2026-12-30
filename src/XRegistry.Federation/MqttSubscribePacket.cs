// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using XRegistry.Models;

namespace XRegistry.Federation;

internal static class MqttSubscribePacket
{
    internal static byte[] Encode(string topic, ushort packetIdentifier, int maxPacketBytes, bool retainAsPublished = false,
        bool serveRegistry = false)
    {
        ArgumentNullException.ThrowIfNull(topic);
        ArgumentOutOfRangeException.ThrowIfZero(packetIdentifier);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        if (!(serveRegistry ? CatalogBindingSyntax.IsMqttTopicBase(topic) : CatalogBindingSyntax.IsMqttTopicName(topic)) ||
            topic.StartsWith("$share/", StringComparison.Ordinal))
        {
            throw new ArgumentException("A literal, non-shared MQTT Topic Name is required.", nameof(topic));
        }

        if (serveRegistry) { topic += "/#"; }
        var remaining = 6 + Encoding.UTF8.GetByteCount(topic);
        var size = 1 + MqttPacketStream.VariableIntegerSize(remaining) + remaining;
        if (size > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT SUBSCRIBE exceeds its packet byte limit.");
        }
        var frame = new byte[size];
        var writer = new MqttPacketStream.PacketWriter(frame);
        writer.Byte(0x82);
        writer.VariableInteger(remaining);
        writer.UInt16(packetIdentifier);
        writer.Byte(0);
        writer.Text(topic);
        writer.Byte(retainAsPublished ? (byte)0x29 : (byte)0x21); // QoS 1 and retain handling 2.
        return frame;
    }

    internal static void RequireAcknowledgment(ReadOnlyMemory<byte> frame, ushort packetIdentifier, int maxPacketBytes,
        int maxUserProperties)
    {
        ArgumentOutOfRangeException.ThrowIfZero(packetIdentifier);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(maxUserProperties);
        if (frame.Length > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT SUBACK exceeds its packet byte limit.");
        }
        var wire = new MqttPacketStream.Cursor(frame);
        if (wire.Byte() != 0x90 || wire.VariableInteger() != wire.Remaining || wire.UInt16() != packetIdentifier)
        {
            throw Invalid("The MQTT SUBACK does not match the outstanding subscription.");
        }
        var properties = new MqttPacketStream.Cursor(wire.Take(wire.VariableInteger()));
        var hasReasonString = false;
        var users = 0;
        while (properties.Remaining > 0)
        {
            switch (properties.VariableInteger())
            {
                case 0x1f when !hasReasonString:
                    _ = properties.Text();
                    hasReasonString = true;
                    break;
                case 0x26:
                    if (users++ == maxUserProperties)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded,
                            "The MQTT SUBACK exceeds its User Property limit.");
                    }
                    _ = properties.Text();
                    _ = properties.Text();
                    break;
                default:
                    throw Invalid("An MQTT SUBACK property is unsupported or repeated.");
            }
        }
        if (wire.Remaining != 1)
        {
            throw Invalid("The MQTT SUBACK must acknowledge exactly one subscription.");
        }
        switch (wire.Byte())
        {
            case 0x01: return;
            case 0x00:
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The MQTT broker did not grant QoS 1 for the subscription.");
            case 0x87:
                throw new FederationException(FederationErrorCode.PolicyDenied, "The MQTT broker denied the subscription.");
            case 0x80 or 0x83 or 0x8f or 0x91 or 0x97 or 0x9e or 0xa1 or 0xa2:
                throw new FederationException(FederationErrorCode.Unavailable, "The MQTT broker rejected the subscription.");
            default:
                throw Invalid("The MQTT SUBACK reason cannot acknowledge this QoS 1 subscription.");
        }
    }

    private static FederationException Invalid(string message) => new(FederationErrorCode.InvalidPackage, message);
}
