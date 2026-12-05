// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using XRegistry.Models;

namespace XRegistry.Federation;

internal sealed record MqttConnectionLimits(uint MaximumPacketBytes, ushort ReceiveMaximum, ushort KeepAliveSeconds);

/// <summary>Optional broker credentials for an MQTT CONNECT sent over authenticated TLS.</summary>
/// <param name="userName">The broker user name.</param>
/// <param name="password">The binary MQTT password. Keep this memory valid and unchanged while the client uses it.</param>
/// <remarks>Broker credentials do not identify or authorize a Registry caller.</remarks>
public sealed class MqttConnectCredentials(string userName, ReadOnlyMemory<byte> password)
{
    internal string UserName { get; } = userName;
    internal ReadOnlyMemory<byte> Password { get; } = password;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(UserName);
        if (!CatalogBindingSyntax.IsMqttString(UserName) || Password.Length is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentException("MQTT CONNECT needs a valid broker user name and a bounded nonempty password.");
        }
    }
}

internal static class MqttConnectHandshake
{
    internal static ValueTask<MqttConnectionLimits> OpenAsync(Stream stream, string clientId,
        ushort keepAliveSeconds, int maxInboundPacketBytes, int maxOutboundPacketBytes,
        CancellationToken cancellationToken) =>
        OpenAsync(stream, clientId, keepAliveSeconds, maxInboundPacketBytes, maxOutboundPacketBytes,
            credentials: null, cancellationToken);

    // The caller supplies an exclusively owned, server-authenticated TLS connection when credentials are used.
    internal static async ValueTask<MqttConnectionLimits> OpenAsync(Stream stream, string clientId,
        ushort keepAliveSeconds, int maxInboundPacketBytes, int maxOutboundPacketBytes, MqttConnectCredentials? credentials,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInboundPacketBytes, 5);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutboundPacketBytes, 2);
        cancellationToken.ThrowIfCancellationRequested();
        var connect = Encode(clientId, keepAliveSeconds, maxInboundPacketBytes, credentials, maxOutboundPacketBytes);
        try
        {
            await stream.WriteAsync(connect, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (credentials is not null) { CryptographicOperations.ZeroMemory(connect); }
        }
        var reply = await MqttPacketStream.ReadAsync(stream, maxInboundPacketBytes, cancellationToken)
            .ConfigureAwait(false);
        if (reply is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The broker disconnected before returning CONNACK.");
        }
        return DecodeAck(reply, keepAliveSeconds, maxOutboundPacketBytes);
    }

    internal static byte[] Encode(string clientId, ushort keepAliveSeconds, int maxInboundPacketBytes) =>
        Encode(clientId, keepAliveSeconds, maxInboundPacketBytes, credentials: null, int.MaxValue);

    internal static byte[] Encode(string clientId, ushort keepAliveSeconds, int maxInboundPacketBytes,
        MqttConnectCredentials? credentials, int maxOutboundPacketBytes)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxInboundPacketBytes, 5);
        if (clientId.Length is < 1 or > 23 || !clientId.All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("A portable MQTT client ID needs one to 23 ASCII letters or digits.", nameof(clientId));
        }
        credentials?.Validate();
        var remaining = 21 + clientId.Length +
            (credentials is null ? 0 : 4 + Encoding.UTF8.GetByteCount(credentials.UserName) + credentials.Password.Length);
        var size = 1 + MqttPacketStream.VariableIntegerSize(remaining) + remaining;
        if (size > maxOutboundPacketBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT CONNECT exceeds its packet byte limit.");
        }

        var frame = new byte[size];
        var wire = new MqttPacketStream.PacketWriter(frame);
        wire.Byte(0x10);
        wire.VariableInteger(remaining);
        wire.Text("MQTT");
        wire.Byte(5);
        wire.Byte(credentials is null ? (byte)0x02 : (byte)0xc2);
        wire.UInt16(keepAliveSeconds);
        wire.Byte(8);
        wire.Byte(0x21);
        wire.UInt16(1);
        wire.Byte(0x27);
        wire.UInt32((uint)maxInboundPacketBytes);
        wire.Text(clientId);
        if (credentials is not null)
        {
            wire.Text(credentials.UserName);
            wire.UInt16((ushort)credentials.Password.Length);
            wire.Bytes(credentials.Password.Span);
        }
        return frame;
    }

    private static MqttConnectionLimits DecodeAck(ReadOnlyMemory<byte> frame, ushort keepAlive, int outboundLimit)
    {
        var wire = new MqttPacketStream.Cursor(frame);
        if (wire.Byte() != 0x20 || wire.VariableInteger() != wire.Remaining || wire.Byte() != 0)
        {
            throw Invalid("Invalid MQTT CONNACK header or session flags for a clean start.");
        }
        var reason = wire.Byte();
        if (reason is not (0 or 0x80 or 0x81 or 0x82 or 0x83 or 0x84 or 0x85 or 0x86 or 0x87 or 0x88 or 0x89 or
            0x8a or 0x8c or 0x90 or 0x95 or 0x97 or 0x99 or 0x9a or 0x9b or 0x9c or 0x9d or 0x9f))
        {
            throw Invalid("The MQTT CONNACK reason code is not defined.");
        }
        if (wire.VariableInteger() != wire.Remaining)
        {
            throw Invalid("The MQTT CONNACK property length is inconsistent.");
        }

        var actualPacketBytes = (uint)outboundLimit;
        var receiveMaximum = ushort.MaxValue;
        byte maximumQos = 2;
        var seen = new HashSet<int>();
        var userProperties = 0;
        while (wire.Remaining != 0)
        {
            var property = wire.VariableInteger();
            if (property != 0x26 && !seen.Add(property))
            {
                throw Invalid("An MQTT CONNACK singleton property is repeated.");
            }
            switch (property)
            {
                case 0x11:
                    _ = wire.Take(4);
                    break;
                case 0x12 or 0x1a or 0x1c or 0x1f:
                    _ = wire.Text();
                    break;
                case 0x13:
                    keepAlive = wire.UInt16();
                    break;
                case 0x21:
                    receiveMaximum = wire.UInt16();
                    if (receiveMaximum == 0) { throw Invalid("The MQTT Receive Maximum cannot be zero."); }
                    break;
                case 0x22:
                    _ = wire.UInt16();
                    break;
                case 0x24:
                    maximumQos = wire.Byte();
                    if (maximumQos > 1) { throw Invalid("Invalid MQTT Maximum QoS property."); }
                    break;
                case 0x25 or 0x28 or 0x29 or 0x2a:
                    if (wire.Byte() > 1) { throw Invalid("Invalid MQTT CONNACK Boolean property."); }
                    break;
                case 0x26:
                    if (++userProperties > 64)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT CONNACK exceeds its User Property limit.");
                    }
                    _ = wire.Text();
                    _ = wire.Text();
                    break;
                case 0x27:
                    var brokerLimit = BinaryPrimitives.ReadUInt32BigEndian(wire.Take(4).Span);
                    if (brokerLimit == 0) { throw Invalid("The MQTT Maximum Packet Size cannot be zero."); }
                    actualPacketBytes = Math.Min(actualPacketBytes, brokerLimit);
                    break;
                default:
                    throw Invalid("The MQTT CONNACK contains an unsupported property.");
            }
        }
        if (reason != 0)
        {
            throw new FederationException(reason is 0x86 or 0x87 ? FederationErrorCode.PolicyDenied :
                FederationErrorCode.Unavailable, "The MQTT broker rejected the connection.");
        }
        if (maximumQos == 0)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "The MQTT broker does not support QoS 1.");
        }
        return new(actualPacketBytes, receiveMaximum, keepAlive);
    }

    private static FederationException Invalid(string message) => new(FederationErrorCode.InvalidPackage, message);
}
