// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Security.Cryptography;

namespace XRegistry.Federation;

internal readonly record struct DeploymentAppendProgress(ulong NextOffset, bool Appended);

// The stage owner holds exclusive access and records NextOffset durably only after AppendAsync returns.
// Keep the verified file exclusively open through publication so no later append can change those bytes.
internal static class DeploymentStageContent
{
    private const int HashBufferBytes = 64 * 1024;

    internal static async ValueTask<DeploymentAppendProgress> AppendAsync(FileStream file, DeploymentDescriptor descriptor,
        ulong acceptedOffset, ulong requestedOffset, ReadOnlyMemory<byte> chunk, int maxChunkBytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        cancellationToken.ThrowIfCancellationRequested();
        CheckSize(descriptor);
        if (acceptedOffset > descriptor.Size)
        {
            throw Integrity("The recorded stage offset exceeds its declared size.");
        }
        if (requestedOffset != acceptedOffset)
        {
            return new(acceptedOffset, Appended: false);
        }
        if (chunk.IsEmpty)
        {
            throw new RegistryException(new("invalid_request", "/data", "An append chunk must not be empty."));
        }
        if (chunk.Length > maxChunkBytes || (ulong)chunk.Length > descriptor.Size - acceptedOffset)
        {
            throw Limit("The append would exceed the chunk limit or the declared stage size.");
        }

        RestoreAcceptedPrefix(file, (long)acceptedOffset);
        file.Position = (long)acceptedOffset;
        await file.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        file.Flush(flushToDisk: true);
        return new(acceptedOffset + (ulong)chunk.Length, Appended: true);
    }

    internal static async ValueTask VerifyAsync(FileStream file, DeploymentDescriptor descriptor, ulong acceptedOffset,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(descriptor);
        cancellationToken.ThrowIfCancellationRequested();
        CheckSize(descriptor);
        if (acceptedOffset != descriptor.Size)
        {
            throw Integrity("The stage has not accepted the declared number of bytes.");
        }
        if (RestoreAcceptedPrefix(file, (long)acceptedOffset))
        {
            file.Flush(flushToDisk: true);
        }
        file.Position = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(HashBufferBytes);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var remaining = (long)acceptedOffset;
            while (remaining > 0)
            {
                var read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, HashBufferBytes)),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0) { throw Integrity("The stage ended before the declared byte count."); }
                hash.AppendData(buffer.AsSpan(0, read));
                remaining -= read;
            }
            cancellationToken.ThrowIfCancellationRequested();
            var digest = "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(descriptor.Digest, digest, StringComparison.Ordinal))
            {
                throw Integrity("The digest of the staged bytes does not match the descriptor.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            file.Position = 0;
        }
    }

    private static bool RestoreAcceptedPrefix(FileStream file, long acceptedLength)
    {
        var actualLength = file.Length;
        if (actualLength < acceptedLength)
        {
            throw Integrity("The stage lost bytes that its recorded offset had already accepted.");
        }
        if (actualLength == acceptedLength) { return false; }
        file.SetLength(acceptedLength);
        return true;
    }

    private static void CheckSize(DeploymentDescriptor descriptor)
    {
        if (descriptor.Size > long.MaxValue)
        {
            throw Limit("The stage is too large for the receiver's file storage.");
        }
    }

    private static RegistryException Integrity(string message) => new(new("integrity_error", "/data", message));
    private static RegistryException Limit(string message) => new(new("limit_exceeded", "/data", message));
}
