// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;

namespace XRegistry;

internal static class JsonStringEncoding
{
    internal const int ChunkSize = 256;

    internal static long Base64Length(int bytes) => 4L * ((bytes + 2L) / 3);

    internal static bool TryCountBase64(ReadOnlySpan<byte> bytes, long limit, CancellationToken token, out long size)
    {
        size = Base64Length(bytes.Length);
        if (size > limit) { return false; }

        Span<char> encoded = stackalloc char[ChunkSize];
        Span<char> escaped = stackalloc char[ChunkSize];
        const int chunkBytes = ChunkSize / 4 * 3;
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var length = Math.Min(bytes.Length, chunkBytes);
            if (!Convert.TryToBase64Chars(bytes[..length], encoded, out var written))
            {
                throw new InvalidOperationException("The base64 sizing buffer cannot hold one chunk.");
            }
            size -= written;
            ReadOnlySpan<char> remaining = encoded[..written];
            while (!remaining.IsEmpty)
            {
                size += CountChunk(ref remaining, escaped);
            }
            if (size > limit) { return false; }
            bytes = bytes[length..];
        }
        return true;
    }

    internal static int CountChunk(ref ReadOnlySpan<char> remaining, scoped Span<char> scratch)
    {
        var length = Math.Min(remaining.Length, scratch.Length);
        // Keep a surrogate pair together at the input boundary.
        if (length < remaining.Length && char.IsHighSurrogate(remaining[length - 1])) { length--; }
        var status = JavaScriptEncoder.Default.Encode(remaining[..length], scratch, out var consumed, out var written);
        if (status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall) || consumed == 0)
        {
            throw new InvalidOperationException("The default JSON string encoder did not consume input.");
        }
        remaining = remaining[consumed..];
        return Encoding.UTF8.GetByteCount(scratch[..written]);
    }
}
