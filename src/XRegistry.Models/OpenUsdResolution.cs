// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Models;

/// <summary>An authoritative forward match with independently owned Resource metadata, not acquired artifact bytes.</summary>
public sealed class OpenUsdResolution
{
    private OpenUsdResolution(string requestedIdentifier, string assetIdentifier, string resourceId, RegistryJson metadata)
    {
        RequestedIdentifier = requestedIdentifier;
        AssetIdentifier = assetIdentifier;
        ResourceId = resourceId;
        Metadata = metadata;
    }

    /// <summary>Gets the normalized reference, retaining any member selector for extraction from the selected package.</summary>
    public string RequestedIdentifier { get; }

    /// <summary>Gets the normalized authored identifier matched exactly against the returned metadata.</summary>
    public string AssetIdentifier { get; }

    /// <summary>Gets the exact assigned Resource ID within the caller's selected Group and Registry context.</summary>
    public string ResourceId { get; }

    /// <summary>Gets the independently owned, bounded metadata used to establish the match.</summary>
    public RegistryJson Metadata { get; }

    /// <summary>Resolves through an explicitly authorized metadata callback without acquiring artifact bytes.</summary>
    /// <remarks>
    /// The callback receives only a candidate ID, the remaining metadata byte allowance, and cancellation.
    /// It must use one authorized Group and consistent Registry context, return null only for an established
    /// absence, and propagate authorization, transport and incomplete-read failures. Returned UTF-8 memory
    /// must remain unchanged until this operation completes; it is validated and cloned, never retained.
    /// At most two probes per identifier are made, in candidate/fallback order. The outermost package,
    /// when addressed, takes precedence over a separately published member. Invalid metadata and exhausted quotas fail
    /// explicitly; no match throws KeyNotFoundException. No URL, alias, Document or inverse mapping is followed.
    /// </remarks>
    public static async ValueTask<OpenUsdResolution> ResolveAsync(string authoredIdentifier,
        Func<string, int, CancellationToken, ValueTask<ReadOnlyMemory<byte>?>> readAuthorizedMetadata,
        OpenUsdResolutionLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readAuthorizedMetadata);
        ArgumentNullException.ThrowIfNull(limits);
        var identifier = OpenUsdIdentifiers.NormalizeAssetIdentifier(authoredIdentifier, limits.MaxSourceUtf8Bytes, cancellationToken);
        var remaining = limits.MaxMetadataBytes;
        var remainingNodes = limits.MaxMetadataNodes;
        var bracket = identifier.IndexOf('[', StringComparison.Ordinal);
        if (bracket > 0 && identifier.EndsWith(']'))
        {
            if (OpenUsdIdentifiers.ParsePackageMemberSelector(identifier.AsSpan(bracket + 1),
                static _ => { }, null, cancellationToken) is { } error)
            {
                throw new InvalidDataException(error);
            }
            if (await ProbeAsync(identifier[..bracket]).ConfigureAwait(false) is { } package) { return package; }
        }
        return await ProbeAsync(identifier).ConfigureAwait(false) ??
            throw new KeyNotFoundException("No Resource at the permitted OpenUSD IDs matches the authoritative assetidentifier.");

        async ValueTask<OpenUsdResolution?> ProbeAsync(string source)
        {
            var candidate = OpenUsdIdentifiers.CreateSymbolicIdCandidate(source, limits.MaxSourceUtf8Bytes, cancellationToken);
            var id = candidate;
            for (var probe = 0; probe < 2; probe++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (probe >= limits.MaxProbes)
                {
                    throw new InvalidDataException("The OpenUSD resolution exceeds its metadata probe limit.");
                }
                if (remaining == 0 || remainingNodes == 0)
                {
                    throw new InvalidDataException("The OpenUSD resolution has exhausted its metadata byte or node limit.");
                }
                var bytes = await readAuthorizedMetadata(id, remaining, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (bytes is not null)
                {
                    if (bytes.Value.Length > remaining)
                    {
                        throw new InvalidDataException("The OpenUSD resolution exceeds its cumulative metadata byte limit.");
                    }
                    remaining -= bytes.Value.Length;
                    var metadata = OpenUsdResolutionLimits.ParseMetadata(bytes.Value.Span, ref remainingNodes);
                    var root = metadata.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("usdassetid", out var returnedId) || returnedId.ValueKind != JsonValueKind.String ||
                        returnedId.GetString() != id ||
                        !DefaultVersion(root).TryGetProperty("assetidentifier", out var value) || value.ValueKind != JsonValueKind.String ||
                        value.GetString() is not string actual || actual.Length == 0 || actual.StartsWith("./", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException("OpenUSD resolution requires correctly addressed Resource metadata with a normalized assetidentifier.");
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    if (actual == source) { return new(identifier, source, id, metadata); }
                }
                if (probe == 0)
                {
                    id = OpenUsdIdentifiers.CreateSymbolicIdCollisionCandidate(source, limits.MaxSourceUtf8Bytes, cancellationToken);
                    if (id == candidate) { break; }
                }
            }
            return null;
        }
    }

    private static JsonElement DefaultVersion(JsonElement resource)
    {
        if (resource.TryGetProperty("assetidentifier", out _)) { return resource; }
        if (resource.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            !meta.TryGetProperty("xref", out _) &&
            meta.TryGetProperty("defaultversionid", out var id) && id.ValueKind == JsonValueKind.String &&
            RegistryId.IsValid(id.GetString()) &&
            resource.TryGetProperty("versions", out var versions) && versions.ValueKind == JsonValueKind.Object &&
            versions.TryGetProperty(id.GetString()!, out var version) && version.ValueKind == JsonValueKind.Object &&
            (!version.TryGetProperty("versionid", out var actual) ||
                actual.ValueKind == JsonValueKind.String && actual.GetString() == id.GetString()))
        {
            return version;
        }
        throw new InvalidDataException("OpenUSD resolution requires the selected default Version's identity.");
    }
}
