// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;

namespace XRegistry.Client;

public sealed partial class XRegistryHttpClient
{
    /// <summary>Performs one GET of an opaque response link after applying the same Registry-root and origin checks as paging.</summary>
    /// <returns>The exact resolved request URI and an owned response. Dispose the response after consumption.</returns>
    /// <remarks>No initial query is copied, no redirects are followed, and no credential is requested for rejected links.</remarks>
    public ValueTask<(Uri RequestUri, XRegistryHttpResponse Response)> GetLinkAsync(
        Uri responseRequestUri, string reference, CancellationToken cancellationToken = default) =>
        GetLinkCoreAsync(responseRequestUri, reference, null, null, cancellationToken);

    internal ValueTask<(Uri RequestUri, XRegistryHttpResponse Response)> GetLinkAsync(
        Uri responseRequestUri, string reference, Action<Uri> validateTarget, CancellationToken cancellationToken) =>
        GetLinkCoreAsync(responseRequestUri, reference, null, validateTarget, cancellationToken);

    /// <summary>Performs one GET of an opaque same-Registry link with an explicit Accept header.</summary>
    /// <returns>The exact resolved request URI and an owned response. Dispose the response after consumption.</returns>
    public ValueTask<(Uri RequestUri, XRegistryHttpResponse Response)> GetLinkWithAcceptAsync(
        Uri responseRequestUri, string reference, string accept, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accept);
        return GetLinkCoreAsync(responseRequestUri, reference, accept, null, cancellationToken);
    }

    internal ValueTask<(Uri RequestUri, XRegistryHttpResponse Response)> GetLinkIfMatchAsync(
        Uri responseRequestUri, string reference, string? accept, EntityTagHeaderValue ifMatch,
        CancellationToken cancellationToken) =>
        GetLinkCoreAsync(responseRequestUri, reference, accept, null, cancellationToken, ifMatch);

    private async ValueTask<(Uri RequestUri, XRegistryHttpResponse Response)> GetLinkCoreAsync(
        Uri responseRequestUri, string reference, string? accept, Action<Uri>? validateTarget,
        CancellationToken cancellationToken, EntityTagHeaderValue? ifMatch = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(responseRequestUri);
        ArgumentNullException.ThrowIfNull(reference);
        if (!_policy.IsOriginAllowed(responseRequestUri) ||
            !responseRequestUri.AbsolutePath.StartsWith(_root.AbsolutePath, StringComparison.Ordinal))
        {
            throw new ArgumentException("The link context is outside the configured Registry.", nameof(responseRequestUri));
        }
        var uri = ResolveContinuation(responseRequestUri, reference);
        validateTarget?.Invoke(uri);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (accept is not null) { request.Headers.Accept.ParseAdd(accept); }
        if (ifMatch is not null) { request.Headers.IfMatch.Add(ifMatch); }
        return (uri, await SendRequestAsync(request, cancellationToken).ConfigureAwait(false));
    }
}
