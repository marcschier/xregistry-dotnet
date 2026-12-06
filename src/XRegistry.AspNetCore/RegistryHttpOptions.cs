// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.AspNetCore;

/// <summary>Explicit mount and trusted caller mapping for the bounded Minimal API adapter.</summary>
public sealed record RegistryHttpOptions
{
    /// <summary>Gets the local path prefix. Empty mounts at the application root; this never changes PublicRoot.</summary>
    public string MountPath { get; init; } = "";
    /// <summary>Gets an optional trusted mapper. By default HttpContext.User is used; no identity headers are recognized.</summary>
    public Func<HttpContext, ClaimsPrincipal>? CallerMapper { get; init; }
    /// <summary>
    /// Gets an optional asynchronous request-scope factory. The returned scope is shared across route resolution,
    /// description, execution and response preflight, then disposed after the operation stops using it.
    /// </summary>
    public Func<HttpContext, CancellationToken, ValueTask<IRegistryRequestScope>>? RequestScopeFactory { get; init; }
    /// <summary>Gets the optional challenge field for 401 responses; configure it to match the host authentication middleware.</summary>
    public string? AuthenticationChallenge { get; init; }
    /// <summary>Gets the separate bounded problem-details response budget, at least 1024 bytes.</summary>
    public int MaxErrorBytes { get; init; } = 32 * 1024;
    /// <summary>Gets the complete request/body/response lifetime budget, independent of client disconnect cancellation.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Gets the time provider used for HTTP request deadlines.</summary>
    public TimeProvider RequestTimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Gets whether responses without a committed mutation ID reserve an ID in writable RegistryEngine persistence.</summary>
    public bool ReserveResponseTransactionIds { get; init; }

    /// <summary>Emits strong ETags and evaluates If-Match on authorized raw Document GET and HEAD responses.</summary>
    /// <remarks>Enable only when the host serves these response bytes unchanged.</remarks>
    public bool EnableDocumentIfMatch { get; init; }

    /// <summary>Enables negotiated Descriptor bundles using a host-authorized reader. Null leaves ordinary metadata serving unchanged.</summary>
    /// <remarks>The reader must authorize the caller for each requested URL and redirect before retrieval,
    /// honor the byte limit, and return complete bytes after decoding any transport content codings.
    /// Do not follow links found inside retrieved documents. The host stops waiting when the request is
    /// canceled, but the reader remains responsible for canceling its retrieval.</remarks>
    public Func<DescriptorBundleRequest, CancellationToken, ValueTask<DescriptorBundleDocument>>? DescriptorBundleReader { get; init; }

    /// <summary>Checks disclosure of completed Descriptor metadata and inline entries.</summary>
    /// <remarks>The policy runs before linked retrieval and again after bundle
    /// assembly, before conditional response processing. Returning false denies the entire response.
    /// The Core engine also checks each Descriptor in a collection, inline expansion, or cursor page
    /// before returning that response. This does not replace Core access rules or authorization for linked content.</remarks>
    public Func<DescriptorResponseAuthorization, CancellationToken, ValueTask<bool>>? AuthorizeDescriptorResponse { get; init; }

    /// <summary>Advertises direct bundle URLs pinned to the selected Descriptor Version. Requires a bundle reader.</summary>
    public bool AdvertiseDescriptorBundleUrls { get; init; }

    /// <summary>Opts into discovery of a separately mapped HTTPS deployment receiver on this same Registry engine.</summary>
    public HttpsDeploymentReceiver? DeploymentReceiver { get; init; }
    /// <summary>Maps the trusted Core caller to the same stable identity used by the deployment endpoint.</summary>
    public Func<ClaimsPrincipal, string?>? DeploymentPrincipalMapper { get; init; }

    internal Uri? PublicationContextUri { get; init; }
    internal byte[]? PublicationContextBytes { get; init; }
    internal Func<RegistryResult?, PreparedResponse?, bool, CancellationToken, bool>? CheckPublicationRead { get; init; }
}
