// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

internal sealed record MqttPubAckPacket(ushort PacketIdentifier, byte ReasonCode)
{
    // PUBACK reports the MQTT hop's acceptance, never the application's result.
    internal bool Accepted => ReasonCode < 0x80;

    internal static byte[] EncodeSuccess(ushort packetIdentifier)
    {
        ArgumentOutOfRangeException.ThrowIfZero(packetIdentifier);
        return [0x40, 2, (byte)(packetIdentifier >> 8), (byte)packetIdentifier];
    }

    internal static MqttPubAckPacket Decode(ReadOnlyMemory<byte> frame, ushort expectedPacketIdentifier,
        int maxPacketBytes, int maxUserProperties)
    {
        ArgumentOutOfRangeException.ThrowIfZero(expectedPacketIdentifier);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 4);
        ArgumentOutOfRangeException.ThrowIfNegative(maxUserProperties);
        if (frame.Length > maxPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT PUBACK exceeds its packet byte limit.");
        }
        var wire = new MqttPacketStream.Cursor(frame);
        if (wire.Byte() != 0x40 || wire.VariableInteger() != wire.Remaining)
        {
            throw Invalid("Invalid MQTT PUBACK header or remaining length.");
        }
        var identifier = wire.UInt16();
        if (identifier != expectedPacketIdentifier)
        {
            throw Invalid("The MQTT PUBACK does not identify the outstanding publication.");
        }
        var reason = wire.Remaining == 0 ? (byte)0 : wire.Byte();
        if (reason is not (0x00 or 0x10 or 0x80 or 0x83 or 0x87 or 0x90 or 0x91 or 0x97 or 0x99))
        {
            throw Invalid("The MQTT PUBACK reason code is not defined.");
        }
        if (wire.Remaining > 0)
        {
            if (wire.VariableInteger() != wire.Remaining)
            {
                throw Invalid("The MQTT PUBACK property length is inconsistent.");
            }
            var hasReasonString = false;
            var users = 0;
            while (wire.Remaining > 0)
            {
                switch (wire.VariableInteger())
                {
                    case 0x1f when !hasReasonString:
                        _ = wire.Text();
                        hasReasonString = true;
                        break;
                    case 0x26:
                        if (users++ == maxUserProperties)
                        {
                            throw new FederationException(FederationErrorCode.LimitExceeded,
                                "The MQTT PUBACK exceeds its User Property limit.");
                        }
                        _ = wire.Text();
                        _ = wire.Text();
                        break;
                    default:
                        throw Invalid("An MQTT PUBACK property is unsupported or repeated.");
                }
            }
        }
        return new(identifier, reason);
    }

    private static FederationException Invalid(string message) => new(FederationErrorCode.InvalidPackage, message);
}
