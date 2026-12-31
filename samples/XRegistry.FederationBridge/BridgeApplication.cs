// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using XRegistry.Federation;
using XRegistry.Http;
using XRegistry.Queries;

namespace XRegistry.Samples.Bridge;

public static class BridgeApplication
{
    public static IEndpointConventionBuilder Map(WebApplication app, BridgeHostOptions options,
        IReadOnlyList<FederationSourceRegistration> sources, IReadOnlyList<BridgeWriteMount> mounts)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (sources.Count is < 1 or > 8) { throw new ArgumentException("The bridge requires one to eight explicitly ordered sources.", nameof(sources)); }
        if (mounts.Count > 8 || mounts.Select(mount => mount.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != mounts.Count)
        {
            throw new ArgumentException("At most eight uniquely named fixed write-through mounts are supported.", nameof(mounts));
        }
        foreach (var mount in mounts) { BridgeWriteThrough.Validate(mount); }
        var handler = new Handler(options, sources.ToArray(), mounts.ToArray(), app.Lifetime.ApplicationStopping);
        app.Lifetime.ApplicationStopped.Register(handler.Dispose);
        return app.Map("/{**bridgePath}", (RequestDelegate)handler.InvokeAsync);
    }

    private sealed class Handler(BridgeHostOptions options, IReadOnlyList<FederationSourceRegistration> sources,
        IReadOnlyList<BridgeWriteMount> mounts, CancellationToken stopping) : IDisposable
    {
        private readonly SemaphoreSlim _admission = new(options.MaxConcurrentRequests, options.MaxConcurrentRequests);
        private readonly BridgePageStore _pages = new(options, sources);
        private static readonly Action<ILogger, string, int?, Exception?> s_failure = LoggerMessage.Define<string, int?>(
            LogLevel.Error, new EventId(1, "BridgeReadFailure"), "The bounded bridge read failed: {Outcome}, HTTP {SourceStatus}.");

        internal async Task InvokeAsync(HttpContext http)
        {
            using var deadline = new CancellationTokenSource(options.RequestTimeout);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping, deadline.Token);
            var token = lifetime.Token;
            var entered = false;
            try
            {
                var raw = http.Features.Get<IHttpRequestFeature>()?.RawTarget ?? throw new BridgeHttpException(400, "bad_target", "An exact HTTP request target is required.");
                if (raw.Length > 8192 + options.MaxQueryCharacters) { throw new BridgeHttpException(413, "too_large", "The request target exceeds its budget."); }
                var queryAt = raw.IndexOf('?');
                var rawPath = queryAt < 0 ? raw : raw[..queryAt];
                if (!AtMount(rawPath, options.AggregatePath))
                {
                    var mount = mounts.FirstOrDefault(candidate => AtMount(rawPath, options.MountPrefix + "/" + candidate.Name))
                        ?? throw new BridgeHttpException(404, "unknown_mount", "No configured bridge mount matches the exact path.");
                    entered = await _admission.WaitAsync(0, token).ConfigureAwait(false);
                    if (!entered) { throw new BridgeHttpException(503, "bridge_busy", "The bridge's bounded request capacity is in use."); }
                    var forwarded = await BridgeWriteThrough.ForwardAsync(http, mount,
                        rawPath[(options.MountPrefix.Length + 1 + mount.Name.Length)..],
                        queryAt < 0 ? "" : raw[queryAt..], options, token).ConfigureAwait(false);
                    try { await forwarded.WriteAsync(http, token).ConfigureAwait(false); }
                    catch (Exception exception) when (http.Request.Method is "PUT" or "PATCH" or "POST" or "DELETE" &&
                        exception is IOException or OperationCanceledException or InvalidOperationException)
                    {
                        throw new BridgeMutationUnknownException(exception);
                    }
                    return;
                }
                if (http.Request.Method is not ("GET" or "HEAD" or "OPTIONS"))
                {
                    http.Response.Headers.Allow = "GET, HEAD, OPTIONS";
                    throw new BridgeHttpException(405, "read_only_aggregate", "The producer-resolved aggregate is read-only.");
                }
                if (!options.AllowAnonymousReads && http.User.Identity?.IsAuthenticated != true)
                {
                    throw new BridgeHttpException(401, "unauthorized", "An authenticated reader is required.");
                }
                var presentation = BridgeViewQuery.Parse(queryAt < 0 ? "" : raw[(queryAt + 1)..],
                    options.MaxQueryCharacters, options.AuthorizeRetainedRead is not null);
                CheckHeaders(http.Request.Headers, options.MaxHeaderBytes);
                var relative = rawPath[options.AggregatePath.Length..];
                var path = RegistryPath.Parse(relative is "" or "/" ? "/" : relative);
                CheckModel(options.Model, path);
                if (presentation.Limit is not null || presentation.Cursor is not null)
                {
                    if (path.Kind is not (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection) ||
                        http.Request.Method is not ("GET" or "HEAD"))
                    {
                        throw new BridgeHttpException(400, "bad_flag", "Paging applies only to collection reads.");
                    }
                    if (options.AuthorizeRetainedRead is null) { throw new BridgeHttpException(501, "paging_not_configured", "No retained-read authorization policy is configured."); }
                }
                if (http.Request.Method == "OPTIONS")
                {
                    await new BridgeResponse(204, [], new(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Allow"] = "GET, HEAD, OPTIONS",
                        ["Link"] = "<" + options.PublicRoot.AbsoluteUri.TrimEnd('/') + ">;rel=xregistry-root"
                    }).WriteAsync(http, token).ConfigureAwait(false);
                    return;
                }
                entered = await _admission.WaitAsync(0, token).ConfigureAwait(false);
                if (!entered) { throw new BridgeHttpException(503, "bridge_busy", "The bridge's bounded request capacity is in use."); }
                if (presentation.Cursor is { } cursor)
                {
                    using var replayBudget = new RegistryQueryBudget(options.QueryLimits, options.TimeProvider, token);
                    var page = await _pages.ReadAsync(http.User, path, cursor, replayBudget).ConfigureAwait(false);
                    await page.WriteAsync(http, replayBudget.CancellationToken).ConfigureAwait(false);
                    return;
                }
                var eligible = new List<FederationSourceRegistration>();
                foreach (var source in sources)
                {
                    if (await options.AuthorizeSource(http.User, source.Name, token).ConfigureAwait(false)) { eligible.Add(source); }
                }
                if (eligible.Count == 0) { throw new BridgeHttpException(403, "forbidden_source", "The caller has no eligible configured read source."); }
                BridgeResponse response;
                var readBudget = new FederationReadBudget(options.ReadLimits);
                var view = new ProducerRegistryView(options.Model, options.PublicRoot, options.RegistryId,
                    eligible, readBudget, Capabilities(options));
                await using (view.ConfigureAwait(false))
                {
                    using var queryBudget = new RegistryQueryBudget(options.QueryLimits, options.TimeProvider, token);
                    var result = presentation.HasQuery
                        ? await view.ReadQueryAsync(new RegistryQueryRequest(path, options.PublicRoot)
                        { FilterGroups = presentation.Filters, Sort = presentation.Sort, DefaultSortById = presentation.Limit is not null },
                            presentation.View, queryBudget).ConfigureAwait(false)
                        : await view.ReadAsync(path, presentation.View, token).ConfigureAwait(false);
                    response = await PrepareAsync(result, path, view.Resource(path), options, readBudget, presentation.Limit is not null,
                        presentation.HasQuery ? queryBudget.CancellationToken : token).ConfigureAwait(false);
                    if (presentation.HasQuery) { queryBudget.Spend(0); }
                    if (presentation.Limit is { } limit)
                    {
                        response = await _pages.CreateAsync(http.User, path, queryAt < 0 ? "" : raw[(queryAt + 1)..],
                            limit, result, response, queryBudget).ConfigureAwait(false);
                    }
                    else if (options.AuthorizeRetainedRead is not null &&
                        path.Kind is (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection))
                    {
                        _pages.AddUnpagedSelf(result, response);
                    }
                }
                await response.WriteAsync(http, token).ConfigureAwait(false);
            }
            catch (BridgeMutationUnknownException exception)
            {
                Log(http, exception);
                if (!http.Response.HasStarted) { http.Response.Headers["X-Bridge-Mutation-Outcome"] = "unknown"; }
                await ProblemAsync(http, 503, "upstream_outcome_unknown", exception.Message, options.PublicRoot).ConfigureAwait(false);
            }
            catch (BridgeHttpException exception)
            {
                if (exception.Status >= 500 && exception.InnerException is not null) { Log(http, exception); }
                await ProblemAsync(http, exception.Status, exception.Code, exception.Message, options.PublicRoot,
                    exception.HeaderName).ConfigureAwait(false);
            }
            catch (RegistryException exception)
            {
                var code = exception.Diagnostic.Code;
                var status = code switch
                {
                    "not_found" => 404,
                    "too_large" or "byte_limit" => 413,
                    "server_busy" => 503,
                    "query_source_incomplete" or "invalid_query_source" => 502,
                    _ => 400
                };
                await ProblemAsync(http, status, code, "The bridge request or shared query could not be satisfied.", options.PublicRoot).ConfigureAwait(false);
            }
            catch (FormatException)
            {
                await ProblemAsync(http, 400, "invalid_header", "A request header or protocol value is malformed.", options.PublicRoot).ConfigureAwait(false);
            }
            catch (FederationException exception)
            {
                var status = exception.Code switch
                {
                    FederationErrorCode.NotFound => 404,
                    FederationErrorCode.PolicyDenied => 403,
                    FederationErrorCode.UnsupportedBinding or FederationErrorCode.UnsupportedOperation or FederationErrorCode.UnsupportedVersion => 501,
                    FederationErrorCode.LimitExceeded => 413,
                    FederationErrorCode.Unavailable => 503,
                    _ => 502
                };
                if (exception.Diagnostic == "alias_origin_conflict") { status = 409; }
                if (exception.Diagnostic is "malformed_xref" or "cannot_doc_xref" or "bad_inline" or "bad_flag") { status = 400; }
                Log(http, exception);
                var code = exception.Diagnostic is "alias_origin_conflict" or "malformed_xref" or "cannot_doc_xref" or "bad_inline" or "bad_flag"
                    ? exception.Diagnostic : "source_" + exception.Code.ToString().ToLowerInvariant();
                await ProblemAsync(http, status, code,
                    "The selected read view could not satisfy the request; no alternate Version origin was used.", options.PublicRoot).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (http.RequestAborted.IsCancellationRequested || stopping.IsCancellationRequested) { http.Abort(); }
                else { await ProblemAsync(http, 504, "bridge_timeout", "The bridge request deadline expired.", options.PublicRoot).ConfigureAwait(false); }
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException or AggregateException)
            {
                Log(http, exception);
                await ProblemAsync(http, 502, "source_failure", "The selected source could not complete the response.", options.PublicRoot).ConfigureAwait(false);
            }
            finally { if (entered) { _admission.Release(); } }
        }

        private static void Log(HttpContext http, Exception exception)
        {
            // Providers can serialize the entire exception graph, including protected upstream details.
            var failure = exception as FederationException;
            s_failure(http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("XRegistry.Bridge"),
                failure?.Code.ToString() ?? exception.GetType().Name, failure?.HttpStatusCode, null);
        }

        public void Dispose() { _pages.Clear(); _admission.Dispose(); }
    }

    private static JsonElement Capabilities(BridgeHostOptions options)
    {
        var value = JsonNode.Parse(ProducerRegistryView.Capabilities.GetRawText())!.AsObject();
        value["pagination"] = options.AuthorizeRetainedRead is not null;
        if (options.AuthorizeRetainedRead is not null) { value["flags"]!.AsArray().Add((JsonNode?)JsonValue.Create("limit")); }
        return RegistryJson.Parse(value.ToJsonString()).RootElement;
    }

    private static async ValueTask<BridgeResponse> PrepareAsync(ProducerRegistryResult result, RegistryPath path,
        RegistryResourceDefinition? resource, BridgeHostOptions options, FederationReadBudget readBudget,
        bool paginated, CancellationToken token)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Link"] = "<" + options.PublicRoot.AbsoluteUri.TrimEnd('/') + ">;rel=xregistry-root",
            ["Cache-Control"] = "no-store",
            ["X-Bridge-Sources"] = string.Join(",", result.Origins.Select(origin => origin.Name)),
            ["X-Bridge-Consistency"] = result.Origins.All(origin => origin.Context.IsImmutable) && result.Origins.Count != 0
                ? "per-source-pins" : "live-best-effort"
        };
        var origin = result.DocumentSelection?.Source ?? (result.Origins.Count == 1 ? result.Origins[0] : null);
        if (!paginated && result.DocumentSelection is { } selection)
        {
            headers["X-Bridge-Origins"] = EncodeOrigins([new(selection.VersionXid, selection.Source)], options, token);
        }
        else if (!paginated && result.MemberOrigins.Count != 0)
        {
            headers["X-Bridge-Origins"] = EncodeOrigins(result.MemberOrigins, options, token);
        }
        if (origin is not null)
        {
            headers["X-Bridge-Binding"] = RegistryHeaderEncoding.Encode(origin.Context.Binding);
            if (origin.Context.Revision is { } revision) { headers["X-Bridge-Revision"] = RegistryHeaderEncoding.Encode(revision); }
            if (origin.Context.RootSha256 is { } hash) { headers["X-Bridge-Root-Sha256"] = hash; }
        }
        var documentRequested = result.IsDocument;
        byte[] body;
        var status = 200;
        if (documentRequested)
        {
            EncodeMetadataHeaders(result.Metadata, resource!, headers, options, readBudget, token);
            var documentUrl = PublicUrl(options.PublicRoot, path.ToXid());
            headers["xRegistry-self"] = RegistryHeaderEncoding.Encode(documentUrl, options.MaxHeaderBytes);
            headers["xRegistry-detailsurl"] = RegistryHeaderEncoding.Encode(documentUrl + "$details", options.MaxHeaderBytes);
            headers["Content-Disposition"] = new ContentDispositionHeaderValue("attachment")
            {
                FileName = path.ResourceId!.Value
            }.ToString();
            if (path.Kind == RegistryPathKind.Version &&
                result.SelectedXid.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 6)
            {
                headers["Content-Location"] = PublicUrl(options.PublicRoot, result.SelectedXid);
            }
            if (result.Document is { } document)
            {
                var contentType = document.ContentType ?? "application/octet-stream";
                if (result.Metadata.TryGetProperty("contenttype", out var declared) &&
                    declared.GetString() != contentType)
                {
                    throw new BridgeHttpException(502, "inconsistent_document", "The captured Document and metadata disagree about content type.");
                }
                if (result.Metadata.TryGetProperty(resource!.Singular + "url", out var recorded))
                {
                    if (recorded.ValueKind != JsonValueKind.String || recorded.GetString() is not { } location)
                    {
                        throw new BridgeHttpException(502, "inconsistent_document",
                            "The selected Version has an invalid Document URL.");
                    }
                    headers["Location"] = AuthorizedDocumentLocation(location, options);
                    status = 303;
                    body = [];
                }
                else
                {
                    if (document.Length > options.MaxResponseBytes) { throw new BridgeHttpException(413, "too_large", "The exact Document exceeds the response budget."); }
                    using var stream = document.OpenRead();
                    body = await ReadBoundedAsync(stream, options.MaxResponseBytes, token).ConfigureAwait(false);
                    headers["Content-Type"] = contentType;
                }
            }
            else if (result.ExternalDocument.ValueKind == JsonValueKind.Object)
            {
                if (!result.ExternalDocument.TryGetProperty("kind", out var kind) ||
                    kind.ValueKind != JsonValueKind.String || kind.GetString() != "external" ||
                    !result.ExternalDocument.TryGetProperty("uri", out var value) || value.ValueKind != JsonValueKind.String ||
                    value.GetString() is not { } location)
                {
                    throw new BridgeHttpException(403, "external_document_denied", "The explicit external Document origin is not authorized.");
                }
                AuthorizedDocumentLocation(location, options);
                if (!result.Metadata.TryGetProperty(resource!.Singular + "url", out var recorded) ||
                    recorded.ValueKind != JsonValueKind.String ||
                    !string.Equals(recorded.GetString(), location, StringComparison.Ordinal))
                {
                    throw new BridgeHttpException(502, "inconsistent_document",
                        "The external Document descriptor disagrees with the selected Version URL.");
                }
                headers["Location"] = location;
                status = 303;
                body = [];
            }
            else { throw new BridgeHttpException(502, "missing_document", "No exact Document or explicit external descriptor was returned."); }
        }
        else
        {
            if (result.PrunedMetadata.ValueKind == JsonValueKind.Object)
            {
                foreach (var member in result.PrunedMetadata.EnumerateObject())
                {
                    var text = member.Value.ValueKind == JsonValueKind.String ? member.Value.GetString()! : member.Value.GetRawText();
                    headers.Add("xRegistry-" + member.Name, RegistryHeaderEncoding.Encode(text, options.MaxHeaderBytes));
                }
            }
            headers["Content-Type"] = "application/json; charset=utf-8";
            if (paginated) { body = []; }
            else
            {
                body = Encoding.UTF8.GetBytes(result.Metadata.GetRawText());
                if (body.Length > options.MaxResponseBytes) { throw new BridgeHttpException(413, "too_large", "The metadata response exceeds its byte budget."); }
            }
        }
        ValidateResponseHeaders(headers, options.MaxHeaderBytes);
        return new(status, body, headers);
    }

    internal static string EncodeOrigins(IEnumerable<KeyValuePair<string, FederationViewOrigin>> origins,
        BridgeHostOptions options, CancellationToken token) =>
        RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            foreach (var (xid, origin) in origins)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteStartObject(xid);
                writer.WriteString("source", origin.Name);
                writer.WriteString("binding", origin.Context.Binding);
                writer.WriteString("revision", origin.Context.Revision);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, new RegistryJsonLimits { MaxBytes = options.MaxHeaderBytes }).RootElement.GetRawText();

    private static string AuthorizedDocumentLocation(string location, BridgeHostOptions options)
    {
        if (!Uri.IsWellFormedUriString(location, UriKind.Absolute) ||
            !Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
            uri.Scheme is not ("http" or "https") || !options.ExternalDocumentOrigins.Any(origin => SameOrigin(origin, uri)))
        {
            throw new BridgeHttpException(403, "external_document_denied", "The explicit external Document origin is not authorized.");
        }
        return location;
    }

    internal static RegistryResourceDefinition? CheckModel(RegistryModel model, RegistryPath path)
    {
        if (path.GroupType is null) { return null; }
        if (!model.Groups.TryGetValue(path.GroupType, out var group)) { throw new BridgeHttpException(404, "unknown_type", "The Group type is not part of the configured model."); }
        if (path.ResourceType is null) { return null; }
        return group.Resources.TryGetValue(path.ResourceType, out var resource) ? resource :
            throw new BridgeHttpException(404, "unknown_type", "The Resource type is not part of the configured model.");
    }

    internal static bool AtMount(string path, string mount) =>
        path == mount || path.StartsWith(mount + "/", StringComparison.Ordinal);

    internal static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) && left.Port == right.Port;

    internal static string PublicUrl(Uri root, string xid) =>
        root.AbsoluteUri.TrimEnd('/') + (xid == "/" ? "" : "/" + string.Join('/', xid[1..].Split('/')
            .Select(segment => Uri.EscapeDataString(RegistryId.ParseEscaped(segment).Value))));

    internal static async ValueTask<byte[]> ReadBoundedAsync(Stream input, int maximum, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[(int)Math.Min((long)maximum + 1, 8192)];
        while (true)
        {
            var available = (int)Math.Min(buffer.Length, maximum - output.Length + 1);
            var count = await input.ReadAsync(buffer.AsMemory(0, available), token).ConfigureAwait(false);
            if (count == 0) { break; }
            if (count > maximum - output.Length) { throw new BridgeHttpException(413, "too_large", "An HTTP body exceeds its byte budget."); }
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    internal static void CheckHeaders(IHeaderDictionary headers, int maximum)
    {
        long bytes = 0;
        foreach (var header in headers)
        {
            bytes += header.Key.Length + header.Value.Sum(value => value?.Length ?? 0);
            if (bytes > maximum) { throw new BridgeHttpException(413, "too_large", "The HTTP headers exceed their byte budget."); }
        }
    }

    private static void EncodeMetadataHeaders(JsonElement metadata, RegistryResourceDefinition resource,
        Dictionary<string, string> headers, BridgeHostOptions options, FederationReadBudget readBudget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rawMetadata = metadata.GetRawText();
        readBudget.ChargeWork(1L + rawMetadata.Length);
        var limits = new RegistryJsonLimits
        {
            MaxBytes = readBudget.Limits.MaxResultBytes,
            MaxDepth = readBudget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Min(int.MaxValue, Math.Max(1, readBudget.Limits.MaxWork - readBudget.Work))
        };
        try
        {
            var encoded = RegistryHeaderMetadata.Encode(RegistryJson.Parse(rawMetadata, limits), resource,
                RegistryHeaderMetadataDirection.Response, new()
                {
                    MaxHeaderBytes = options.MaxHeaderBytes,
                    // The byte budget already bounds the number of emitted fields.
                    MaxHeaderCount = options.MaxHeaderBytes,
                    Json = limits,
                    RejectUnrepresentableResponseMaps = true,
                    ChargeWork = count =>
                    {
                        token.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(count);
                    }
                });
            foreach (var header in encoded)
            {
                if (!headers.TryAdd(header.Key, header.Value))
                {
                    throw new BridgeHttpException(502, "header_representation", "Source metadata cannot be represented unambiguously in HTTP headers.");
                }
            }
        }
        catch (RegistryException exception)
        {
            var limited = exception.Diagnostic.Code is "too_large" or "byte_limit" or "node_limit" or "depth_limit" or "number_limit";
            throw new BridgeHttpException(limited ? 413 : 502, limited ? "too_large" : "header_representation",
                limited ? "The response metadata exceeds its budget." :
                    "Source metadata cannot be represented unambiguously in HTTP headers.", exception);
        }
    }

    internal static bool IsToken(char value) => char.IsAsciiLetterOrDigit(value) ||
        value is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';

    internal static void ValidateResponseHeaders(Dictionary<string, string> headers, int maximum)
    {
        long size = 0;
        foreach (var header in headers)
        {
            size += header.Key.Length + header.Value.Length + 4;
            if (!header.Key.All(IsToken) ||
                header.Value.Any(character => character > '~' || character < ' ' && character != '\t'))
            {
                throw new BridgeHttpException(502, "header_representation", "The response headers are not safely representable.");
            }
        }
        if (size > maximum) { throw new BridgeHttpException(413, "too_large", "The response headers exceed their budget."); }
        if (headers.TryGetValue("Content-Type", out var media) && !RegistryHeaderMetadata.TryParseConcreteMediaType(media, out _))
        {
            throw new BridgeHttpException(502, "header_representation", "The response Content-Type is invalid.");
        }
    }

    internal static async Task ProblemAsync(HttpContext http, int status, string code, string detail, Uri root,
        string? headerName = null)
    {
        if (http.Response.HasStarted || http.RequestAborted.IsCancellationRequested) { http.Abort(); return; }
        var allow = http.Response.Headers.Allow;
        var outcome = http.Response.Headers["X-Bridge-Mutation-Outcome"];
        http.Response.Headers.Clear();
        if (allow.Count != 0) { http.Response.Headers.Allow = allow; }
        if (outcome.Count != 0) { http.Response.Headers["X-Bridge-Mutation-Outcome"] = outcome; }
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject();
            json.WriteString("type", headerName is null ? "urn:xregistry-dotnet:bridge:" + code :
                "https://github.com/xregistry/spec/blob/main/core/http.md#header_error");
            json.WriteString("code", code);
            json.WriteNumber("status", status);
            if (headerName is null)
            {
                json.WriteString("title", detail);
            }
            else
            {
                var target = http.Features.Get<IHttpRequestFeature>()?.RawTarget;
                var query = target?.IndexOf('?') ?? -1;
                var subject = target is not null && target.StartsWith('/') ? (query < 0 ? target : target[..query]) :
                    http.Request.PathBase.Add(http.Request.Path).ToUriComponent();
                json.WriteString("title", $"For \"{subject}\", there was an error processing HTTP header \"{headerName}\": {detail}.");
                json.WriteString("subject", subject);
                json.WriteStartObject("args");
                json.WriteString("name", headerName);
                json.WriteString("error_detail", detail);
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        http.Response.StatusCode = status;
        http.Response.ContentType = headerName is null ? "application/problem+json" : "application/json; charset=utf-8";
        http.Response.Headers.Link = "<" + root.AbsoluteUri.TrimEnd('/') + ">;rel=xregistry-root";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.ContentLength = bytes.Length;
        if (http.Request.Method != "HEAD")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await http.Response.Body.WriteAsync(bytes.ToArray(), timeout.Token).ConfigureAwait(false);
        }
    }
}

internal sealed class BridgeResponse(int status, byte[] body, Dictionary<string, string> headers)
{
    internal int StatusCode => status;
    internal Dictionary<string, string> Headers => headers;
    internal async Task WriteAsync(HttpContext http, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        http.Response.StatusCode = status;
        foreach (var header in headers) { http.Response.Headers[header.Key] = header.Value; }
        if (status is not (204 or 304) && !headers.ContainsKey("Content-Length") &&
            (http.Request.Method != "HEAD" || body.Length != 0))
        {
            http.Response.ContentLength = body.Length;
        }
        if (http.Request.Method != "HEAD" && body.Length != 0) { await http.Response.Body.WriteAsync(body, token).ConfigureAwait(false); }
    }
}

internal sealed class BridgeHttpException(int status, string code, string message, Exception? inner = null) : Exception(message, inner)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
    internal string? HeaderName { get; init; }
}
