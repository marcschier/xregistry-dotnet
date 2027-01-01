// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using XRegistry.Http;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.AspNetCore;

/// <summary>Maps a registry using an explicit RequestDelegate, without reflection-based endpoint binding or JSON.</summary>
public static class RegistryEndpointRouteBuilderExtensions
{
    /// <summary>Maps the opt-in host-level xRegistry discovery endpoint with a fixed list of public Registry URLs.</summary>
    /// <remarks>Preserves the authored spelling of up to 1024 absolute URLs without user information.</remarks>
    public static IEndpointConventionBuilder MapXRegistryHostDiscovery(this IEndpointRouteBuilder endpoints,
        IReadOnlyList<Uri> registries)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var snapshot = RegistryEngine.SnapshotDiscoveryRegistries(registries, nameof(registries));
        var metadata = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("registries");
            foreach (var registry in snapshot)
            {
                writer.WriteStringValue(registry.OriginalString);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
        var bytes = Encoding.UTF8.GetBytes(metadata.RootElement.GetRawText());
        return endpoints.MapGet("/.well-known/xregistry", (RequestDelegate)(context =>
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            context.Response.ContentLength = bytes.Length;
            return context.Response.Body.WriteAsync(bytes.AsMemory(), context.RequestAborted).AsTask();
        }));
    }

    /// <summary>Maps every model-defined route below the explicit local mount. The caller owns the engine and host lifetime.</summary>
    public static IEndpointConventionBuilder MapXRegistry(this IEndpointRouteBuilder endpoints, RegistryEngine engine,
        RegistryHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(engine);
        return MapXRegistry(endpoints, (IRegistryHostBackend)engine, options);
    }

    /// <summary>Maps every model-defined route below the explicit local mount using an application-owned backend.</summary>
    /// <remarks>
    /// The backend is responsible for trusted caller authorization, model-aware route description, operation semantics,
    /// atomic mutation publication and response preparation. The host owns HTTP parsing, bounded transport handling
    /// and response encoding.
    /// </remarks>
    public static IEndpointConventionBuilder MapXRegistry(this IEndpointRouteBuilder endpoints, IRegistryHostBackend backend,
        RegistryHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(backend);
        options ??= new();
        if (options.ReserveResponseTransactionIds && backend is not RegistryEngine { IsReadOnly: false })
        {
            throw new ArgumentException("Durable response transaction IDs require a writable RegistryEngine backend.", nameof(options));
        }
        if (options.DeploymentReceiver is { } deployment
            ? options.DeploymentPrincipalMapper is null || backend is not RegistryEngine deploymentEngine || !deployment.UsesEngine(deploymentEngine)
            : options.DeploymentPrincipalMapper is not null)
        {
            throw new ArgumentException("Deployment capability discovery requires a receiver on the same engine and a principal mapper.", nameof(options));
        }
        if (options.AdvertiseDescriptorBundleUrls && options.DescriptorBundleReader is null)
        {
            throw new ArgumentException("Direct Descriptor bundle URLs require a DescriptorBundleReader.", nameof(options));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxErrorBytes, 1024);
        ArgumentNullException.ThrowIfNull(options.RequestTimeProvider);
        if (options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The request timeout must be finite and at most ten minutes.");
        }

        if (options.AuthenticationChallenge?.Any(static character => character is < ' ' or > '~') == true)
        {
            throw new ArgumentException("AuthenticationChallenge must be a printable ASCII HTTP field value.", nameof(options));
        }

        if (options.RequestScopeFactory is not null && options.CallerMapper is not null)
        {
            throw new ArgumentException("Configure either a request-scope factory or a CallerMapper, not both.",
                nameof(options));
        }

        var mount = options.MountPath;
        if (!IsLiteralMountPath(mount))
        {
            throw new ArgumentException("MountPath must be an unescaped absolute path prefix without a trailing slash or route parameters.", nameof(options));
        }

        var publicRoot = backend.PublicRoot;
        RegistryEngine.ValidatePublicRoot(publicRoot, nameof(backend));
        if (options.PublicationContextBytes is not null)
        {
            options = options with
            {
                PublicationContextUri = new Uri(publicRoot.AbsoluteUri.TrimEnd('/') +
                    PublicationEndpointRouteBuilderExtensions.ContextPath)
            };
        }
        return endpoints.Map(mount + "/{**xregistryPath}", new Handler(backend, options, publicRoot).InvokeAsync);
    }

    internal static bool IsLiteralMountPath(string mount) => mount.Length == 0 ||
        (mount.StartsWith('/') && !mount.EndsWith('/') &&
         !mount.Contains('{', StringComparison.Ordinal) && !mount.Contains('}', StringComparison.Ordinal) &&
         !mount.Contains('?', StringComparison.Ordinal) && !mount.Contains('#', StringComparison.Ordinal) &&
         !mount.Contains('%', StringComparison.Ordinal) && !mount.Contains('\\', StringComparison.Ordinal) &&
         !mount.Split('/').Skip(1).Any(static segment => segment.Length == 0 || segment is "." or ".."));

    private sealed class Handler(IRegistryHostBackend backend, RegistryHttpOptions options, Uri publicRoot)
    {
        private static readonly Action<ILogger, Exception?> s_infrastructureFailure = LoggerMessage.Define(
            LogLevel.Error, new EventId(1, "RegistryInfrastructureFailure"), "The registry request failed at an infrastructure boundary.");
        private static readonly Action<ILogger, string, string, string, Exception?> s_operationNotice = LoggerMessage.Define<string, string, string>(
            LogLevel.Warning, new EventId(2, "RegistryOperationNotice"),
            "Registry operation advisory {Code} at {RegistryPath}: {Message}");
        private static readonly Action<ILogger, string, Exception?> s_cleanupFailure = LoggerMessage.Define<string>(
            LogLevel.Error, new EventId(3, "RegistryCleanupFailure"),
            "Registry request cleanup failed at {CleanupKey}.");
        private static readonly Action<ILogger, Exception?> s_cleanupLogLimit = LoggerMessage.Define(
            LogLevel.Error, new EventId(4, "RegistryCleanupLogLimit"),
            "Further registry cleanup failures were omitted from the log.");
        private static readonly Action<ILogger, Exception?> s_failureWithCleanup = LoggerMessage.Define(
            LogLevel.Error, new EventId(5, "RegistryFailureWithCleanup"),
            "The registry request failed and cleanup also failed.");

        internal async Task InvokeAsync(HttpContext http)
        {
            using var timeout = new CancellationTokenSource(options.RequestTimeout, options.RequestTimeProvider);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, timeout.Token);
            var cancellationToken = lifetime.Token;
            string? interactionId = null;
            var reservationAttempted = false;
            RegistryRouteDescription? route = null;
            RegistryPath? path = null;
            PreparedResponse? prepared = null;
            var executed = false;
            var documentView = false;
            var restrictDocumentWrites = false;
            var requestPath = "/";
            IRegistryRequestScope? requestScope = null;
            string? extensionAllow = null;
            async Task WriteProblemAsync(HttpContext context, RegistryDiagnostic diagnostic, RegistryRouteDescription? description,
                IReadOnlyDictionary<string, string>? arguments = null, string? transactionId = null)
            {
                var responseId = transactionId is null ? await GetResponseIdAsync().ConfigureAwait(false) : null;
                await WriteInteractionProblemAsync(context, diagnostic, description, arguments, transactionId, responseId,
                    extensionAllow).ConfigureAwait(false);
            }

            async ValueTask<string?> GetResponseIdAsync()
            {
                if (!options.ReserveResponseTransactionIds || reservationAttempted || http.Response.HasStarted ||
                    cancellationToken.IsCancellationRequested)
                {
                    return interactionId;
                }
                reservationAttempted = true;
                try
                {
                    interactionId = await ((RegistryEngine)backend).ReserveResponseInteractionIdAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // This optional header is omitted. The original response path still controls cancellation.
                }
                catch (Exception exception) when (exception is RegistryException or InvalidOperationException or IOException or InvalidDataException)
                {
                    LogFailure(http, exception);
                }
                return interactionId;
            }

            try
            {
                EnsurePublicRoot();
                var raw = http.Features.Get<IHttpRequestFeature>()?.RawTarget ?? http.Request.Path.Value ?? "/";
                var queryAt = raw.IndexOf('?');
                var rawPath = queryAt < 0 ? raw : raw[..queryAt];
                var pathBase = http.Request.PathBase.Value ?? "";
                var prefix = pathBase + options.MountPath;
                if (!rawPath.StartsWith(prefix, StringComparison.Ordinal) ||
                    rawPath.Length > prefix.Length && rawPath[prefix.Length] != '/')
                {
                    throw Error("api_not_found", rawPath, "The path is outside the configured Registry mount.");
                }

                var relative = rawPath[prefix.Length..];
                if (relative.Length > 1 && relative.EndsWith('/'))
                {
                    relative = relative[..^1];
                }
                requestPath = relative.Length == 0 ? "/" : relative;

                var knownAction = TryAction(http.Request.Method, out var action);
                if (options.RequestScopeFactory is { } scopeFactory)
                {
                    try
                    {
                        requestScope = await scopeFactory(http, cancellationToken).ConfigureAwait(false);
                    }
                    catch (UnauthorizedAccessException exception)
                    {
                        LogHandledCleanupFailures(http, exception);
                        await WriteProblemAsync(http, new("unauthorized", requestPath,
                            "The caller is not authorized to acquire this Registry request scope."), route)
                            .ConfigureAwait(false);
                        return;
                    }
                }
                if (options.RequestScopeFactory is not null && requestScope is null)
                {
                    throw new InvalidOperationException("The request-scope factory returned no scope.");
                }
                var caller = requestScope?.Caller ?? (options.CallerMapper is { } mapper
                    ? mapper(http) ?? throw new InvalidOperationException("The trusted caller mapper returned no principal.")
                    : http.User);
                var deploymentRead = options.DeploymentReceiver is not null && knownAction &&
                    action is (RegistryAction.Read or RegistryAction.Head) && http.Request.IsHttps;
                var deploymentPrincipal = deploymentRead && caller.Identities.Any(static identity => identity.IsAuthenticated)
                    ? options.DeploymentPrincipalMapper!(caller) : null;
                if (deploymentRead) { http.Response.Headers.CacheControl = "private, no-store"; }
                string? descriptorBundlePin = null;
                RegistryResult? preparedMutation = null;
                var context = new RegistryOperationContext(caller)
                {
                    RequestScope = requestScope,
                    RequireAbsoluteDocumentRedirect = true,
                    Base64InlineNullBytes = true,
                    CaptureInlineDocumentDigests = options.CheckPublicationRead is not null &&
                        action is (RegistryAction.Read or RegistryAction.Head),
                    CaptureNestedDescriptorMetadata = options.AuthorizeDescriptorResponse is not null &&
                        action is (RegistryAction.Read or RegistryAction.Head),
                    ProjectEnabledCapabilities = string.IsNullOrWhiteSpace(deploymentPrincipal) ? null :
                        (snapshot, core) => ProjectDeploymentCapabilities(snapshot, core, deploymentPrincipal, cancellationToken),
                    PrepareResponseAsync = async (result, ct) =>
                    {
                        EnsurePublicRoot();
                        var descriptor = action is RegistryAction.Read or RegistryAction.Head &&
                            (options.DescriptorBundleReader is not null || options.AuthorizeDescriptorResponse is not null)
                            ? new DescriptorBundleNegotiation(http.Request, caller, options.DescriptorBundleReader,
                                options.AdvertiseDescriptorBundleUrls, descriptorBundlePin, options.AuthorizeDescriptorResponse) : null;
                        var publicationContext = requestPath == "/" && action is (RegistryAction.Read or RegistryAction.Head)
                            ? options.PublicationContextUri : null;
                        var candidate = await PreparedResponse.CreateAsync(result, backend, publicRoot, action, ct,
                            publicationContext, documentView, restrictDocumentWrites, descriptor,
                            descriptorAliasRead: action is (RegistryAction.Read or RegistryAction.Head) &&
                                result.Path.Kind == RegistryPathKind.Resource && DescriptorBundle.AppliesTo(result),
                            documentValidatorRequest: options.EnableDocumentIfMatch &&
                                action is (RegistryAction.Read or RegistryAction.Head) ? http.Request : null).ConfigureAwait(false);
                        EnsurePublicRoot();
                        prepared = candidate;
                        if (action is RegistryAction.Replace or RegistryAction.Patch or RegistryAction.Post or RegistryAction.Delete)
                        {
                            preparedMutation = result;
                        }
                    }
                };
                EnsurePublicRoot();
                if (options.PublicationContextBytes is { } openRecordBytes &&
                    requestPath == PublicationEndpointRouteBuilderExtensions.ContextPath)
                {
                    CheckHeaders(http.Request.Headers, backend.Limits.MaxHeaderBytes, requestPath);
                    EnsurePublicRoot();
                    await backend.AuthorizeRequestAsync(RegistryAction.Read, RegistryPath.Parse("/"), context,
                        cancellationToken).ConfigureAwait(false);
                    EnsurePublicRoot();
                    if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
                    {
                        extensionAllow = "GET, HEAD";
                        throw Error("action_not_supported", requestPath,
                            "The publication context endpoint supports only GET and HEAD.",
                            ("action", http.Request.Method));
                    }

                    var contextId = await GetResponseIdAsync().ConfigureAwait(false);
                    if (CheckPublicationRead(null, default, false, cancellationToken) is { } failure)
                    {
                        await WriteProblemAsync(http, failure, route).ConfigureAwait(false);
                        return;
                    }
                    http.Response.StatusCode = StatusCodes.Status200OK;
                    if (contextId is not null)
                    {
                        http.Response.Headers[PreparedResponse.TransactionHeader] = contextId;
                    }
                    http.Response.ContentType = "application/json; charset=utf-8";
                    http.Response.ContentLength = openRecordBytes.Length;
                    if (!HttpMethods.IsHead(http.Request.Method))
                    {
                        await http.Response.Body.WriteAsync(openRecordBytes, cancellationToken).ConfigureAwait(false);
                    }
                    return;
                }

                RegistryDiagnostic? CheckPublicationRead(RegistryResult? projected, PreparedResponse? response,
                    bool exportEquivalent, CancellationToken token)
                {
                    if (options.CheckPublicationRead is null) { return null; }
                    http.Response.Headers.CacheControl = "private, no-store";
                    try
                    {
                        if (projected is { IsDocument: true } && !MatchesRequestedDocument(path, projected.Path))
                        {
                            throw new PublicationException("document_version_mismatch", "",
                                "The projected Document result identifies a different route than the request.");
                        }
                        if (projected is { IsDocument: false } && response is { StatusCode: 200 } &&
                            !MatchesRequestedEntity(path, projected.Path))
                        {
                            throw new PublicationException("navigation_mismatch", "",
                                "The projected metadata result identifies a different route than the request.");
                        }
                        return options.CheckPublicationRead(projected, response, exportEquivalent, token) ? null : PublicationReadDenied();
                    }
                    catch (PublicationException exception) when (exception.Code is "object_not_found" or "size_mismatch" or
                        "digest_mismatch" or "registry_identity_mismatch" or "model_mismatch" or "membership_mismatch" or
                        "attribute_mismatch" or "navigation_mismatch" or "invalid_inline_document" or
                        "document_version_mismatch" or "document_redirect_mismatch" or "invalid_media_type" or "media_type_mismatch" or
                        "document_reference_mismatch")
                    {
                        LogFailure(http, exception);
                        return new("server_error", requestPath, "The projected response does not match the retained Publication.");
                    }
                    catch (PublicationException exception) when (exception.Code == "policy_denied")
                    {
                        return PublicationReadDenied();
                    }
                }

                RegistryDiagnostic PublicationReadDenied() =>
                    new("forbidden", requestPath, "The retained Publication read is not authorized.");

                if (requestPath.Split('/') is { Length: > 2 } segments &&
                    segments[1] is "model" or "modelsource" or "capabilities" or "capabilitiesoffered" or "export" or ".xregistry")
                {
                    await backend.AuthorizeRequestAsync(RegistryAction.Read, RegistryPath.Parse("/"), context, cancellationToken).ConfigureAwait(false);
                    EnsurePublicRoot();
                    throw Error("api_not_found", requestPath, "The administrative API path is not supported.");
                }

                try
                {
                    path = await backend.ResolvePathAsync(action, requestPath, context, cancellationToken).ConfigureAwait(false);
                }
                catch (RegistryException exception) when (exception.Diagnostic.Code is "malformed_path" or "malformed_id" or "bad_view")
                {
                    LogHandledCleanupFailures(http, exception);
                    if (exception.Diagnostic.Code == "bad_view")
                    {
                        throw Error("bad_view", requestPath, exception.Diagnostic.Message,
                            ("view", requestPath[(requestPath.LastIndexOf('$') + 1)..]));
                    }
                    if (exception.Diagnostic.Code == "malformed_id")
                    {
                        var parts = requestPath.Split('$', 2)[0].Split('/');
                        for (var index = 2; index < parts.Length; index += 2)
                        {
                            try
                            {
                                _ = RegistryId.ParseEscaped(parts[index]);
                            }
                            catch (RegistryException)
                            {
                                throw Error("malformed_id", publicRoot.AbsoluteUri.TrimEnd('/') + requestPath,
                                    "The identifier does not satisfy the Core ID grammar.", ("id", parts[index]));
                            }
                        }
                    }

                    throw Error("bad_request", requestPath, exception.Diagnostic.Message);
                }

                CheckHeaders(http.Request.Headers, backend.Limits.MaxHeaderBytes, requestPath);
                var parameters = ParseQuery(queryAt < 0 ? "" : raw[(queryAt + 1)..], backend.Limits.MaxQueryCharacters,
                    requestPath, out var filterGroups);
                if (options.AdvertiseDescriptorBundleUrls && parameters.Any(static pair => pair.Key == DescriptorBundle.DirectFlag))
                {
                    if (parameters.Count != 1 || !DescriptorBundle.IsPin(parameters[0].Value) ||
                        path.Kind != RegistryPathKind.Version || path.HasView ||
                        action is not (RegistryAction.Read or RegistryAction.Head))
                    {
                        throw Error("bad_flag", requestPath, "A direct Descriptor bundle requires one valid pin on a Version read.",
                            ("flag", DescriptorBundle.DirectFlag));
                    }
                    descriptorBundlePin = parameters[0].Value;
                    parameters.Clear();
                }
                EnsurePublicRoot();
                route = await backend.DescribeAsync(action, path, context, parameters, cancellationToken).ConfigureAwait(false);
                EnsurePublicRoot();
                documentView = route.ResourceDefinition?.HasDocument == true &&
                    path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version && !path.HasView;
                restrictDocumentWrites = documentView && backend is not IDocumentMetadataRegistryHostBackend;
                if (documentView)
                {
                    route = route with
                    {
                        AllowedActions = route.AllowedActions.Where(candidate =>
                            SupportsDocumentAction(candidate, restrictDocumentWrites)).ToArray()
                    };
                }
                if (!knownAction || !route.AllowedActions.Contains(action))
                {
                    if (action == RegistryAction.Patch && documentView)
                    {
                        var resource = RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!);
                        throw Error("view_required", resource.ToXid(), "PATCH requires a metadata view for document-bearing entities.");
                    }
                    throw Error("action_not_supported", requestPath,
                        restrictDocumentWrites && action is (RegistryAction.Replace or RegistryAction.Post)
                            ? "The selected backend does not support Document metadata headers."
                            : "The HTTP method is not supported.",
                        ("action", http.Request.Method));
                }

                RegistryJson? metadata = null;
                IReadOnlyList<KeyValuePair<string, IReadOnlyList<string?>>>? metadataHeaders = null;
                Stream? document = null;
                var write = action is RegistryAction.Replace or RegistryAction.Patch or RegistryAction.Post;
                var documentInput = write && path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version &&
                    route.ResourceDefinition!.HasDocument && !path.HasView;
                if (documentInput)
                {
                    if (http.Request.ContentLength > backend.Limits.MaxDocumentBytes)
                    {
                        throw Error("request_too_large", requestPath, "The request Document exceeds its byte budget.");
                    }

                    if (http.Request.Headers.TryGetValue("Content-Type", out var mediaTypes) &&
                        (mediaTypes.Count != 1 || !RegistryHeaderMetadata.TryParseConcreteMediaType(mediaTypes[0], out _)))
                    {
                        const string detail = "The Document Content-Type cannot be represented as an HTTP media type";
                        throw Error("header_error", requestPath, detail, ("name", "Content-Type"), ("error_detail", detail));
                    }

                    metadataHeaders = HeaderMetadata.Fields(http.Request.Headers, route.ResourceDefinition!);
                    document = http.Request.Body;
                }
                else if (write || action == RegistryAction.Delete)
                {
                    var extra = http.Request.Headers.FirstOrDefault(static header => header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase));
                    if (extra.Key is not null)
                    {
                        throw Error("extra_xregistry_header", requestPath, "Metadata-body requests must not contain xRegistry headers.", ("name", extra.Key));
                    }

                    if (http.Request.ContentLength > backend.Limits.Json.MaxBytes)
                    {
                        throw Error("request_too_large", requestPath, "The metadata body exceeds its byte budget.");
                    }

                    byte[] bytes;
                    try
                    {
                        bytes = await ReadBodyAsync(http.Request.Body, backend.Limits.Json.MaxBytes, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (IOException exception) when (exception is not (BadHttpRequestException or
                        Microsoft.AspNetCore.Connections.ConnectionResetException))
                    {
                        LogFailure(http, exception);
                        throw Error("parsing_data", requestPath, "The metadata body could not be read.");
                    }
                    if (bytes.Length == 0)
                    {
                        if (write)
                        {
                            throw Error("missing_body", requestPath, "The request is missing metadata; use '{}'.");
                        }
                    }
                    else
                    {
                        try
                        {
                            metadata = RegistryJson.Parse(bytes, backend.Limits.Json);
                        }
                        catch (RegistryException exception)
                        {
                            throw Error(exception.Diagnostic.Code is "byte_limit" or "node_limit" or "depth_limit" or "number_limit"
                                ? "request_too_large" : "parsing_data", requestPath, exception.Diagnostic.Message);
                        }
                    }
                }

                EnsurePublicRoot();
                var operation = new RegistryOperation(action, path)
                {
                    Metadata = metadata,
                    MetadataHeaders = metadataHeaders,
                    Document = document,
                    ContentType = http.Request.ContentType,
                    Parameters = filterGroups.Count == 0 ? parameters : parameters.Where(static pair => pair.Key != "filter").ToArray(),
                    FilterGroups = filterGroups,
                    ExpectedModelRevision = route.ModelRevision
                };
                RegistryResult result;
                try
                {
                    result = await backend.ExecuteAsync(operation, context, cancellationToken).ConfigureAwait(false);
                }
                catch (RegistryCommittedCleanupException exception) when (preparedMutation is not null)
                {
                    // The persistence receipt confirms publication. Cleanup cannot invalidate the prepared response.
                    executed = true;
                    LogFailure(http, exception);
                    result = preparedMutation;
                }
                executed = true;
                if (result.Notices.Count != 0)
                {
                    var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("XRegistry.AspNetCore");
                    foreach (var notice in result.Notices)
                    {
                        s_operationNotice(logger, notice.Code, notice.Path, notice.Message, null);
                    }
                }
                if (prepared is null)
                {
                    throw new InvalidOperationException("The engine did not prepare a response.");
                }

                await DisposeRequestScopeAsync(http, requestScope).ConfigureAwait(false);
                requestScope = null;
                if (options.ReserveResponseTransactionIds && prepared.TransactionId is null &&
                    await GetResponseIdAsync().ConfigureAwait(false) is { } responseId)
                {
                    prepared.TrySetResponseTransactionId(responseId, backend.Limits.MaxHeaderBytes);
                }
                if (action is (RegistryAction.Read or RegistryAction.Head) &&
                    CheckPublicationRead(result, prepared, options.CheckPublicationRead is not null &&
                        path.Kind == RegistryPathKind.Registry && path.View == RegistryView.Document &&
                        IsExplicitExportQuery(parameters), cancellationToken)
                        is { } publicationFailure)
                {
                    await WriteProblemAsync(http, publicationFailure, route).ConfigureAwait(false);
                    return;
                }
                await prepared.WriteAsync(http, action == RegistryAction.Head, cancellationToken).ConfigureAwait(false);
            }
            catch (RegistryException exception)
            {
                if (exception.Diagnostic.Code == "data_retrieval_error" && exception.InnerException is not null)
                {
                    LogFailure(http, exception);
                }
                else
                {
                    LogHandledCleanupFailures(http, exception);
                }
                if (executed)
                {
                    http.Abort();
                    return;
                }

                var diagnostic = exception.Diagnostic;
                if (diagnostic.Code is "malformed_id" or "malformed_xid" or "malformed_xref")
                {
                    diagnostic = diagnostic with { Path = publicRoot.AbsoluteUri.TrimEnd('/') + (requestPath == "/" ? "" : requestPath) };
                }
                else if (diagnostic.Path.Length == 0)
                {
                    diagnostic = diagnostic with { Path = requestPath };
                }
                await WriteProblemAsync(http, diagnostic, route, exception.Data["xregistry.args"] as IReadOnlyDictionary<string, string>)
                    .ConfigureAwait(false);
            }
            catch (RegistryConcurrencyException exception)
            {
                if (executed || http.Response.HasStarted)
                {
                    LogFailure(http, exception);
                    http.Abort();
                    return;
                }

                if (exception.HasCleanupFailure)
                {
                    LogFailure(http, exception);
                    http.Response.Headers["xRegistry-commit-outcome"] = "not-committed";
                    await WriteProblemAsync(http, new("conflict_cleanup_failed", path?.EscapedPath ?? "/",
                        "The registry changed before publication. No changes were committed, but cleanup failed. Do not automatically retry this mutation."), route)
                        .ConfigureAwait(false);
                }
                else
                {
                    await WriteProblemAsync(http, new("server_busy", path?.EscapedPath ?? "/", "The registry changed before publication; no changes were committed."), route)
                        .ConfigureAwait(false);
                }
            }
            catch (RegistryCommitOutcomeUnknownException exception)
            {
                LogFailure(http, exception);
                if (executed || http.Response.HasStarted)
                {
                    http.Abort();
                    return;
                }

                http.Response.Headers["xRegistry-commit-outcome"] = "unknown";
                // The prepared ID may not be reserved, and a new ID could disagree with committed events.
                await WriteInteractionProblemAsync(http, new("commit_outcome_unknown", path?.EscapedPath ?? "/",
                    "The commit outcome is unknown. Do not automatically retry this mutation."), route,
                    arguments: null, transactionId: null, interactionId: null, extensionAllow).ConfigureAwait(false);
            }
            catch (RegistryCommittedCleanupException exception)
            {
                LogFailure(http, exception);
                if (executed || http.Response.HasStarted)
                {
                    http.Abort();
                    return;
                }

                http.Response.Headers["xRegistry-commit-outcome"] = "committed";
                await WriteProblemAsync(http, new("commit_cleanup_failed", path?.EscapedPath ?? "/",
                    "The mutation committed, but persistence cleanup failed. Do not automatically retry this mutation."), route,
                    transactionId: prepared?.TransactionId)
                    .ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException exception)
            {
                LogFailure(http, exception);
                if (executed || http.Response.HasStarted)
                {
                    http.Abort();
                }
                else
                {
                    await WriteProblemAsync(http, new("server_error", path?.EscapedPath ?? "/",
                        "An infrastructure contract could not be satisfied."), route).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException exception) when (http.RequestAborted.IsCancellationRequested)
            {
                LogHandledCleanupFailures(http, exception);
                http.Abort();
            }
            catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
            {
                LogHandledCleanupFailures(http, exception);
                if (executed || http.Response.HasStarted)
                {
                    http.Abort();
                }
                else
                {
                    await WriteProblemAsync(http, new("request_timeout", path?.EscapedPath ?? "/",
                        "The request lifetime budget was exhausted before publication."), route).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException exception)
            {
                LogFailure(http, exception);
                if (executed || http.Response.HasStarted)
                {
                    http.Abort();
                }
                else
                {
                    await WriteProblemAsync(http, new("server_error", path?.EscapedPath ?? "/",
                        "An infrastructure operation was canceled unexpectedly."), route).ConfigureAwait(false);
                }
            }
            catch (BadHttpRequestException exception)
            {
                if (executed || http.Response.HasStarted)
                {
                    LogFailure(http, exception);
                    http.Abort();
                    return;
                }

                LogHandledCleanupFailures(http, exception);
                await WriteProblemAsync(http, new(exception.StatusCode == StatusCodes.Status413PayloadTooLarge ? "request_too_large" : "bad_request",
                    path?.EscapedPath ?? "/", "The HTTP request body could not be read."), route).ConfigureAwait(false);
            }
            catch (Microsoft.AspNetCore.Connections.ConnectionResetException exception)
            {
                LogHandledCleanupFailures(http, exception);
                http.Abort();
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                LogFailure(http, exception);
                if (executed || http.Response.HasStarted)
                {
                    http.Abort();
                }
                else
                {
                    var code = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) ? "data_retrieval_error" : "server_error";
                    await WriteProblemAsync(http, new(code, path?.EscapedPath ?? "/", "The registry infrastructure could not complete the request."), route)
                        .ConfigureAwait(false);
                }
            }
            catch (InvalidOperationException exception)
            {
                LogFailure(http, exception);
                if (executed)
                {
                    http.Abort();
                }
                else
                {
                    await WriteProblemAsync(http, new("server_error", path?.EscapedPath ?? "/",
                        "An infrastructure contract could not be satisfied."), route).ConfigureAwait(false);
                }
            }
            finally
            {
                if (requestScope is not null)
                {
                    await DisposeRequestScopeAsync(http, requestScope).ConfigureAwait(false);
                }
            }
        }

        private RegistryJson ProjectDeploymentCapabilities(IRegistrySnapshot snapshot, RegistryJson core, string principal,
            CancellationToken cancellationToken)
        {
            if (core.RootElement.GetProperty("available").GetProperty("entities").GetProperty("mutable").ValueKind != JsonValueKind.True ||
                !options.DeploymentReceiver!.CanAdvertise(snapshot, principal, cancellationToken))
            {
                return core;
            }
            return RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in core.RootElement.EnumerateObject()) { member.WriteTo(writer); }
                writer.WriteStartObject("federationdeployment");
                writer.WriteStartArray("profiles");
                writer.WriteStringValue("https-deploy/1");
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, backend.Limits.Json);
        }

        private void EnsurePublicRoot()
        {
            var current = backend.PublicRoot;
            if (ReferenceEquals(current, publicRoot))
            {
                return;
            }
            if (current is not { IsAbsoluteUri: true } ||
                !string.Equals(current.OriginalString, publicRoot.OriginalString, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The backend's public root changed after endpoint mapping.");
            }
            // Equal authored strings can come from different URI creation options.
            try
            {
                _ = current.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException("The backend's public root changed after endpoint mapping.", exception);
            }
            if (!string.Equals(current.AbsoluteUri, publicRoot.AbsoluteUri, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The backend's public root changed after endpoint mapping.");
            }
        }

        private static async ValueTask DisposeRequestScopeAsync(
            HttpContext http, IRegistryRequestScope? requestScope)
        {
            if (requestScope is null)
            {
                return;
            }
            try
            {
                await requestScope.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogFailure(http, exception);
            }
        }

        private async Task WriteInteractionProblemAsync(HttpContext http, RegistryDiagnostic diagnostic,
            RegistryRouteDescription? route, IReadOnlyDictionary<string, string>? arguments, string? transactionId,
            string? interactionId, string? extensionAllow)
        {
            if (http.Response.HasStarted || http.RequestAborted.IsCancellationRequested)
            {
                http.Abort();
                return;
            }

            PreparedResponse response;
            try
            {
                var rawTarget = http.Features.Get<IHttpRequestFeature>()?.RawTarget ??
                    http.Request.PathBase.Add(http.Request.Path).ToUriComponent();
                var queryAt = rawTarget.IndexOf('?');
                var requestPath = queryAt < 0 ? rawTarget : rawTarget[..queryAt];
                if (!requestPath.StartsWith('/'))
                {
                    requestPath = http.Request.PathBase.Add(http.Request.Path).ToUriComponent();
                }
                response = PreparedResponse.Problem(diagnostic, publicRoot, options.MaxErrorBytes, route, arguments,
                    http.Request.Method, requestPath, transactionId, interactionId);
            }
            catch (InvalidOperationException exception)
            {
                LogFailure(http, exception);
                response = PreparedResponse.ErrorContractFailure(publicRoot, options.MaxErrorBytes, transactionId ?? interactionId);
            }
            if (response.StatusCode == StatusCodes.Status401Unauthorized && options.AuthenticationChallenge is { } challenge)
            {
                http.Response.Headers.WWWAuthenticate = challenge;
            }
            if (response.StatusCode == StatusCodes.Status405MethodNotAllowed && extensionAllow is not null)
            {
                http.Response.Headers.Allow = extensionAllow;
            }

            await response.WriteAsync(http, HttpMethods.IsHead(http.Request.Method), http.RequestAborted).ConfigureAwait(false);
        }

        private static void LogFailure(HttpContext http, Exception exception)
        {
            var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("XRegistry.AspNetCore");
            s_infrastructureFailure(logger, exception);
            LogCleanupFailures(logger, exception);
        }

        private static void LogHandledCleanupFailures(HttpContext http, Exception exception)
        {
            var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("XRegistry.AspNetCore");
            LogCleanupFailures(logger, exception, logContext: true);
        }

        private static void LogCleanupFailures(ILogger logger, Exception exception, bool logContext = false)
        {
            const int limit = 128;
            var pending = new Stack<Exception>();
            var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var logged = 0;
            pending.Push(exception);
            while (pending.TryPop(out var current))
            {
                if (!visited.Add(current))
                {
                    continue;
                }
                if (visited.Count > limit)
                {
                    s_cleanupLogLimit(logger, null);
                    return;
                }
                if (current.InnerException is { } inner)
                {
                    pending.Push(inner);
                }
                foreach (DictionaryEntry item in current.Data)
                {
                    if (item.Key is not string key ||
                        !(key.EndsWith("CleanupFailure", StringComparison.Ordinal) ||
                          key.EndsWith("DisposeFailure", StringComparison.Ordinal)))
                    {
                        continue;
                    }
                    if (logged++ == limit)
                    {
                        s_cleanupLogLimit(logger, null);
                        return;
                    }
                    if (logContext)
                    {
                        s_failureWithCleanup(logger, exception);
                        logContext = false;
                    }
                    var cleanupFailure = item.Value as Exception;
                    s_cleanupFailure(logger, key, cleanupFailure);
                    if (cleanupFailure is not null)
                    {
                        pending.Push(cleanupFailure);
                    }
                }
            }
        }
    }

    internal static string Method(RegistryAction action) => action switch
    {
        RegistryAction.Read => "GET",
        RegistryAction.Head => "HEAD",
        RegistryAction.Options => "OPTIONS",
        RegistryAction.Replace => "PUT",
        RegistryAction.Patch => "PATCH",
        RegistryAction.Post => "POST",
        RegistryAction.Delete => "DELETE",
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    internal static bool SupportsDocumentAction(RegistryAction action, bool restrictWrites) =>
        action != RegistryAction.Patch &&
        (!restrictWrites || action is not (RegistryAction.Replace or RegistryAction.Post));

    private static bool TryAction(string method, out RegistryAction action)
    {
        action = method switch
        {
            "GET" => RegistryAction.Read,
            "HEAD" => RegistryAction.Head,
            "OPTIONS" => RegistryAction.Options,
            "PUT" => RegistryAction.Replace,
            "PATCH" => RegistryAction.Patch,
            "POST" => RegistryAction.Post,
            "DELETE" => RegistryAction.Delete,
            _ => RegistryAction.Options
        };
        return method is "GET" or "HEAD" or "OPTIONS" or "PUT" or "PATCH" or "POST" or "DELETE";
    }

    private static void CheckHeaders(IHeaderDictionary headers, int limit, string path)
    {
        long size = 0;
        foreach (var header in headers)
        {
            size += header.Key.Length + 4;
            foreach (var value in header.Value)
            {
                size += value?.Length ?? 0;
            }
        }

        if (size > limit)
        {
            throw Error("request_headers_too_large", path, "The request headers exceed their byte budget.");
        }
    }

    private static bool MatchesRequestedDocument(RegistryPath? requested, RegistryPath projected) =>
        requested is { Kind: RegistryPathKind.Resource or RegistryPathKind.Version, HasView: false } &&
        !projected.HasView && MatchesRequestedEntity(requested, projected);

    private static bool MatchesRequestedEntity(RegistryPath? requested, RegistryPath projected) =>
        requested is not null && projected.Kind == requested.Kind &&
        requested.GroupType == projected.GroupType && requested.GroupId?.Value == projected.GroupId?.Value &&
        requested.ResourceType == projected.ResourceType && requested.ResourceId?.Value == projected.ResourceId?.Value &&
        requested.VersionId?.Value == projected.VersionId?.Value;

    private static bool IsExplicitExportQuery(List<KeyValuePair<string, string?>> parameters)
    {
        var inline = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in parameters)
        {
            if (name == "inline") { inline.UnionWith(string.IsNullOrEmpty(value) ? ["*"] : value.Split(',')); }
            else { return false; }
        }
        return inline.SetEquals(["*", "capabilities", "modelsource"]);
    }

    private static List<KeyValuePair<string, string?>> ParseQuery(string query, int limit, string path,
        out List<IReadOnlyList<string>> filterGroups)
    {
        if (query.Length > limit)
        {
            throw Error("request_target_too_large", path, "The query exceeds its character budget.");
        }

        var result = new List<KeyValuePair<string, string?>>();
        filterGroups = [];
        foreach (var field in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = field.IndexOf('=');
            var rawName = equals < 0 ? field : field[..equals];
            try
            {
                var name = DecodeQuery(rawName);
                if (name is "doc" or "bare")
                {
                    // Views are path suffixes in HTTP, not binding-specific operation flags.
                    if (equals >= 0) { _ = DecodeQuery(field[(equals + 1)..]); }
                    continue;
                }
                if (name == "filter")
                {
                    // A literal comma joins expressions. An escaped comma belongs to one expression.
                    var expressions = equals < 0 ? [""] : field[(equals + 1)..].Split(',').Select(DecodeQuery).ToArray();
                    filterGroups.Add(expressions);
                    result.Add(new(name, string.Join(',', expressions)));
                }
                else
                {
                    result.Add(new(name, equals < 0 ? null : DecodeQuery(field[(equals + 1)..])));
                }
            }
            catch (RegistryException exception)
            {
                throw Error("bad_flag", path, exception.Diagnostic.Message, ("flag", rawName));
            }
        }

        return result;
    }

    private static string DecodeQuery(string value)
    {
        var bytes = new byte[value.Length];
        var count = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '%')
            {
                if (index + 2 >= value.Length || !char.IsAsciiHexDigit(value[index + 1]) || !char.IsAsciiHexDigit(value[index + 2]))
                {
                    throw Error("bad_flag", "", "The query contains an invalid percent escape.");
                }

                bytes[count++] = Convert.ToByte(value.Substring(index + 1, 2), 16);
                index += 2;
            }
            else if (value[index] <= 127)
            {
                bytes[count++] = (byte)(value[index] == '+' ? ' ' : value[index]);
            }
            else
            {
                throw Error("bad_flag", "", "Query characters must use UTF-8 percent encoding.");
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, 0, count);
        }
        catch (DecoderFallbackException exception)
        {
            throw new RegistryException(new("bad_flag", "", "The query contains invalid UTF-8."), exception);
        }
    }

    private static async ValueTask<byte[]> ReadBodyAsync(Stream body, int maximum, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(8192, maximum)];
        while (true)
        {
            var read = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maximum - output.Length + 1)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToArray();
            }

            if (read > maximum - output.Length)
            {
                throw Error("request_too_large", "", "The metadata body exceeds its byte budget.");
            }

            output.Write(buffer, 0, read);
        }
    }

    internal static RegistryException Error(string code, string path, string message, params (string Name, string Value)[] arguments)
    {
        var exception = new RegistryException(new(code, path, message));
        if (arguments.Length != 0)
        {
            exception.Data["xregistry.args"] = arguments.ToDictionary(static pair => pair.Name, static pair => pair.Value, StringComparer.Ordinal);
        }

        return exception;
    }
}
