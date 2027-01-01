// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using XRegistry.Client;
using XRegistry.Http;

namespace XRegistry.Samples.Bridge;

internal static class BridgeWriteThrough
{
    private static readonly HashSet<string> s_flags = new(StringComparer.Ordinal)
    {
        "binary", "collections", "epoch", "filter", "ignore", "inline",
        "setdefaultversionid", "sort", "specversion", "limit", "offset"
    };
    private static readonly HashSet<string> s_requestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "If-Match", "If-None-Match", "If-Modified-Since", "If-Unmodified-Since", "Range", "If-Range"
    };
    private static readonly HashSet<string> s_responseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Length", "Content-Language", "Content-Disposition", "Content-Location",
        "Location", "Link", "ETag", "Last-Modified", "Cache-Control", "Expires", "Vary",
        "Retry-After", "Allow", "WWW-Authenticate", "Accept-Ranges", "Content-Range"
    };
    private static readonly HashSet<string> s_singleLinkParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "rel", "media", "title", "title*", "type", "offset", "limit", "count"
    };

    internal static void Validate(BridgeWriteMount mount)
    {
        RegistryId.Parse(mount.Name);
        ArgumentNullException.ThrowIfNull(mount.Model);
        ArgumentNullException.ThrowIfNull(mount.UpstreamRoot);
        _ = new RegistryHttpConnectionPolicy(mount.UpstreamRoot, mount.AllowLoopbackHttp, mount.AllowPrivateOrigin);
        if (mount.UpstreamRoot.OriginalString.Contains('\\', StringComparison.Ordinal) ||
            mount.UpstreamRoot.AbsolutePath.Split('/').Any(part => part is "." or ".."))
        {
            throw new ArgumentException("A mount needs a canonical, explicitly authorized Registry root.");
        }
    }

    internal static async ValueTask<BridgeResponse> ForwardAsync(HttpContext http, BridgeWriteMount mount,
        string relative, string rawQuery, BridgeHostOptions options, CancellationToken token)
    {
        var method = http.Request.Method;
        if (method is not ("GET" or "HEAD" or "OPTIONS" or "PUT" or "PATCH" or "POST" or "DELETE"))
        {
            throw new BridgeHttpException(405, "unsupported_method", "The mount accepts only core HTTP methods.");
        }
        var mutation = method is "PUT" or "PATCH" or "POST" or "DELETE";
        if (http.User.Identity?.IsAuthenticated != true && (mutation || !options.AllowAnonymousReads))
        {
            throw new BridgeHttpException(401, "unauthorized", "The mount requires an authenticated caller.");
        }
        var path = RegistryPath.Parse(relative is "" or "/" ? "/" : relative);
        var resource = BridgeApplication.CheckModel(mount.Model, path);
        if (mutation && path.Kind is RegistryPathKind.Model or RegistryPathKind.ModelSource or
            RegistryPathKind.Capabilities or RegistryPathKind.CapabilitiesOffered or RegistryPathKind.Export or RegistryPathKind.Discovery)
        {
            throw new BridgeHttpException(501, "unsupported_administration", "This fixed-model mount does not enable upstream model/capability administration.");
        }
        if (method == "PATCH" && resource?.HasDocument == true && !path.HasView &&
            path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version)
        {
            throw new BridgeHttpException(405, "view_required", "Document-bearing PATCH requests require the metadata path.");
        }
        ValidateQuery(rawQuery, options.MaxQueryCharacters);
        BridgeApplication.CheckHeaders(http.Request.Headers, options.MaxHeaderBytes);
        if (http.Request.Headers.ContentEncoding.Count != 0 &&
            http.Request.Headers.ContentEncoding.ToString() != "identity")
        {
            throw new BridgeHttpException(415, "unsupported_encoding", "The bounded write-through profile requires identity request bytes.");
        }
        if (!mutation && (http.Request.ContentLength > 0 || http.Request.Headers.TransferEncoding.Count != 0))
        {
            throw new BridgeHttpException(400, "unexpected_body", "Read-only mount operations do not accept a body.");
        }
        if (http.Request.ContentLength > options.MaxRequestBytes)
        {
            throw new BridgeHttpException(413, "too_large", "The request body exceeds its byte budget.");
        }
        var document = resource?.HasDocument == true && !path.HasView &&
            path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version;
        ValidateMetadataHeaders(http.Request.Headers, resource, document && mutation, options.MaxHeaderBytes);
        if (!await options.AuthorizeMount(http.User, mount.Name, new HttpMethod(method), token).ConfigureAwait(false))
        {
            throw new BridgeHttpException(403, "forbidden_mount", "The caller is not authorized for this configured mount.");
        }
        MediaTypeHeaderValue? contentType = null;
        if (mutation && http.Request.Headers.TryGetValue("Content-Type", out var media) &&
            (media.Count != 1 || !RegistryHeaderMetadata.TryParseConcreteMediaType(media[0], out contentType)))
        {
            throw HeaderError("Content-Type", "the request must specify one valid media type");
        }
        var body = mutation
            ? await BridgeApplication.ReadBoundedAsync(http.Request.Body, options.MaxRequestBytes, token).ConfigureAwait(false)
            : [];
        if (mutation && !document)
        {
            if (body.Length == 0 && method != "DELETE")
            {
                throw new BridgeHttpException(400, "missing_body", "A metadata mutation requires an explicit JSON body.");
            }
            if (body.Length != 0)
            {
                var metadata = RegistryJson.Parse(body, new RegistryJsonLimits { MaxBytes = options.MaxRequestBytes });
                if (metadata.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new BridgeHttpException(400, "invalid_metadata", "A metadata mutation requires an object.");
                }
            }
        }
        var root = mount.UpstreamRoot.AbsoluteUri.TrimEnd('/');
        var uri = new Uri(root + (path.EscapedPath == "/" ? "" : path.EscapedPath) + rawQuery,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        var policy = new RegistryHttpConnectionPolicy(mount.UpstreamRoot, mount.AllowLoopbackHttp, mount.AllowPrivateOrigin);
        CheckUri(policy, mount.UpstreamRoot, uri);
        using var client = policy.CreateClient(options.RequestTimeout);
        using var request = new HttpRequestMessage(new HttpMethod(method), uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.ConnectionClose = true;
        request.Headers.AcceptEncoding.Add(new("identity"));
        foreach (var header in http.Request.Headers)
        {
            if (s_requestHeaders.Contains(header.Key) || header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase))
            {
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                {
                    throw HeaderError(header.Key, "the request header cannot be forwarded");
                }
            }
        }
        if (mutation && (body.Length != 0 || document || http.Request.ContentLength is not null || http.Request.Headers.TransferEncoding.Count != 0))
        {
            request.Content = new SingleDispatchContent(body);
            if (contentType is not null) { request.Content.Headers.ContentType = contentType; }
        }
        if (mount.AuthorizationProvider is { } credentials)
        {
            request.Headers.Authorization = await credentials(uri, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        var dispatched = false;
        try
        {
            dispatched = true;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri != uri)
            {
                throw new BridgeHttpException(502, "redirected_transport", "The upstream transport changed the authorized request URI.");
            }
            if (response.Content.Headers.ContentEncoding.Any(encoding => encoding != "identity"))
            {
                throw new BridgeHttpException(502, "unsupported_encoding", "The upstream ignored the identity-only response profile.");
            }
            var checkContentLength = method != "HEAD" && response.StatusCode != HttpStatusCode.NotModified;
            if (checkContentLength && response.Content.Headers.ContentLength > options.MaxResponseBytes)
            {
                throw new BridgeHttpException(502, "upstream_too_large", "The upstream representation exceeds its byte budget.");
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
            {
                if (s_responseHeaders.Contains(header.Key) || header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase))
                {
                    if (document && method != "OPTIONS" &&
                        (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified) &&
                        header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase) && header.Value.Count != 1)
                    {
                        throw new BridgeHttpException(502, "invalid_document_header", "An upstream metadata header has multiple field values.");
                    }
                    if (!headers.TryAdd(header.Key, string.Join(", ", header.Value)))
                    {
                        throw new BridgeHttpException(502, "duplicate_header", "Upstream protocol headers are ambiguous.");
                    }
                }
            }
            BridgeApplication.ValidateResponseHeaders(headers, options.MaxHeaderBytes);
            ValidateNavigation(headers, policy, mount.UpstreamRoot, uri);
            BridgeApplication.ValidateResponseHeaders(headers, options.MaxHeaderBytes);
            if (response.StatusCode == HttpStatusCode.Created && !headers.ContainsKey("Location"))
            {
                throw new BridgeHttpException(502, "incomplete_response", "A created response requires its authoritative Location.");
            }
            var validateRepresentation = method != "OPTIONS" &&
                (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotModified);
            if (validateRepresentation && document)
            {
                ValidateDocumentHeaders(headers, resource!, path, options.MaxHeaderBytes);
            }

            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            byte[] bytes;
            try
            {
                bytes = await BridgeApplication.ReadBoundedAsync(stream, options.MaxResponseBytes, token).ConfigureAwait(false);
            }
            catch (BridgeHttpException exception) when (exception.Code == "too_large")
            {
                throw new BridgeHttpException(502, "upstream_too_large",
                    "The upstream representation exceeds its byte budget.", exception);
            }
            if (checkContentLength && response.Content.Headers.ContentLength is { } length && bytes.LongLength != length)
            {
                throw new BridgeHttpException(502, "incomplete_response", "The upstream response body is incomplete.");
            }
            if (validateRepresentation && !document && response.IsSuccessStatusCode &&
                response.StatusCode != HttpStatusCode.NoContent && method != "HEAD")
            {
                try
                {
                    ValidateMetadataBody(bytes, mount.Model, path, options.MaxResponseBytes, policy, mount.UpstreamRoot, uri, token);
                }
                catch (RegistryException exception)
                {
                    throw new BridgeHttpException(502, "invalid_representation",
                        "The upstream metadata representation does not satisfy the mounted Registry model.", exception);
                }
            }
            if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified && bytes.Length != 0)
            {
                throw new BridgeHttpException(502, "unexpected_body", "The upstream status forbids a response body.");
            }
            return new BridgeResponse((int)response.StatusCode, bytes, headers);
        }
        catch (Exception exception) when (mutation && dispatched &&
            exception is HttpRequestException or IOException or OperationCanceledException or FormatException or BridgeHttpException)
        {
            throw new BridgeMutationUnknownException(exception);
        }
    }

    private static void ValidateQuery(string rawQuery, int maximum)
    {
        if (rawQuery.Length > maximum || rawQuery.Any(value => value is <= ' ' or > '~' or '#' or '\\'))
        {
            throw new BridgeHttpException(400, "invalid_query", "The raw query is malformed or exceeds its budget.");
        }
        if (rawQuery.Length == 0) { return; }
        if (rawQuery[0] != '?') { throw new BridgeHttpException(400, "invalid_query", "A raw query must retain its delimiter."); }
        var parameters = rawQuery[1..].Split('&');
        if (parameters.Length > 64) { throw new BridgeHttpException(413, "too_large", "Too many query parameters."); }
        foreach (var parameter in parameters)
        {
            for (var index = 0; index < parameter.Length; index++)
            {
                if (parameter[index] == '%' && (index + 2 >= parameter.Length ||
                    !Uri.IsHexDigit(parameter[index + 1]) || !Uri.IsHexDigit(parameter[index + 2])))
                {
                    throw new BridgeHttpException(400, "invalid_query", "A query escape is incomplete.");
                }
            }
            var equals = parameter.IndexOf('=');
            var key = Uri.UnescapeDataString(equals < 0 ? parameter : parameter[..equals]);
            if (!s_flags.Contains(key))
            {
                throw new BridgeHttpException(501, "unsupported_query", "The mount forwards only the declared core query parameters, not native views.");
            }
        }
    }

    private static void ValidateMetadataHeaders(IHeaderDictionary headers, RegistryResourceDefinition? resource,
        bool document, int maximum)
    {
        var members = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var topLevel = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, HeaderShape>? conditional = null;
        foreach (var header in headers.Where(header => header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase)))
        {
            if (!document || resource is null)
            {
                throw new BridgeHttpException(400, "extra_xregistry_header", "Metadata headers require a Document mutation.");
            }
            var suffix = header.Key[10..];
            var dot = suffix.IndexOf('.');
            var name = (dot < 0 ? suffix : suffix[..dot]).ToLowerInvariant();
            if (name == resource.Singular || name == resource.Singular + "base64" || name == "contenttype")
            {
                throw new BridgeHttpException(400, "extra_xregistry_header", "This attribute is not an xRegistry request header.");
            }
            if (header.Value.Count != 1 || !header.Key.All(BridgeApplication.IsToken))
            {
                throw HeaderError(header.Key, "the metadata header is ambiguous");
            }

            HeaderShape candidates;
            if (resource.Attributes.TryGetValue(name, out var definition) ||
                resource.ResourceAttributes.TryGetValue(name, out definition))
            {
                candidates = Shape(definition);
            }
            else
            {
                conditional ??= ConditionalDefinitions(resource);
                candidates = conditional.GetValueOrDefault(name) | conditional.GetValueOrDefault("*");
                if (resource.Attributes.TryGetValue("*", out var wildcard)) { candidates |= Shape(wildcard); }
                if (resource.ResourceAttributes.TryGetValue("*", out wildcard)) { candidates |= Shape(wildcard); }
                if (candidates == HeaderShape.None)
                {
                    throw HeaderError(header.Key, "the metadata header is unknown");
                }
            }

            string value;
            try { value = RegistryHeaderEncoding.Decode(header.Value[0] ?? "", maximum); }
            catch (FormatException) { throw HeaderError(header.Key, "the metadata header has invalid encoding"); }
            if (dot >= 0)
            {
                if (suffix.Length == dot + 1 || (candidates & HeaderShape.ScalarMap) == 0)
                {
                    throw HeaderError(header.Key, "a member header requires a scalar-valued modeled map");
                }

                string key;
                try { key = RegistryHeaderMetadata.DecodeMapKey(suffix[(dot + 1)..]); }
                catch (FormatException) { throw HeaderError(header.Key, "the map member header name is invalid"); }
                if (!members.TryGetValue(name, out var keys))
                {
                    keys = new HashSet<string>(StringComparer.Ordinal);
                    members.Add(name, keys);
                }
                if (topLevel.Contains(name) || !keys.Add(key))
                {
                    throw HeaderError(header.Key, "map member headers are duplicated or mixed with a map deletion");
                }
            }
            else
            {
                if (members.ContainsKey(name) ||
                    (candidates & HeaderShape.NonMap) == 0 && value != "null")
                {
                    throw HeaderError(header.Key, "a map header must request deletion without member headers");
                }

                topLevel.Add(name);
            }
        }
    }

    private static BridgeHttpException HeaderError(string header, string detail) =>
        new(400, "header_error", detail) { HeaderName = header };

    [Flags]
    private enum HeaderShape
    {
        None = 0,
        Map = 1,
        ScalarMap = 2,
        NonMap = 4
    }

    private static HeaderShape Shape(RegistryAttributeDefinition definition)
    {
        if (definition.Type != RegistryValueType.Map) { return HeaderShape.NonMap; }
        return definition.Item is { Type: not (RegistryValueType.Object or RegistryValueType.Array or RegistryValueType.Map or RegistryValueType.Binary) }
            ? HeaderShape.Map | HeaderShape.ScalarMap : HeaderShape.Map;
    }

    private static Dictionary<string, HeaderShape> ConditionalDefinitions(RegistryResourceDefinition resource)
    {
        var found = new Dictionary<string, HeaderShape>(StringComparer.Ordinal);
        var pending = new Stack<RegistryAttributeDefinition>(resource.Attributes.Values.Concat(resource.ResourceAttributes.Values));
        var seen = new HashSet<RegistryAttributeDefinition>(ReferenceEqualityComparer.Instance);
        while (pending.TryPop(out var definition))
        {
            if (!seen.Add(definition))
            {
                continue;
            }
            foreach (var sibling in definition.IfValues.Values.SelectMany(static branch => branch.Values))
            {
                found[sibling.Name] = found.GetValueOrDefault(sibling.Name) | Shape(sibling);
                pending.Push(sibling);
            }
        }
        return found;
    }

    private static void CheckUri(RegistryHttpConnectionPolicy policy, Uri root, Uri value)
    {
        var prefix = root.AbsolutePath.TrimEnd('/');
        if (!policy.IsOriginAllowed(value) || value.Fragment.Length != 0 ||
            !(value.AbsolutePath == prefix || value.AbsolutePath.StartsWith(prefix + "/", StringComparison.Ordinal)))
        {
            throw new BridgeHttpException(502, "upstream_root_escape", "An upstream navigation target escaped its explicitly authorized Registry root.");
        }
    }

    private static void ValidateNavigation(Dictionary<string, string> headers, RegistryHttpConnectionPolicy policy, Uri root, Uri request)
    {
        foreach (var name in new[] { "Location", "Content-Location" })
        {
            if (headers.TryGetValue(name, out var text))
            {
                var location = ResolveReference(request, text);
                CheckUri(policy, root, location);
                headers[name] = location.OriginalString;
            }
        }
        if (headers.TryGetValue("Link", out var links))
        {
            var prepared = new List<string>();
            foreach (var link in RegistryHttpLink.Parse([links]))
            {
                if (link.Parameters.ContainsKey("anchor"))
                {
                    throw new BridgeHttpException(502, "invalid_link", "An upstream navigation link has an unsupported context.");
                }
                var target = ResolveReference(request, link.Reference);
                if (link.HasRelation("next") || link.HasRelation("prev") || link.HasRelation("first") ||
                    link.HasRelation("last") || link.HasRelation("xregistry-root"))
                {
                    CheckUri(policy, root, target);
                }
                var serialized = new StringBuilder("<").Append(target.OriginalString).Append('>');
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var parameter in link.ParameterEntries)
                {
                    if (s_singleLinkParameters.Contains(parameter.Key) && !seen.Add(parameter.Key))
                    {
                        continue;
                    }
                    serialized.Append(';').Append(parameter.Key);
                    if (parameter.Value is { } value)
                    {
                        serialized.Append("=\"").Append(value.Replace("\\", "\\\\", StringComparison.Ordinal)
                            .Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
                    }
                }
                prepared.Add(serialized.ToString());
            }
            headers["Link"] = string.Join(", ", prepared);
        }
    }

    private static Uri ResolveReference(Uri context, string reference)
    {
        if (reference.Any(character => character is <= ' ' or > '~') ||
            !Uri.TryCreate(new Uri(context.OriginalString), reference, out var resolved) || resolved.UserInfo.Length != 0 ||
            reference.Contains('\\', StringComparison.Ordinal) || resolved.Fragment.Length != 0)
        {
            throw new BridgeHttpException(502, "invalid_link", "An upstream URI reference is malformed.");
        }
        var queryAt = reference.IndexOf('?');
        var query = queryAt < 0 ? resolved.Query : reference[queryAt..];
        return new Uri(resolved.GetLeftPart(UriPartial.Path) + query,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
    }

    private static void ValidateDocumentHeaders(Dictionary<string, string> headers, RegistryResourceDefinition resource,
        RegistryPath path, int maximum)
    {
        var members = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers.Where(header => header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase)))
        {
            var name = header.Key[10..];
            if (name.Equals(resource.Singular, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(resource.Singular + "base64", StringComparison.OrdinalIgnoreCase))
            {
                throw new BridgeHttpException(502, "invalid_document_header", "The upstream serialized Document bytes into a forbidden header.");
            }
            var dot = name.IndexOf('.');
            if (dot >= 0)
            {
                string key;
                try { key = RegistryHeaderMetadata.DecodeMapKey(name[(dot + 1)..]); }
                catch (FormatException) { throw new BridgeHttpException(502, "invalid_document_header", "An upstream map member header name is invalid."); }
                var attribute = name[..dot];
                if (!members.TryGetValue(attribute, out var keys))
                {
                    keys = new HashSet<string>(StringComparer.Ordinal);
                    members.Add(attribute, keys);
                }
                if (!keys.Add(key))
                {
                    throw new BridgeHttpException(502, "invalid_document_header", "Upstream map member header names are ambiguous.");
                }
            }
            string value;
            try { value = RegistryHeaderEncoding.Decode(header.Value, maximum); }
            catch (FormatException) { throw new BridgeHttpException(502, "invalid_document_header", "An upstream metadata header has invalid encoding."); }
            if ((name.Equals(resource.Singular + "id", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("versionid", StringComparison.OrdinalIgnoreCase)) && !RegistryId.IsValid(value))
            {
                throw new BridgeHttpException(502, "inconsistent_response", "The upstream returned an invalid entity identity header.");
            }
            if (name.Equals(resource.Singular + "id", StringComparison.OrdinalIgnoreCase) && value != path.ResourceId?.Value ||
                path.VersionId is not null && name.Equals("versionid", StringComparison.OrdinalIgnoreCase) && value != path.VersionId.Value)
            {
                throw new BridgeHttpException(502, "inconsistent_response", "The authoritative response names a different entity.");
            }
        }
    }

    private static void ValidateMetadataBody(byte[] bytes, RegistryModel model, RegistryPath path, int maximum,
        RegistryHttpConnectionPolicy policy, Uri root, Uri request, CancellationToken token)
    {
        var json = RegistryJson.Parse(bytes, new RegistryJsonLimits { MaxBytes = maximum });
        if (json.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new BridgeHttpException(502, "invalid_representation", "The upstream metadata representation is not an object.");
        }
        if (path.Kind is RegistryPathKind.Model or RegistryPathKind.ModelSource or RegistryPathKind.Capabilities or
            RegistryPathKind.CapabilitiesOffered or RegistryPathKind.Export or RegistryPathKind.Discovery)
        {
            return;
        }
        var resource = BridgeApplication.CheckModel(model, path);
        var collection = path.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection;
        if (collection)
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in json.RootElement.EnumerateObject())
            {
                RegistryId.Parse(entry.Name);
                if (!ids.Add(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object)
                {
                    throw new BridgeHttpException(502, "invalid_representation", "The upstream collection representation has ambiguous members.");
                }
                ValidateMetadataBody(System.Text.Encoding.UTF8.GetBytes(entry.Value.GetRawText()), model,
                    RegistryPath.Parse(path.PathWithoutView + "/" + Uri.EscapeDataString(entry.Name) + path.ViewSuffix),
                    maximum, policy, root, request, token);
            }
            return;
        }
        IReadOnlyDictionary<string, RegistryAttributeDefinition> definitions = path.Kind switch
        {
            RegistryPathKind.Registry => model.Attributes,
            RegistryPathKind.Group => model.Groups[path.GroupType!].Attributes,
            RegistryPathKind.Meta => resource!.MetaAttributes,
            RegistryPathKind.Version => resource!.Attributes,
            _ => ResourceDefinitions(resource!)
        };
        var validated = RegistryMetadataValidator.Validate(json, definitions,
            new RegistryMetadataValidationOptions { Model = model, Limits = new RegistryJsonLimits { MaxBytes = maximum } }, token);
        if (validated.Obligations.Count != 0)
        {
            throw new BridgeHttpException(502, "unsupported_obligation", "The mount cannot waive a state-dependent representation obligation.");
        }
        if (!json.RootElement.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String ||
            !SameEntityXid(xid.GetString()!, path) ||
            path.Kind == RegistryPathKind.Group &&
                json.RootElement.GetProperty(model.Groups[path.GroupType!].Singular + "id").GetString() != path.GroupId!.Value ||
            path.ResourceId is not null && json.RootElement.GetProperty(resource!.Singular + "id").GetString() != path.ResourceId.Value ||
            path.VersionId is not null && json.RootElement.GetProperty("versionid").GetString() != path.VersionId.Value)
        {
            throw new BridgeHttpException(502, "inconsistent_response", "The upstream metadata names another entity.");
        }
        var navigation = new HashSet<string>(StringComparer.Ordinal) { "self", "shortself", "metaurl", "defaultversionurl" };
        var collections = path.Kind switch
        {
            RegistryPathKind.Registry => model.Groups.Keys,
            RegistryPathKind.Group => model.Groups[path.GroupType!].Resources.Keys,
            RegistryPathKind.Resource => ["versions"],
            _ => Enumerable.Empty<string>()
        };
        foreach (var name in collections) { navigation.Add(name + "url"); }
        foreach (var name in navigation)
        {
            if (!json.RootElement.TryGetProperty(name, out var value)) { continue; }
            var link = value.GetString() ?? throw new BridgeHttpException(502, "invalid_link", "A modeled navigation link is not a string.");
            if (link.StartsWith('#')) { continue; }
            if (!Uri.TryCreate(new Uri(request.OriginalString), link, out var target))
            {
                throw new BridgeHttpException(502, "invalid_link", "A modeled navigation link is malformed.");
            }
            CheckUri(policy, root, target);
        }
    }

    private static bool SameEntityXid(string xid, RegistryPath expected)
    {
        RegistryPath actual;
        try { actual = RegistryPath.Parse(xid); }
        catch (RegistryException)
        {
            throw new BridgeHttpException(502, "inconsistent_response", "The upstream metadata contains a malformed XID.");
        }
        return !actual.HasView && actual.Kind == expected.Kind &&
            actual.GroupType == expected.GroupType && actual.GroupId?.Value == expected.GroupId?.Value &&
            actual.ResourceType == expected.ResourceType && actual.ResourceId?.Value == expected.ResourceId?.Value &&
            actual.VersionId?.Value == expected.VersionId?.Value;
    }

    private static Dictionary<string, RegistryAttributeDefinition> ResourceDefinitions(RegistryResourceDefinition resource)
    {
        var result = new Dictionary<string, RegistryAttributeDefinition>(resource.Attributes, StringComparer.Ordinal);
        foreach (var item in resource.ResourceAttributes) { result[item.Key] = item.Value; }
        return result;
    }

    private sealed class SingleDispatchContent(byte[] bytes) : HttpContent
    {
        private int _serialized;
        protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => WriteAsync(stream, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => WriteAsync(stream, cancellationToken);
        private Task WriteAsync(Stream stream, CancellationToken token)
        {
            if (Interlocked.Exchange(ref _serialized, 1) != 0) { throw new InvalidOperationException("A mutation body cannot be replayed."); }
            return stream.WriteAsync(bytes, token).AsTask();
        }
    }
}

internal sealed class BridgeMutationUnknownException(Exception inner)
    : Exception("The mutation outcome is UNKNOWN after dispatch. No retry, rollback or compensation was attempted.", inner);
