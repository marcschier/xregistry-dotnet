// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text;
using XRegistry.Http;

namespace XRegistry.Client;

/// <summary>Performs single-dispatch HTTP operations against arbitrary model-defined Registry paths.</summary>
public sealed partial class XRegistryHttpClient : IDisposable
{
    private readonly HttpClient _client;
    private readonly RegistryHttpConnectionPolicy _policy;
    private Uri _root;
    private Uri? _readRoot;
    private readonly XRegistryHttpClientOptions _options;
    private readonly bool _ownsClient;
    private bool _disposed;

    /// <summary>Constructs an owned, origin-isolated Registry HTTP client.</summary>
    /// <param name="registryRoot">The configured Registry API root.</param>
    /// <param name="options">Finite budgets and explicit loopback/private-origin permissions.</param>
    public XRegistryHttpClient(Uri registryRoot, XRegistryHttpClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registryRoot);
        _options = options ?? new XRegistryHttpClientOptions();
        _options.Validate();
        _policy = new RegistryHttpConnectionPolicy(
            registryRoot, _options.AllowLoopbackHttp, _options.AllowPrivateOrigin);
        _root = new Uri(registryRoot.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        _client = _policy.CreateClient(_options.RequestTimeout);
        _ownsClient = true;
        RegistryHttpContentDecoding.ConfigureAcceptEncoding(_client.DefaultRequestHeaders, _options);
    }

    /// <summary>Creates a client over a caller-owned HTTP pipeline for application-specific credentials and transport.</summary>
    /// <param name="registryRoot">The configured Registry API root, still subject to the same origin policy.</param>
    /// <param name="client">The caller-owned HTTP client. This instance is never disposed by the Registry client.</param>
    /// <param name="options">Finite budgets and explicit loopback/private-origin permissions.</param>
    /// <remarks>
    /// The supplied pipeline must disable redirects, automatic retries, cookie handling and challenge-driven replay.
    /// Responses that expose a changed final request URI are rejected, but a pipeline may already have dispatched a
    /// mutation before that check; the caller is responsible for pipeline configuration.
    /// </remarks>
    public static XRegistryHttpClient Create(
        Uri registryRoot, HttpClient client, XRegistryHttpClientOptions? options = null) =>
        new(registryRoot, client, options, ownsClient: false);

    private XRegistryHttpClient(
        Uri registryRoot, HttpClient client, XRegistryHttpClientOptions? options, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(registryRoot);
        ArgumentNullException.ThrowIfNull(client);
        _options = options ?? new XRegistryHttpClientOptions();
        _options.Validate();
        _policy = new RegistryHttpConnectionPolicy(
            registryRoot, _options.AllowLoopbackHttp, _options.AllowPrivateOrigin);
        _root = new Uri(registryRoot.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
        _client = client;
        _ownsClient = ownsClient;
        ValidateDefaultHeaders();
    }

    /// <summary>Gets the configured, normalized Registry root; upstream links do not change it.</summary>
    public Uri Root => _root;

    internal Uri ReadRoot => _readRoot ?? _root;

    // Federation distinguishes the exact root request from the directory used for descendants.
    internal void SelectReadRoot(Uri root)
    {
        EnsureOrigin(root);
        var mount = !root.AbsolutePath.EndsWith('/') && root.AbsolutePath + "/" == _root.AbsolutePath;
        if (root.Query.Length != 0 || root.Fragment.Length != 0 || !mount && !ContainsPath(root.AbsolutePath))
        {
            throw new InvalidDataException("The selected read root is outside the configured Registry.");
        }
        _readRoot = root;
        _root = root.AbsolutePath.EndsWith('/') ? root : new Uri(root.AbsoluteUri + "/", UriKind.Absolute);
    }

    private bool ContainsPath(string path) =>
        path.StartsWith(_root.AbsolutePath, StringComparison.Ordinal) ||
        path == _readRoot?.AbsolutePath;

    /// <summary>Sends exactly one complete HTTP request and returns its unchanged result.</summary>
    /// <param name="method">The HTTP method required by the binding for the addressed representation.</param>
    /// <param name="path">An escaped Registry-relative path, optionally starting with one slash.</param>
    /// <param name="body">Optional request bytes; an empty value is present, unlike null.</param>
    /// <param name="contentType">The Content-Type for a present body.</param>
    /// <param name="query">Ordered query values. Use lowercase names for xRegistry flags, null for binary and
    /// collections, and one nonempty value for each single-valued flag. Extension parameters retain their spelling.</param>
    /// <param name="filterGroups">Alternative groups of AND expressions. Supply these instead of query entries named filter.</param>
    /// <param name="cancellationToken">Cancellation covering dispatch and response consumption.</param>
    /// <returns>An owned response whose disposal releases the connection and deadline.</returns>
    /// <remarks>
    /// No mutation is retried. An exception after dispatch can leave an unknown mutation outcome.
    /// Registry error statuses remain response values. This low-level API does not infer model
    /// capabilities or replace a single operation with multiple requests.
    /// </remarks>
    public async ValueTask<XRegistryHttpResponse> SendAsync(
        HttpMethod method,
        string path = "",
        ReadOnlyMemory<byte>? body = null,
        string? contentType = null,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null,
        IReadOnlyList<IReadOnlyList<string>>? filterGroups = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(method);
        var uri = BuildUri(path, query, filterGroups);
        EnsureOrigin(uri);
        if (body is { Length: var length } && length > _options.MaxMetadataBytes)
        {
            throw new ArgumentException("Buffered request bytes exceed the configured limit.", nameof(body));
        }

        if (body is null && contentType is not null)
        {
            throw new ArgumentException("Content-Type requires a present request body.", nameof(contentType));
        }

        var parsedContentType = contentType is null ? null : ParseContentType(contentType);
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body.Value.ToArray());
            if (parsedContentType is not null)
            {
                request.Content.Headers.ContentType = parsedContentType;
            }
        }

        return await SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends one GET with a caller-supplied strong If-Match validator for that representation.</summary>
    /// <remarks>The caller must select the same path, query, content negotiation, and authorization scope as
    /// the validator. A failed precondition remains an HTTP response. This method does not retry or use a cache.</remarks>
    public async ValueTask<XRegistryHttpResponse> GetIfMatchAsync(string path, string strongEntityTag,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null,
        IReadOnlyList<IReadOnlyList<string>>? filterGroups = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tag = ParseStrongEntityTag(strongEntityTag);
        var uri = BuildUri(path, query, filterGroups);
        EnsureOrigin(uri);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.IfMatch.Add(tag);
        return await SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal static EntityTagHeaderValue ParseStrongEntityTag(string strongEntityTag)
    {
        ArgumentNullException.ThrowIfNull(strongEntityTag);
        if (!EntityTagHeaderValue.TryParse(strongEntityTag, out var tag) || tag.IsWeak || tag.Tag == "*")
        {
            throw new ArgumentException("Supply one strong quoted HTTP entity tag, not a wildcard.", nameof(strongEntityTag));
        }
        return tag;
    }

    /// <summary>Streams one caller-owned Document body once, enforcing actual bytes and the complete request deadline.</summary>
    /// <remarks>The stream is not disposed. A failed upload can have an unknown remote outcome; it is never retried by this client.</remarks>
    public async ValueTask<XRegistryHttpResponse> SendDocumentAsync(
        HttpMethod method, string path, Stream document, string contentType,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        if (!document.CanRead)
        {
            throw new ArgumentException("The Document stream must be readable.", nameof(document));
        }

        var uri = BuildUri(path, query);
        EnsureOrigin(uri);
        var parsedContentType = ParseContentType(contentType);
        using var request = new HttpRequestMessage(method, uri);
        request.Content = new SingleUseDocumentContent(document, _options.MaxDocumentBytes);
        request.Content.Headers.ContentType = parsedContentType;
        return await SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static MediaTypeHeaderValue ParseContentType(string contentType) =>
        RegistryHeaderMetadata.TryParseConcreteMediaType(contentType, out var parsed) ? parsed :
            throw new FormatException("Content-Type must be an ASCII field naming one concrete media type without repeated parameters.");

    private async ValueTask<XRegistryHttpResponse> SendRequestAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("The HTTP request has no destination.");
        EnsureOrigin(uri);
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.RequestTimeout);
        var transferred = false;
        try
        {
            ValidateDefaultHeaders();
            if (_options.AuthorizationProvider is not null)
            {
                request.Headers.Authorization =
                    await _options.AuthorizationProvider(uri, deadline.Token).ConfigureAwait(false);
            }

            var response = await _client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (request.RequestUri is not { } dispatchedUri || uri != dispatchedUri ||
                !_policy.IsOriginAllowed(dispatchedUri) ||
                response.RequestMessage?.RequestUri is { } finalUri &&
                (uri != finalUri || !_policy.IsOriginAllowed(finalUri)))
            {
                response.Dispose();
                throw new InvalidDataException(
                    "The injected HTTP client changed the request destination. Disable automatic redirects and mutation retries.");
            }
            transferred = true;
            return new XRegistryHttpResponse(response, uri, deadline, _options);
        }
        finally
        {
            if (!transferred)
            {
                deadline.Dispose();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    private void EnsureOrigin(Uri uri)
    {
        if (!_policy.IsOriginAllowed(uri))
        {
            throw new ArgumentException("The request destination is outside the configured Registry origin.", nameof(uri));
        }
    }

    private void ValidateDefaultHeaders()
    {
        if (_client.DefaultRequestHeaders.Host is not null)
        {
            throw new ArgumentException("An xRegistry HTTP client cannot override the configured Host header.");
        }
        foreach (var header in _client.DefaultRequestHeaders)
        {
            if (header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("If-Match", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("If-None-Match", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("If-Modified-Since", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("If-Unmodified-Since", StringComparison.OrdinalIgnoreCase) ||
                header.Key.Equals("If-Range", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Default Registry attributes or validators change request semantics.");
            }
        }
    }

    private Uri BuildUri(string path, IReadOnlyList<KeyValuePair<string, string?>>? query,
        IReadOnlyList<IReadOnlyList<string>>? filterGroups = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length > _options.MaxUriLength || path.IndexOfAny(['\\', '?', '#']) >= 0 ||
            path.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("The Registry-relative path is malformed.", nameof(path));
        }

        var relative = path.StartsWith('/') ? path[1..] : path;
        foreach (var segment in relative.Split('/'))
        {
            if (segment.Length == 0 && relative.Length != 0)
            {
                throw new ArgumentException("Empty path segments are not supported.", nameof(path));
            }

            for (var index = 0; index < segment.Length; index++)
            {
                if (segment[index] == '%' &&
                    (index + 2 >= segment.Length || !Uri.IsHexDigit(segment[index + 1]) ||
                        !Uri.IsHexDigit(segment[index + 2])))
                {
                    throw new ArgumentException("The path contains an invalid escape.", nameof(path));
                }
            }

            var decoded = Uri.UnescapeDataString(segment);
            if (decoded is "." or ".." || decoded.IndexOfAny(['/', '\\']) >= 0 ||
                decoded.Any(char.IsControl))
            {
                throw new ArgumentException("The path contains an unsafe segment.", nameof(path));
            }
        }

        var builder = new StringBuilder(relative.Length == 0 ? ReadRoot.AbsoluteUri : _root.AbsoluteUri);
        builder.Append(relative);
        var parameterCount = query?.Count ?? 0;
        if (parameterCount > _options.MaxQueryParameters - (filterGroups?.Count ?? 0))
        {
            throw new ArgumentException("The request exceeds its query parameter limit.", nameof(query));
        }
        if (query is not null)
        {
            HashSet<string>? singletons = null;
            for (var index = 0; index < query.Count; index++)
            {
                var parameter = query[index];
                ArgumentException.ThrowIfNullOrEmpty(parameter.Key);
                if (parameter.Key == "filter" && filterGroups is { Count: > 0 })
                {
                    throw new ArgumentException("Structured and textual filters cannot be combined.", nameof(filterGroups));
                }
                if (parameter.Key.Length > _options.MaxUriLength ||
                    parameter.Value?.Length > _options.MaxUriLength)
                {
                    throw new ArgumentException("A query parameter exceeds the URI byte budget.", nameof(query));
                }

                var name = parameter.Key.ToLowerInvariant();
                if (name is "binary" or "collections" or "epoch" or "setdefaultversionid" or "sort" or
                    "specversion" or "limit" or "cursor" or "inline" or "ignore" or "filter")
                {
                    if (name != parameter.Key)
                    {
                        throw new ArgumentException("Registry flag names must be lowercase.", nameof(query));
                    }
                    if (name is not ("inline" or "ignore" or "filter"))
                    {
                        if (!(singletons ??= new(StringComparer.Ordinal)).Add(name))
                        {
                            throw new ArgumentException("A single-valued Registry flag cannot be repeated.", nameof(query));
                        }
                        if (name is "binary" or "collections" ? parameter.Value is not null : string.IsNullOrEmpty(parameter.Value))
                        {
                            throw new ArgumentException("Use a bare Boolean flag or supply a nonempty singleton value.", nameof(query));
                        }
                    }
                }
                builder.Append(index == 0 ? '?' : '&').Append(Uri.EscapeDataString(parameter.Key));
                if (parameter.Value is not null)
                {
                    builder.Append('=').Append(Uri.EscapeDataString(parameter.Value));
                }

                if (builder.Length > _options.MaxUriLength)
                {
                    throw new ArgumentException("The request exceeds its URI byte budget.", nameof(query));
                }
            }
        }

        if (filterGroups is not null)
        {
            foreach (var group in filterGroups)
            {
                if (group is null || group.Count == 0)
                {
                    throw new ArgumentException("A filter group must contain expressions.", nameof(filterGroups));
                }
                builder.Append(parameterCount++ == 0 ? "?filter=" : "&filter=");
                for (var index = 0; index < group.Count; index++)
                {
                    var expression = group[index];
                    ArgumentException.ThrowIfNullOrEmpty(expression, nameof(filterGroups));
                    if (index != 0) { builder.Append(','); }
                    if (expression.Length > _options.MaxUriLength - builder.Length)
                    {
                        throw new ArgumentException("A filter exceeds the URI byte budget.", nameof(filterGroups));
                    }
                    builder.Append(Uri.EscapeDataString(expression));
                }
            }
        }

        if (builder.Length > _options.MaxUriLength)
        {
            throw new ArgumentException("The request exceeds its URI byte budget.", nameof(path));
        }

        var result = new Uri(builder.ToString(), UriKind.Absolute);
        if (result.AbsoluteUri.Length > _options.MaxUriLength ||
            !ContainsPath(result.AbsolutePath))
        {
            throw new ArgumentException("The request escapes the configured Registry root.", nameof(path));
        }

        return result;
    }
}
