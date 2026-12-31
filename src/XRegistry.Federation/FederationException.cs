// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Transport-independent read-only federation outcomes.</summary>
public enum FederationErrorCode
{
    /// <summary>No selected supported access method.</summary>
    UnsupportedBinding,
    /// <summary>An unsupported Core, binding, or package version.</summary>
    UnsupportedVersion,
    /// <summary>An unsupported operation, representation, or parameter.</summary>
    UnsupportedOperation,
    /// <summary>The requested entity, Version, root, or match is absent.</summary>
    NotFound,
    /// <summary>Competing results require explicit disambiguation.</summary>
    Ambiguous,
    /// <summary>Access, authentication, trust, or traversal was denied.</summary>
    PolicyDenied,
    /// <summary>Exact size, digest, or authenticated identity verification failed.</summary>
    IntegrityError,
    /// <summary>Malformed or contradictory catalog, metadata, or containment data.</summary>
    InvalidPackage,
    /// <summary>The data cannot be read as the selected state.</summary>
    InconsistentSnapshot,
    /// <summary>A finite read or traversal budget was exhausted.</summary>
    LimitExceeded,
    /// <summary>The selected source or information needed from it is unavailable.</summary>
    Unavailable,
}

/// <summary>A failed federation operation, optionally retaining a safe Core diagnostic.</summary>
public sealed class FederationException : Exception
{
    internal static FederationException FromPublication(PublicationException exception)
    {
        var code = exception.Code switch
        {
            "unsupported_binding" => FederationErrorCode.UnsupportedBinding,
            "unsupported_version" => FederationErrorCode.UnsupportedVersion,
            "unsupported_operation" or "unsupported_required_extension" or "atomic_capture_provenance_unsupported" or
                "atomic_capture_unavailable" or "missing_profile_extension" => FederationErrorCode.UnsupportedOperation,
            "binding_mismatch" or "inconsistent_snapshot" or "snapshot_identity_mismatch" or
                "registry_mapping_mismatch" => FederationErrorCode.InconsistentSnapshot,
            "size_mismatch" or "digest_mismatch" => FederationErrorCode.IntegrityError,
            "policy_denied" => FederationErrorCode.PolicyDenied,
            "unavailable" or "object_not_found" or "bundle_object_missing" => FederationErrorCode.Unavailable,
            "object_limit" or "byte_limit" or "node_limit" or "depth_limit" => FederationErrorCode.LimitExceeded,
            _ => FederationErrorCode.InvalidPackage
        };
        return new FederationException(code, "The selected Publication could not be verified.", innerException: exception);
    }

    /// <summary>Creates a failure. Messages and diagnostics must not contain credentials.</summary>
    public FederationException(FederationErrorCode code, string message, string? diagnostic = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Diagnostic = diagnostic;
    }

    /// <summary>The abstract federation outcome.</summary>
    public FederationErrorCode Code { get; }

    /// <summary>True when the selected Registry or access context could not be established,
    /// rather than the requested member being absent from an established source.</summary>
    public bool IsSourceLookupFailure { get; init; }

    internal bool IsTargetMiss => Code == FederationErrorCode.NotFound && !IsSourceLookupFailure;

    /// <summary>An optional underlying Core or transport diagnostic, without credentials.</summary>
    public string? Diagnostic { get; }

    /// <summary>The original HTTP status when the failure came from an HTTP source.</summary>
    public int? HttpStatusCode { get; init; }

    /// <summary>The opaque HTTP response transaction ID, if available and consistent with any problem body.
    /// Treat this value as untrusted response data.</summary>
    public string? HttpTransactionId { get; init; }

    /// <summary>Whether the HTTP response supplied malformed or conflicting transaction IDs.</summary>
    public bool HasInvalidHttpTransactionId { get; init; }

    /// <summary>Owned underlying Core problem details when supplied by an HTTP source; not safe for public logging.</summary>
    public JsonElement HttpProblemDetails { get; init; }
}
