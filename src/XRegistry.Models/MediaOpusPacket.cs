// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Models;

internal static class MediaOpusPacket
{
    internal static int DurationSamples(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty) { throw Invalid(); }
        var config = packet[0] >> 3;
        var frameSamples = config switch
        {
            < 12 => (config & 3) == 3 ? 2_880 : 480 << (config & 3),
            < 16 => 480 << (config & 1),
            _ => 120 << (config & 3)
        };
        var frameCode = packet[0] & 3;
        var data = packet[1..];
        var count = frameCode == 0 ? 1 : 2;
        var variable = frameCode == 2;
        if (frameCode == 3)
        {
            if (data.IsEmpty) { throw Invalid(); }
            count = data[0] & 0x3F;
            variable = (data[0] & 0x80) != 0;
            if ((data[0] & 0x40) == 0) { data = data[1..]; }
            else
            {
                data = data[1..];
                var padding = 0;
                byte octet;
                do
                {
                    if (data.IsEmpty) { throw Invalid(); }
                    octet = data[0];
                    data = data[1..];
                    var bytes = octet == 255 ? 254 : octet;
                    if (bytes > data.Length - padding) { throw Invalid(); }
                    padding += bytes;
                } while (octet == 255);
                data = data[..(data.Length - padding)];
            }
        }
        var duration = count * frameSamples;
        if (count == 0 || duration > 5_760) { throw Invalid(); }
        if (variable)
        {
            var lengths = 0;
            for (var frame = 1; frame < count; frame++)
            {
                if (data.IsEmpty) { throw Invalid(); }
                var first = data[0];
                data = data[1..];
                if (first < 252) { lengths += first; }
                else
                {
                    if (data.IsEmpty) { throw Invalid(); }
                    lengths += first + 4 * data[0];
                    data = data[1..];
                }
            }
            if (lengths > data.Length || data.Length - lengths > 1_275) { throw Invalid(); }
        }
        else if (data.Length % count != 0 || data.Length / count > 1_275)
        {
            throw Invalid();
        }
        return duration;
    }

    private static InvalidDataException Invalid() =>
        new("The Opus packet has invalid framing, length or duration.");
}
