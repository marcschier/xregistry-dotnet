// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Models;

/// <summary>Inclusive source, cumulative metadata byte and JSON node, and probe limits for forward OpenUSD resolution.</summary>
public sealed class OpenUsdResolutionLimits
{
    /// <summary>Creates finite limits; at most two metadata probes are permitted.</summary>
    public OpenUsdResolutionLimits(int maxSourceUtf8Bytes, int maxMetadataBytes, int maxProbes = 2,
        int maxMetadataNodes = 200_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSourceUtf8Bytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxMetadataBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(maxProbes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxProbes, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(maxMetadataNodes);
        MaxSourceUtf8Bytes = maxSourceUtf8Bytes;
        MaxMetadataBytes = maxMetadataBytes;
        MaxProbes = maxProbes;
        MaxMetadataNodes = maxMetadataNodes;
    }

    /// <summary>Gets the UTF-8 source byte limit, applied before normalization or percent decoding.</summary>
    public int MaxSourceUtf8Bytes { get; }

    /// <summary>Gets the cumulative UTF-8 response byte limit across all metadata probes.</summary>
    public int MaxMetadataBytes { get; }

    /// <summary>Gets the maximum callback invocations per identifier, from zero through two.
    /// A member lookup after confirmed package absence has its own two-candidate bound.</summary>
    public int MaxProbes { get; }

    /// <summary>Gets the cumulative number of JSON values allowed across all metadata probes.</summary>
    public int MaxMetadataNodes { get; }

    internal static RegistryJson ParseMetadata(ReadOnlySpan<byte> bytes, ref int remainingNodes)
    {
        var defaults = new RegistryJsonLimits();
        var metadata = RegistryJson.Parse(bytes, defaults with
        {
            MaxBytes = Math.Max(1, bytes.Length),
            MaxNodes = Math.Min(defaults.MaxNodes, remainingNodes)
        }, out var nodes);
        remainingNodes -= nodes;
        return metadata;
    }
}
