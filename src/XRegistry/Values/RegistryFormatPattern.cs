// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry;

internal static class RegistryFormatPattern
{
    internal static bool Matches(string pattern, string value, Action<long>? spend = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        spend?.Invoke((long)pattern.Length + value.Length + 1);
        var first = pattern.IndexOf('*');
        if (first < 0)
        {
            return string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase);
        }

        var last = pattern.LastIndexOf('*');
        var prefix = pattern.AsSpan(0, first);
        var suffix = pattern.AsSpan(last + 1);
        var text = value.AsSpan();
        if (text.Length < prefix.Length + suffix.Length ||
            !text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var position = prefix.Length;
        var end = text.Length - suffix.Length;
        for (var start = first + 1; start < last;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = pattern.IndexOf('*', start);
            var part = pattern.AsSpan(start, next - start);
            if (!part.IsEmpty)
            {
                var remaining = end - position;
                spend?.Invoke(((long)remaining + 1) * part.Length);
                var found = text.Slice(position, remaining).IndexOf(part, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    return false;
                }
                position += found + part.Length;
            }
            start = next + 1;
        }
        return true;
    }
}
