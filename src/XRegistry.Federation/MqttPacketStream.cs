// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Text;
using XRegistry.Models;

namespace XRegistry.Federation;

internal static class MqttPacketStream
{
    private static readonly UTF8Encoding s_utf8 = new(false, true);

    internal static int VariableIntegerSize(int value) => value switch
    {
        < 128 => 1,
        < 16_384 => 2,
        < 2_097_152 => 3,
        _ => 4
    };

    internal ref struct PacketWriter(Span<byte> bytes)
    {
        private Span<byte> _bytes = bytes;

        internal void Byte(byte value) { _bytes[0] = value; _bytes = _bytes[1..]; }
        internal void UInt16(ushort value) { BinaryPrimitives.WriteUInt16BigEndian(_bytes, value); _bytes = _bytes[2..]; }
        internal void UInt32(uint value) { BinaryPrimitives.WriteUInt32BigEndian(_bytes, value); _bytes = _bytes[4..]; }
        internal void Bytes(scoped ReadOnlySpan<byte> value) { value.CopyTo(_bytes); _bytes = _bytes[value.Length..]; }

        internal void Text(string value)
        {
            var count = s_utf8.GetByteCount(value);
            UInt16(checked((ushort)count));
            _ = s_utf8.GetBytes(value.AsSpan(), _bytes);
            _bytes = _bytes[count..];
        }

        internal void VariableInteger(int value)
        {
            do
            {
                var part = value & 127;
                value >>= 7;
                Byte((byte)(value == 0 ? part : part | 128));
            } while (value != 0);
        }
    }

    internal struct Cursor(ReadOnlyMemory<byte> bytes)
    {
        private int _offset;
        internal readonly int Remaining => bytes.Length - _offset;

        internal ReadOnlyMemory<byte> Take(int length)
        {
            if (length > Remaining)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "The MQTT packet or property is truncated.");
            }
            var value = bytes.Slice(_offset, length);
            _offset += length;
            return value;
        }

        internal byte Byte() => Take(1).Span[0];
        internal ushort UInt16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2).Span);

        internal int VariableInteger()
        {
            var value = ReadVariableInteger(bytes.Span[_offset..], out var consumed);
            _offset += consumed;
            return value;
        }

        internal string Text()
        {
            var data = Take(UInt16());
            try
            {
                var text = s_utf8.GetString(data.Span);
                if (CatalogBindingSyntax.IsMqttString(text)) { return text; }
            }
            catch (DecoderFallbackException exception)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "Invalid MQTT UTF-8 string.",
                    innerException: exception);
            }
            throw new FederationException(FederationErrorCode.InvalidPackage, "Invalid MQTT UTF-8 string.");
        }
    }

    internal static async ValueTask<byte[]?> ReadAsync(Stream stream, int maxPacketBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        cancellationToken.ThrowIfCancellationRequested();
        var header = new byte[5];
        if (await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) == 0)
        {
            return null;
        }

        var cursor = 1;
        do
        {
            if (cursor == header.Length ||
                await stream.ReadAsync(header.AsMemory(cursor, 1), cancellationToken).ConfigureAwait(false) == 0)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "The MQTT frame length is invalid or truncated.");
            }
        } while ((header[cursor++] & 0x80) != 0);

        var remaining = ReadVariableInteger(header.AsSpan(1, cursor - 1), out _);
        if (remaining > maxPacketBytes - cursor)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT frame exceeds its packet byte limit.");
        }
        var packet = new byte[cursor + remaining];
        header.AsSpan(0, cursor).CopyTo(packet);
        var count = await stream.ReadAtLeastAsync(packet.AsMemory(cursor), remaining, false, cancellationToken)
            .ConfigureAwait(false);
        if (count != remaining)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, "The MQTT frame body is truncated.");
        }
        return packet;
    }

    internal static int ReadVariableInteger(ReadOnlySpan<byte> bytes, out int consumed)
    {
        var value = 0;
        for (var index = 0; index < Math.Min(bytes.Length, 4); index++)
        {
            var part = bytes[index];
            value |= (part & 0x7f) << (7 * index);
            if ((part & 0x80) != 0) { continue; }
            if (index != 0 && part == 0)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "An MQTT variable byte integer is not canonical.");
            }
            consumed = index + 1;
            return value;
        }
        throw new FederationException(FederationErrorCode.InvalidPackage, "An MQTT variable byte integer exceeds four bytes or is truncated.");
    }
}
