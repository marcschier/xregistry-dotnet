// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;

namespace XRegistry.Validation;

internal static class AvroIdlIdentifier
{
    internal static bool IsStart(Rune value)
        => value.IsAscii
            ? char.IsAsciiLetter((char)value.Value) || value.Value == '_'
            : Contains(AvroIdlIdentifierData.Start, value.Value);

    internal static bool IsContinue(Rune value)
        => value.IsAscii
            ? char.IsAsciiLetterOrDigit((char)value.Value) || value.Value == '_'
            : Contains(AvroIdlIdentifierData.Continue, value.Value);

    internal static bool IsPart(string value, CancellationToken cancellationToken)
    {
        if (value.Length == 0 || !Rune.TryGetRuneAt(value, 0, out var first) || !IsStart(first))
        {
            return false;
        }
        var count = 0;
        for (var index = first.Utf16SequenceLength; index < value.Length;)
        {
            if ((count++ & 1023) == 0) { cancellationToken.ThrowIfCancellationRequested(); }
            if (!Rune.TryGetRuneAt(value, index, out var next) || !IsContinue(next)) { return false; }
            index += next.Utf16SequenceLength;
        }
        return true;
    }

    private static bool Contains(ReadOnlySpan<int> ranges, int value)
    {
        var low = 0;
        var high = ranges.Length / 2 - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var start = ranges[middle * 2];
            var end = ranges[middle * 2 + 1];
            if (value < start) { high = middle - 1; }
            else if (value > end) { low = middle + 1; }
            else { return true; }
        }
        return false;
    }
}
