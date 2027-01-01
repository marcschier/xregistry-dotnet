// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;

namespace XRegistry.Federation;

internal static class OpcUaLabelKey
{
    internal static bool IsValid(string? key)
    {
        if (string.IsNullOrEmpty(key)) { return false; }
        var remaining = key.AsSpan();
        var count = 0;
        while (!remaining.IsEmpty)
        {
            if (++count > 512 || Rune.DecodeFromUtf16(remaining, out var scalar, out var consumed) !=
                OperationStatus.Done || Rune.IsControl(scalar))
            {
                return false;
            }
            remaining = remaining[consumed..];
        }
        return true;
    }
}
