// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using XRegistry.Http;
using XRegistry.Models;
using XRegistry.Server;
using HttpEntityTag = Microsoft.Net.Http.Headers.EntityTagHeaderValue;

namespace XRegistry.AspNetCore;

internal sealed class PreparedResponse(int statusCode, Dictionary<string, string> headers, byte[] body)
{
    internal const string TransactionHeader = "xRegistry-txid";

    internal int StatusCode => statusCode;
    internal ReadOnlyMemory<byte> Body => body;
    internal string? ContentType => headers.GetValueOrDefault("Content-Type");
    internal bool AdvertisesPublicationContext { get; private init; }
    internal string? TransactionId { get; private init; }

    internal void TrySetResponseTransactionId(string id, int maxHeaderBytes)
    {
        if (TransactionId is null && !headers.ContainsKey(TransactionHeader) &&
            ValidateHeaders(headers, maxHeaderBytes) + TransactionHeader.Length + id.Length + 4 <= maxHeaderBytes)
        {
            headers.Add(TransactionHeader, id);
        }
    }

    internal static async ValueTask<PreparedResponse> CreateAsync(RegistryResult result, IRegistryHostBackend engine,
        Uri publicRoot, RegistryAction action, CancellationToken cancellationToken, Uri? publicationContextUri = null, bool documentView = false,
        bool restrictDocumentWrites = false, DescriptorBundleNegotiation? descriptor = null,
        bool descriptorAliasRead = false, HttpRequest? documentValidatorRequest = null)
    {
        var headers = RootHeaders(publicRoot);
        var status = result.Kind switch
        {
            RegistryResultKind.Success => StatusCodes.Status200OK,
            RegistryResultKind.Created => StatusCodes.Status201Created,
            // Retention can remove the written Version before it acquires a response representation.
            RegistryResultKind.NoContent when result.Path.Kind == RegistryPathKind.Version &&
                action is RegistryAction.Replace or RegistryAction.Patch or RegistryAction.Post => StatusCodes.Status200OK,
            RegistryResultKind.NoContent => StatusCodes.Status204NoContent,
            RegistryResultKind.SeeOther => StatusCodes.Status303SeeOther,
            _ => throw new InvalidOperationException("The engine returned an unknown result kind.")
        };
        var descriptorRead = descriptor is not null && DescriptorBundle.AppliesTo(result);
        if (descriptor?.DirectPin is not null && !descriptorRead)
        {
            throw MissingDescriptorBundle(result.Path.EscapedPath);
        }
        if (descriptor is { Authorize: not null } && result.NestedDescriptors.Count != 0)
        {
            headers["Cache-Control"] = "private, no-store";
            var root = result.Metadata!.RootElement;
            foreach (var nested in result.NestedDescriptors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var entity = root;
                foreach (var token in nested.Pointer[1..].Split('/'))
                {
                    if (entity.ValueKind != JsonValueKind.Object || !entity.TryGetProperty(
                        token.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal), out var child))
                    {
                        throw new InvalidOperationException("The selected Descriptor metadata is missing from the response.");
                    }
                    entity = child;
                }
                var candidate = RegistryJson.FromElement(entity, engine.Limits.Json with { MaxBytes = engine.Limits.MaxResponseBytes });
                await DescriptorBundle.CheckDisclosureAsync(descriptor, nested.Path, candidate, isBundle: false,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        byte[] body = [];
        if (result.IsDocument)
        {
            HeaderMetadata.Encode(result, headers, engine.Limits.MaxHeaderBytes);
            if (result.ResourceDefinition?.HasDocument == true && headers.TryGetValue("xRegistry-self", out var self))
            {
                headers["xRegistry-detailsurl"] = self + "$details";
            }
            headers["Content-Disposition"] = new ContentDispositionHeaderValue("attachment")
            {
                FileName = result.Path.ResourceId!.Value
            }.ToString();
            if (result.Document is { } document)
            {
                if (result.ResourceDefinition is { Singular: "thingdescription" or "thingmodel" } definition &&
                    definition.Annotations.ModelCompatibleWith == RegistryDomainRules.WotModelUri)
                {
                    var mediaType = definition.Singular == "thingdescription" ? "application/td+json" : "application/tm+json";
                    if (!MediaTypeHeaderValue.TryParse(headers.GetValueOrDefault("Content-Type"), out var suppliedType) ||
                        !string.Equals(suppliedType.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
                    {
                        headers["Content-Type"] = mediaType;
                    }
                    headers["X-Content-Type-Options"] = "nosniff";
                }

                if (document.Length > engine.Limits.MaxResponseBytes)
                {
                    throw RegistryEndpointRouteBuilderExtensions.Error("too_large", result.Path.EscapedPath, "The response Document exceeds its byte budget.");
                }

                body = new byte[document.Length];
                using var input = document.OpenRead();
                await input.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
                if (result.WotRevisions is [var revision] && result.DocumentVersion?.ToXid() == revision.VersionXid)
                {
                    var digest = Convert.FromHexString(revision.DocumentDigest["sha256:".Length..]);
                    headers["Content-Digest"] = "sha-256=:" + Convert.ToBase64String(digest) + ":";
                }
                if (documentValidatorRequest is not null && status == StatusCodes.Status200OK)
                {
                    ApplyDocumentValidator(documentValidatorRequest, result.Path, headers, body, cancellationToken);
                }
            }
        }
        else if (result.Metadata is { } metadata)
        {
            if (result.PrunedMetadata is { } pruned)
            {
                foreach (var member in pruned.RootElement.EnumerateObject())
                {
                    var text = member.Value.ValueKind == JsonValueKind.String ? member.Value.GetString()! : member.Value.GetRawText();
                    if (!RegistryHeaderEncoding.TryEncode(text, engine.Limits.MaxHeaderBytes, out var encoded))
                    {
                        throw RegistryEndpointRouteBuilderExtensions.Error("too_large", result.Path.EscapedPath,
                            "A pruned attribute exceeds the response header byte budget.");
                    }
                    headers.Add("xRegistry-" + member.Name, encoded);
                }
            }
            headers["Content-Type"] = "application/json; charset=utf-8";
            if (descriptorAliasRead) { headers["Cache-Control"] = "private, no-store"; }
            if (descriptor is { Authorize: not null } && !descriptorRead && DescriptorBundle.IsDescriptorMetadata(result))
            {
                await DescriptorBundle.CheckDisclosureAsync(descriptor, result.Path, metadata, isBundle: false,
                    cancellationToken).ConfigureAwait(false);
                headers["Cache-Control"] = "private, no-store";
            }
            if (descriptor is not null && descriptorRead)
            {
                var direct = descriptor.DirectPin is not null;
                var url = descriptor.AdvertiseDirect
                    ? DescriptorBundle.DirectUrl(metadata.RootElement, result.Path, publicRoot, engine.Limits, descriptor.DirectPin)
                    : null;
                if (direct && url is null)
                {
                    throw MissingDescriptorBundle(result.Path.EscapedPath);
                }
                var reader = descriptor.Reader;
                if (!direct && reader is not null) { headers["Vary"] = "Accept"; }
                var conditions = descriptor.Request.GetTypedHeaders();
                var bundle = reader is not null && (direct || DescriptorBundle.SelectBundle(conditions.Accept, result.Path.EscapedPath));
                if (descriptor.Authorize is not null) { headers["Cache-Control"] = "private, no-store"; }
                await DescriptorBundle.CheckDisclosureAsync(descriptor, result.Path, metadata, bundle, cancellationToken)
                    .ConfigureAwait(false);
                if (bundle && reader is not null)
                {
                    headers["Content-Type"] = direct ? "application/json" : DescriptorBundle.MediaType;
                    headers["Cache-Control"] = "private, no-store";
                    var assembled = await DescriptorBundle.AssembleAsync(metadata.RootElement, descriptor.Caller,
                        result.Path.EscapedPath, engine.Limits, reader, url, cancellationToken).ConfigureAwait(false);
                    await DescriptorBundle.CheckDisclosureAsync(descriptor, result.Path, metadata, bundle, cancellationToken, assembled)
                        .ConfigureAwait(false);
                    body = Encode(assembled.RootElement.GetRawText(), engine.Limits.MaxResponseBytes);
                }
                else
                {
                    body = url is null ? Encode(metadata.RootElement.GetRawText(), engine.Limits.MaxResponseBytes) :
                        DescriptorBundle.Advertise(metadata.RootElement, url, engine.Limits);
                }
                if (reader is not null)
                {
                    var tag = DescriptorBundle.RepresentationTag(body, bundle, direct);
                    headers["ETag"] = tag.ToString();
                    if (conditions.IfMatch.Count > 0 && !conditions.IfMatch.Any(candidate =>
                        candidate.Tag.Value == "*" || tag.Compare(candidate, useStrongComparison: true)))
                    {
                        throw RegistryEndpointRouteBuilderExtensions.Error("descriptor_precondition_failed",
                            result.Path.EscapedPath, "The selected Descriptor representation does not match the precondition.");
                    }
                    if (conditions.IfNoneMatch.Any(candidate =>
                        candidate.Tag.Value == "*" || tag.Compare(candidate, useStrongComparison: false)))
                    {
                        status = StatusCodes.Status304NotModified;
                        body = [];
                        headers.Remove("Content-Type");
                    }
                }

            }
            else
            {
                body = Encode(metadata.RootElement.GetRawText(), engine.Limits.MaxResponseBytes);
            }
        }

        if (result.Location is not null)
        {
            headers["Location"] = result.AuthoredDocumentRedirect ?? result.Location.AbsoluteUri;
        }

        if (result.ContentLocation is not null)
        {
            headers["Content-Location"] = result.ContentLocation.AbsoluteUri;
        }

        if (result.CorrelationId is not null)
        {
            const string name = TransactionHeader;
            string value;
            bool fits;
            try
            {
                fits = RegistryHeaderEncoding.TryEncode(result.CorrelationId, engine.Limits.MaxHeaderBytes, out value);
            }
            catch (FormatException)
            {
                throw RegistryEndpointRouteBuilderExtensions.Error("header_error", result.Path.EscapedPath,
                    "The response correlation ID contains invalid Unicode.", ("name", name));
            }

            if (!fits)
            {
                throw RegistryEndpointRouteBuilderExtensions.Error("too_large", "", "The prepared response headers exceed their byte budget.");
            }

            headers[name] = value;
        }

        if (result.Page is { } page)
        {
            var count = page.TotalCount.ToString(CultureInfo.InvariantCulture);
            headers["xRegistry-count"] = count;
            headers["Cache-Control"] = "private, no-store";
            foreach (var link in page.Links)
            {
                if (!link.Target.IsAbsoluteUri && (link.Target.OriginalString.Length != 0 ||
                    !string.Equals(link.Relation, "self", StringComparison.Ordinal)))
                {
                    throw RegistryEndpointRouteBuilderExtensions.Error("header_error", result.Path.EscapedPath,
                        "A relative pagination target must be the empty self reference.");
                }

                var target = link.Target.IsAbsoluteUri ? link.Target.AbsoluteUri : link.Target.OriginalString;
                headers["Link"] += ", <" + target + ">;rel=" + link.Relation + ";count=" + count;
                if (link.Offset is { } offset)
                {
                    headers["Link"] += ";offset=" + offset.ToString(CultureInfo.InvariantCulture);
                }

                if (link.Limit is { } limit)
                {
                    headers["Link"] += ";limit=" + limit.ToString(CultureInfo.InvariantCulture);
                }
            }

            if (page.ExpiresAt is { } expires)
            {
                headers["Expires"] = expires.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
            }
        }

        var advertiseContext = publicationContextUri is not null && status == StatusCodes.Status200OK &&
            !result.IsDocument && result.Metadata is not null && result.Path.EscapedPath == "/";
        if (advertiseContext)
        {
            headers["Link"] += ", <" + publicationContextUri!.AbsoluteUri + ">;rel=\"" +
                PublicationEndpointRouteBuilderExtensions.ContextRelation + "\"";
        }

        if (result.AllowedActions.Count != 0)
        {
            var actions = result.AllowedActions.Where(action => !documentView ||
                RegistryEndpointRouteBuilderExtensions.SupportsDocumentAction(action, restrictDocumentWrites));
            var allow = string.Join(", ", actions.Select(RegistryEndpointRouteBuilderExtensions.Method));
            if (allow.Length != 0)
            {
                headers["Allow"] = allow;
                headers["Access-Control-Allow-Methods"] = allow;
            }
        }

        ValidateHeaders(headers, engine.Limits.MaxHeaderBytes);
        cancellationToken.ThrowIfCancellationRequested();
        return new(status, headers, body)
        {
            TransactionId = result.CorrelationId,
            AdvertisesPublicationContext = advertiseContext
        };
    }

    private static void ApplyDocumentValidator(HttpRequest request, RegistryPath path, Dictionary<string, string> headers,
        byte[] body, CancellationToken token)
    {
        IList<HttpEntityTag>? conditions = null;
        if (request.Headers.TryGetValue("If-Match", out var fields))
        {
            var supplied = fields.OfType<string>().ToArray();
            if (supplied.Length != fields.Count ||
                !HttpEntityTag.TryParseStrictList(supplied, out conditions) || conditions.Count == 0 ||
                conditions.Count > 1 && conditions.Any(candidate => candidate.Tag.Value == "*"))
            {
                throw RegistryEndpointRouteBuilderExtensions.Error("header_error", path.EscapedPath,
                    "The Document If-Match header is invalid.", ("name", "If-Match"));
            }
        }

        token.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(path.EscapedPath + "\0" + headers.GetValueOrDefault("Content-Type") + "\0"));
        hash.AppendData(body);
        var tag = new HttpEntityTag("\"sha256-" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() + "\"");
        token.ThrowIfCancellationRequested();
        if (conditions is not null && !conditions.Any(candidate =>
                candidate.Tag.Value == "*" || tag.Compare(candidate, useStrongComparison: true)))
        {
            throw RegistryEndpointRouteBuilderExtensions.Error("document_precondition_failed", path.EscapedPath,
                "The selected raw Document does not match the precondition.");
        }
        headers["ETag"] = tag.ToString();
        headers["Cache-Control"] = "private, no-store, no-transform";
    }

    private static RegistryException MissingDescriptorBundle(string path) =>
        RegistryEndpointRouteBuilderExtensions.Error("not_found", path, "The selected Descriptor bundle is unavailable.");

    internal static PreparedResponse Problem(RegistryDiagnostic diagnostic, Uri root, int maximum, RegistryRouteDescription? route,
        IReadOnlyDictionary<string, string>? arguments, string method, string requestPath, string? transactionId = null,
        string? interactionId = null)
    {
        var code = diagnostic.Code switch
        {
            "invalid_json" or "invalid_utf8" or "invalid_unicode" or "duplicate_member" => "parsing_data",
            "byte_limit" or "node_limit" or "depth_limit" or "number_limit" or "event_limit" => "too_large",
            "malformed_path" => "bad_request",
            "version-mismatch" => "mismatched_id",
            "invalid-version" or "invalid-line" or "invalid-floor" or "inconsistent-publication" or
                "version-exhausted" => "invalid_attribute",
            _ => diagnostic.Code
        };
        if (!ProblemDisclosure.ValidCode(code))
        {
            code = "server_error";
        }

        var definition = ProblemCatalog.Find(code);
        var status = definition?.Status ?? (code switch
        {
            "not_found" or "api_not_found" => StatusCodes.Status404NotFound,
            "cursor_expired" => StatusCodes.Status410Gone,
            "action_not_supported" or "view_required" => StatusCodes.Status405MethodNotAllowed,
            "unauthorized" => StatusCodes.Status401Unauthorized,
            "forbidden" => StatusCodes.Status403Forbidden,
            "not_acceptable" => StatusCodes.Status406NotAcceptable,
            "descriptor_precondition_failed" or "document_precondition_failed" => StatusCodes.Status412PreconditionFailed,
            "descriptor_bundle_unavailable" => StatusCodes.Status502BadGateway,
            "request_timeout" => StatusCodes.Status408RequestTimeout,
            "request_too_large" => StatusCodes.Status413PayloadTooLarge,
            "request_headers_too_large" => StatusCodes.Status431RequestHeaderFieldsTooLarge,
            "request_target_too_large" => StatusCodes.Status414UriTooLong,
            "operation_limit" => StatusCodes.Status422UnprocessableEntity,
            "server_busy" or "commit_outcome_unknown" => StatusCodes.Status503ServiceUnavailable,
            "server_error" or "commit_cleanup_failed" or "conflict_cleanup_failed" => StatusCodes.Status500InternalServerError,
            "query_source_incomplete" or "invalid_query_source" or "error_contract" => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest
        });
        var type = definition?.Type(code) ?? "urn:xregistry-dotnet:problem:" + code;
        var subject = string.IsNullOrEmpty(diagnostic.Path) ? route?.Path.EscapedPath ?? requestPath : diagnostic.Path;
        if (definition?.UsesRequestPath == true)
        {
            subject = requestPath;
        }
        if (code.StartsWith("capability_", StringComparison.Ordinal))
        {
            subject = "/capabilities";
        }

        if (code.StartsWith("model_", StringComparison.Ordinal))
        {
            subject = "/model";
        }
        if (definition is null && !KnownExtension(code))
        {
            subject = requestPath;
        }
        subject = ProblemDisclosure.Subject(code, subject, requestPath, root);

        var substitutions = arguments is null ? new Dictionary<string, string>(StringComparer.Ordinal) :
            new Dictionary<string, string>(arguments, StringComparer.Ordinal);
        if (code == "action_not_supported")
        {
            substitutions["action"] = method;
        }

        var required = definition is null ? [] : ProblemCatalog.ArgumentNames(definition);
        if (required.Contains("error_detail", StringComparer.Ordinal))
        {
            substitutions.TryAdd("error_detail", diagnostic.Message);
        }

        var used = substitutions.Where(pair => required.Contains(pair.Key, StringComparer.Ordinal))
            .ToDictionary(static pair => pair.Key, static pair => pair.Key == "error_detail" ?
                ProblemDisclosure.Detail(pair.Value) : ProblemDisclosure.Argument(pair.Value), StringComparer.Ordinal);
        var detail = ProblemDisclosure.Detail(diagnostic.Message);
        var title = definition is null ? ExtensionTitle(code, subject) : ProblemCatalog.Format(definition, subject, used);
        var headers = RootHeaders(root);
        if (code is "not_acceptable" or "descriptor_precondition_failed")
        {
            headers["Vary"] = "Accept";
        }
        if ((transactionId ?? interactionId) is { } responseId)
        {
            headers[TransactionHeader] = RegistryHeaderEncoding.Encode(responseId);
        }
        headers["Content-Type"] = "application/json; charset=utf-8";
        if (status == StatusCodes.Status405MethodNotAllowed && route is not null)
        {
            headers["Allow"] = string.Join(", ", route.AllowedActions.Select(RegistryEndpointRouteBuilderExtensions.Method));
        }

        var body = EncodeProblem(transactionId ?? interactionId);
        if (body.Length > maximum && transactionId is null && interactionId is not null)
        {
            body = EncodeProblem(null);
        }
        if (body.Length > maximum)
        {
            throw new InvalidOperationException("The configured error budget cannot represent this diagnostic.");
        }

        return new(status, headers, body);

        byte[] EncodeProblem(string? id)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteString("type", type);
                writer.WriteString("title", title);
                writer.WriteNumber("status", status);
                if (definition is not null || KnownExtension(code))
                {
                    writer.WriteString("detail", detail + ".");
                }
                writer.WriteString("subject", subject);
                writer.WriteString("source", root.AbsoluteUri.TrimEnd('/'));
                writer.WriteString("code", code);
                if (id is not null)
                {
                    writer.WriteString("txid", id);
                }

                if (used.Count != 0)
                {
                    writer.WriteStartObject("args");
                    foreach (var argument in used)
                    {
                        writer.WriteString(argument.Key, argument.Value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            return stream.ToArray();
        }
    }

    internal static PreparedResponse ErrorContractFailure(Uri root, int maximum, string? transactionId = null)
    {
        var headers = RootHeaders(root);
        if (transactionId is not null)
        {
            headers[TransactionHeader] = RegistryHeaderEncoding.Encode(transactionId);
        }
        headers["Content-Type"] = "application/json; charset=utf-8";
        var body = Encode("""
            {"type":"urn:xregistry-dotnet:problem:error_contract","title":"The registry could not safely represent the error response.","status":500,"code":"error_contract"}
            """, maximum);
        return new(StatusCodes.Status500InternalServerError, headers, body);
    }

    private static bool KnownExtension(string code) => code is "unauthorized" or "forbidden" or "request_timeout" or
        "not_acceptable" or "descriptor_precondition_failed" or "document_precondition_failed" or "descriptor_bundle_unavailable" or
        "request_too_large" or "request_headers_too_large" or "request_target_too_large" or "operation_limit" or
        "bad_cursor" or "cursor_expired" or "commit_outcome_unknown" or "commit_cleanup_failed" or "conflict_cleanup_failed" or
        "obligation_policy_required" or "document_reference_policy_required" or "invalid_query_source" or "query_source_incomplete";

    private static string ExtensionTitle(string code, string subject) => code switch
    {
        "unauthorized" => "Authentication is required for: " + subject + ".",
        "forbidden" => "The caller is not authorized for: " + subject + ".",
        "request_timeout" => "The request exceeded its permitted lifetime.",
        "request_too_large" => "The request body exceeds its permitted size.",
        "request_headers_too_large" => "The request headers exceed their permitted size.",
        "request_target_too_large" => "The request target exceeds its permitted size.",
        "operation_limit" => "The operation exceeds the host's finite processing or persistence budget.",
        "bad_cursor" => "The requested page cursor is not valid for this request.",
        "cursor_expired" => "The requested page cursor has expired.",
        "commit_outcome_unknown" => "The commit outcome is unknown; do not automatically retry this mutation.",
        "commit_cleanup_failed" => "The mutation committed, but cleanup failed; do not automatically retry this mutation.",
        "conflict_cleanup_failed" => "The mutation was not committed, but cleanup failed; do not automatically retry it.",
        "obligation_policy_required" => "The metadata requires a host validation policy.",
        "document_reference_policy_required" => "External Document references require a host authorization policy.",
        "invalid_query_source" or "query_source_incomplete" => "The query source did not provide a valid complete view.",
        _ => "The host rejected the request."
    };

    internal async Task WriteAsync(HttpContext context, bool head, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = statusCode;
        foreach (var header in headers)
        {
            if (header.Key == "Vary")
            {
                var vary = context.Response.Headers.GetCommaSeparatedValues("Vary");
                if (!vary.Contains("*", StringComparer.Ordinal) &&
                    !vary.Contains(header.Value, StringComparer.OrdinalIgnoreCase))
                {
                    context.Response.Headers.AppendCommaSeparatedValues("Vary", header.Value);
                }
            }
            else
            {
                context.Response.Headers[header.Key] = header.Value;
            }
        }

        if (statusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status304NotModified))
        {
            context.Response.ContentLength = body.Length;
        }

        if (!head && body.Length != 0)
        {
            await context.Response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, string> RootHeaders(Uri root) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Link"] = "<" + (root.AbsolutePath == "/" ? root.AbsoluteUri : root.AbsoluteUri.TrimEnd('/')) + ">;rel=xregistry-root"
    };

    private static byte[] Encode(string json, int maximum)
    {
        if (Encoding.UTF8.GetByteCount(json) > maximum)
        {
            throw RegistryEndpointRouteBuilderExtensions.Error("too_large", "", "The response metadata exceeds its byte budget.");
        }

        return Encoding.UTF8.GetBytes(json);
    }

    private static long ValidateHeaders(Dictionary<string, string> headers, int maximum)
    {
        long count = 0;
        foreach (var header in headers)
        {
            count += header.Key.Length + header.Value.Length + 4;
            var metadata = header.Key.StartsWith("xRegistry-", StringComparison.OrdinalIgnoreCase);
            if (header.Value.Any(character => character > '~' || character < ' ' && (character != '\t' || metadata)))
            {
                throw RegistryEndpointRouteBuilderExtensions.Error("header_error", "", "A response header contains unrepresentable characters.",
                    ("name", header.Key));
            }
        }

        if (count > maximum)
        {
            throw RegistryEndpointRouteBuilderExtensions.Error("too_large", "", "The prepared response headers exceed their byte budget.");
        }
        return count;
    }
}
