// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

/// <summary>Outcome of one admitted read. The observation range excludes session bootstrap.
/// A requested Publication digest is verified only when the read completes successfully.</summary>
public sealed record HttpFederationCapture(
    string RegistryRoot, string SpecVersion, FederationReadRequest Request, bool IsExport,
    string? RequestedSnapshotDigest, int ObservationStart, int ObservationCount,
    string? SelectedXid, FederationErrorCode? Failure)
{
    /// <summary>True only after the complete result has passed validation, not merely after a successful HTTP status.</summary>
    public bool IsComplete => SelectedXid is not null;

    /// <summary>Version XIDs represented in the completed result, not inferred from navigation links or domain data.</summary>
    public IReadOnlyList<string> VersionXids { get; internal init; } = [];
}

/// <summary>Representation-scoped HTTP evidence, never a Registry-wide revision or credential.</summary>
public sealed record HttpFederationObservation
{
    /// <summary>Gets the exact request URI, including view/query selection.</summary>
    public required Uri RequestUri { get; init; }
    /// <summary>Gets the original HTTP status.</summary>
    public required int StatusCode { get; init; }
    /// <summary>Gets the opaque transaction ID from the response header, if valid. This is untrusted response data.</summary>
    public string? TransactionId { get; init; }
    /// <summary>Gets whether the response supplied a malformed or repeated transaction ID header.</summary>
    public bool HasInvalidTransactionId { get; init; }
    /// <summary>Gets the observation time, not an entity timestamp.</summary>
    public required DateTimeOffset RetrievedAt { get; init; }
    /// <summary>Gets the unchanged opaque ETag, including its weak marker if present.</summary>
    public string? ETag { get; init; }
    /// <summary>Gets the HTTP last-modification date when present.</summary>
    public DateTimeOffset? LastModified { get; init; }
    /// <summary>Gets the response's HTTP expiry, if supplied. An invalid date is treated as already expired.
    /// This does not establish a capture lifetime or immutable Registry revision.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
    /// <summary>Gets the cache policy; this reader does not enable shared caching.</summary>
    public string? CacheControl { get; init; }
    /// <summary>Gets fields that distinguish cached representations.</summary>
    public string? Vary { get; init; }
    /// <summary>Gets the original ordered content-coding list.</summary>
    public string? ContentEncoding { get; init; }
    /// <summary>Gets the selected XID for this representation when applicable.</summary>
    public string? SelectedXid { get; init; }
}
