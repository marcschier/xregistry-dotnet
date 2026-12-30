// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Federation;

namespace XRegistry.Bindings.Git;

internal static class GitBindingErrors
{
    internal static FederationException Convert(GitDataException exception, string message)
    {
        var code = exception.Failure switch
        {
            GitFailure.PathNotFound => FederationErrorCode.NotFound,
            GitFailure.MissingObject or GitFailure.UnresolvedDeltaBase => FederationErrorCode.InconsistentSnapshot,
            GitFailure.PolicyDenied => FederationErrorCode.PolicyDenied,
            GitFailure.UnsupportedIndirection or GitFailure.UnsupportedFormat => FederationErrorCode.UnsupportedOperation,
            GitFailure.LimitExceeded => FederationErrorCode.LimitExceeded,
            GitFailure.IntegrityMismatch => FederationErrorCode.IntegrityError,
            GitFailure.RemoteFatal or GitFailure.SelectionUnavailable => FederationErrorCode.Unavailable,
            _ => FederationErrorCode.InvalidPackage
        };
        return new FederationException(code, message, innerException: exception);
    }
}
