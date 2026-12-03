// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using XRegistry.Federation;

namespace XRegistry.AspNetCore;

/// <summary>Maps the opt-in native HTTPS deployment profile independently of Core CRUD.</summary>
public static class HttpsDeploymentEndpointRouteBuilderExtensions
{
    /// <summary>Maps a receiver at a dedicated literal base path.</summary>
    /// <param name="endpoints">The application's endpoint route builder.</param>
    /// <param name="basePath">The complete deployment path under the application's PathBase, without a trailing slash.</param>
    /// <param name="receiver">The application-owned receiver. Keep it alive while the endpoint serves requests.</param>
    /// <param name="authenticationScheme">An explicit machine authentication scheme, such as bearer tokens or mutual TLS.</param>
    /// <param name="resolvePrincipal">Maps the scheme's authenticated principal to the stable grant identity.</param>
    /// <remarks>Use no ambient browser cookies for this scheme. Deploy only on TLS or behind a trusted TLS terminator;
    /// the latter must set Request.IsHttps through the application's trusted forwarding configuration.</remarks>
    public static IEndpointConventionBuilder MapHttpsDeployment(this IEndpointRouteBuilder endpoints, string basePath,
        HttpsDeploymentReceiver receiver, string authenticationScheme, Func<ClaimsPrincipal, string?> resolvePrincipal)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(resolvePrincipal);
        ArgumentException.ThrowIfNullOrWhiteSpace(authenticationScheme);
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        if (basePath[0] != '/' || basePath[1..].Split('/').Any(static segment =>
            segment.Length == 0 || segment is "." or ".." ||
            segment.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.' or '~'))))
        {
            throw new ArgumentException("Expected a non-root literal deployment path without a trailing slash.", nameof(basePath));
        }

        // Use the explicitly selected scheme in the handler so authentication failures keep the deployment wire shape.
        var endpoint = endpoints.Map(basePath + "/{**deploymentPath}", (RequestDelegate)HandleAsync).AllowAnonymous();
        receiver.MarkEndpointMapped();
        return endpoint;

        async Task HandleAsync(HttpContext http)
        {
            http.Response.Headers.CacheControl = HttpsDeploymentResponse.CacheControl;
            if (!http.Request.IsHttps)
            {
                await WriteAsync(http, Error("policy_denied")).ConfigureAwait(false);
                return;
            }
            var authentication = await http.AuthenticateAsync(authenticationScheme).ConfigureAwait(false);
            if (!authentication.Succeeded || authentication.Principal is not { } caller ||
                !caller.Identities.Any(static identity => identity.IsAuthenticated))
            {
                await WriteAsync(http, Error("policy_denied", authenticationMissing: true)).ConfigureAwait(false);
                return;
            }
            var principal = resolvePrincipal(caller);
            if (string.IsNullOrWhiteSpace(principal))
            {
                await WriteAsync(http, Error("policy_denied")).ConfigureAwait(false);
                return;
            }

            var prefix = http.Request.PathBase.ToUriComponent() + basePath;
            var rawTarget = http.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (rawTarget is null || !rawTarget.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                await WriteAsync(http, Error("not_found")).ConfigureAwait(false);
                return;
            }
            var suffix = rawTarget[prefix.Length..];
            var queryAt = suffix.IndexOf('?');
            var path = queryAt < 0 ? suffix : suffix[..queryAt];
            var query = queryAt < 0 ? "" : suffix[queryAt..];
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
            {
                long limit = path.EndsWith("/chunks", StringComparison.Ordinal) ? receiver.MaxChunkBytes : receiver.ControlLimits.MaxBytes;
                var transportLimit = Math.Min(size.MaxRequestBodySize ?? limit, limit);
                if (http.Request.ContentLength > transportLimit)
                {
                    await WriteAsync(http, Error("limit_exceeded")).ConfigureAwait(false);
                    return;
                }
                size.MaxRequestBodySize = transportLimit;
            }
            DeploymentRequest request;
            try
            {
                request = await HttpsDeploymentRequestReader.ReadAsync(http.Request.Method, path, query, http.Request.ContentType,
                    http.Request.Headers.TryGetValue("Content-Encoding", out var encoding) ? encoding.ToString() : null,
                    http.Request.ContentLength, http.Request.Body, receiver.ControlLimits, receiver.MaxChunkBytes,
                    http.RequestAborted).ConfigureAwait(false);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code is "invalid_request" or "not_found" or
                "unsupported_operation" or "limit_exceeded")
            {
                await WriteAsync(http, Error(exception.Diagnostic.Code)).ConfigureAwait(false);
                return;
            }
            catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                await WriteAsync(http, Error("limit_exceeded")).ConfigureAwait(false);
                return;
            }

            var reply = await receiver.ExecuteAsync(request, caller, principal, http.RequestAborted).ConfigureAwait(false);
            await WriteAsync(http, reply).ConfigureAwait(false);
        }

        HttpsDeploymentResponse Error(string code, bool authenticationMissing = false) =>
            HttpsDeploymentResponse.Encode(new HttpsDeploymentReply.Error(code, null, null, null),
                receiver.ControlLimits, authenticationMissing);
    }

    private static async Task WriteAsync(HttpContext http, HttpsDeploymentResponse reply)
    {
        http.Response.StatusCode = reply.Status;
        http.Response.ContentType = HttpsDeploymentResponse.ContentType;
        http.Response.ContentLength = reply.Body.Length;
        await http.Response.Body.WriteAsync(reply.Body, http.RequestAborted).ConfigureAwait(false);
    }
}
