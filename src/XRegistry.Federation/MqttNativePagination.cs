// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XRegistry.Server;

namespace XRegistry.Federation;

internal sealed class MqttNativePagination(RegistryEngine engine, bool retainSinglePageCursor = true)
{
    // Each configured bridge owns its protection key; Core separately binds its cursor to the Registry,
    // caller, retained data and expiry.
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    internal static bool IsCollectionRead(MqttNativeRequest request) =>
        request is { Operation: "read", Surface: null, DocumentView: false } &&
        request.Target.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection;

    internal static bool IsDocumentCollectionRead(MqttNativeRequest request) =>
        IsCollectionRead(request) && request.UsesDocumentProjection;

    internal async ValueTask<byte[]> ReadAsync(MqttNativeRequest request, ClaimsPrincipal caller, string callerScope,
        MqttPublishProperties envelope, ushort replyIdentifier, uint expiry, int maxPacketBytes,
        RegistryJsonLimits limits, CancellationToken cancellationToken, Uri? nativeBroker = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentException.ThrowIfNullOrWhiteSpace(callerScope);
        if (callerScope.Length > 256 || callerScope.Any(char.IsControl))
        {
            throw new ArgumentException("Expected a bounded opaque caller scope.", nameof(callerScope));
        }
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 2);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        MqttNativeCollectionReply.RequireRead(request);
        if (!IsCollectionRead(request) || !IsDocumentCollectionRead(request) && nativeBroker is null)
        {
            throw Error("unsupported_operation", "API-view collection queries require the native metadata read routes.");
        }
        if (!caller.Identities.Any(static identity => identity.IsAuthenticated))
        {
            throw Error("policy_denied", "The Core-backed MQTT collection route requires an authenticated caller.");
        }
        if (MqttEnvelope.ValidateRequest(envelope, envelope.Topic, envelope.ContentType is null) != MqttEnvelopeDisposition.Admitted)
        {
            throw new ArgumentException("Expected an authorized MQTT request envelope.", nameof(envelope));
        }
        var maximum = MqttPublishPacket.ReplyPayloadLimit(envelope.ResponseTopic!, maxPacketBytes, limits.MaxBytes);
        if (maximum == 0)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT collection reply cannot fit in a packet.");
        }

        var (scope, initialParameters, filterGroups, inlinePaths) =
            PrepareFlags(request, envelope.Topic, callerScope, cancellationToken);
        IReadOnlyList<KeyValuePair<string, string?>> parameters = request.Page?.Cursor is { } cursor
            ? [new("cursor", Unprotect(scope, cursor))]
            : initialParameters;
        byte[]? frame = null;
        var context = new RegistryOperationContext(caller)
        {
            Base64InlineNullBytes = true,
            EncodeReadNavigation = nativeBroker is null ? null :
                path => MqttNavigationAddress.EncodeMetadataRead(nativeBroker, request.TopicBase ?? envelope.Topic, path),
            EncodeDocumentNavigation = nativeBroker is null ? null :
                path => MqttNavigationAddress.EncodeRead(nativeBroker, request.TopicBase ?? envelope.Topic, path.PathWithoutView, null, true),
            PrepareResponseAsync = (result, token) =>
            {
                var encoded = Render(scope, result, request.Page is not null, limits with { MaxBytes = maximum }, token);
                frame = MqttPublishPacket.EncodeReply(envelope, replyIdentifier, expiry, "200", encoded, maxPacketBytes);
                return ValueTask.CompletedTask;
            }
        };
        try
        {
            await engine.ExecuteAsync(new(RegistryAction.Read, request.Target)
            {
                Parameters = parameters,
                FilterGroups = request.Page?.Cursor is null ? filterGroups : [],
                InlinePaths = request.Page?.Cursor is null ? inlinePaths : [],
                RequireEnabledFlags = true,
                RequireExplicitPageLimit = true,
                RetainSinglePageCursor = retainSinglePageCursor
            }, context,
                cancellationToken).ConfigureAwait(false);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "bad_cursor" or "cursor_expired")
        {
            throw new RegistryException(new("bad_request", "/page/cursor", "The native MQTT page cursor is invalid or expired."), exception);
        }
        return frame ?? throw new InvalidOperationException("The selected collection did not prepare a reply.");
    }

    private static (byte[] Scope, IReadOnlyList<KeyValuePair<string, string?>> Parameters,
        IReadOnlyList<IReadOnlyList<string>> FilterGroups, IReadOnlyList<string> InlinePaths) PrepareFlags(
        MqttNativeRequest request, string topic, string callerScope, CancellationToken token)
    {
        var parameters = new List<KeyValuePair<string, string?>>();
        var filterGroups = new List<IReadOnlyList<string>>();
        var inlinePaths = new List<string>();
        var scope = RegistryJson.Create(writer =>
        {
            writer.WriteStartArray();
            writer.WriteStringValue(topic);
            writer.WriteStringValue(callerScope);
            writer.WriteStringValue(request.AuthoredTarget);
            writer.WriteStartObject();
            var flags = request.Flags.ValueKind == JsonValueKind.Object
                ? request.Flags.EnumerateObject().OrderBy(static flag => flag.Name, StringComparer.Ordinal)
                : Enumerable.Empty<JsonProperty>();
            foreach (var flag in flags)
            {
                token.ThrowIfCancellationRequested();
                writer.WritePropertyName(flag.Name);
                switch (flag.Name)
                {
                    case "doc" or "binary":
                        writer.WriteBooleanValue(true);
                        parameters.Add(new(flag.Name, null));
                        break;
                    case "sort" or "specversion":
                        var text = flag.Value.GetString()!;
                        writer.WriteStringValue(text);
                        parameters.Add(new(flag.Name, text));
                        break;
                    case "inline":
                        writer.WriteStartArray();
                        foreach (var value in flag.Value.EnumerateArray())
                        {
                            token.ThrowIfCancellationRequested();
                            var path = value.GetString()!;
                            writer.WriteStringValue(path);
                            inlinePaths.Add(path);
                        }
                        writer.WriteEndArray();
                        break;
                    case "filter":
                        writer.WriteStartArray();
                        foreach (var group in flag.Value.EnumerateArray())
                        {
                            writer.WriteStartArray();
                            var expressions = new List<string>();
                            foreach (var value in group.EnumerateArray())
                            {
                                token.ThrowIfCancellationRequested();
                                var expression = value.GetString()!;
                                writer.WriteStringValue(expression);
                                expressions.Add(expression);
                            }
                            writer.WriteEndArray();
                            filterGroups.Add(expressions);
                        }
                        writer.WriteEndArray();
                        break;
                    default:
                        throw Error("unsupported_operation", "The requested flag is not supported by this native MQTT collection route.");
                }
            }
            writer.WriteEndObject();
            writer.WriteEndArray();
        });
        if (request.Page?.Limit is { } limit)
        {
            parameters.Add(new("limit", limit.ToString(CultureInfo.InvariantCulture)));
        }
        return (Encoding.UTF8.GetBytes(scope.RootElement.GetRawText()), parameters.AsReadOnly(), filterGroups, inlinePaths);
    }

    private byte[] Render(byte[] scope, RegistryResult result, bool paginated, RegistryJsonLimits limits,
        CancellationToken cancellationToken)
    {
        var page = result.Page;
        if (paginated && page is null)
        {
            throw Error("unsupported_operation", "The destination does not expose native pagination for this read.");
        }
        if (!paginated && page is not null)
        {
            throw new InvalidOperationException("Core unexpectedly paginated a native MQTT collection.");
        }
        var value = result.Metadata?.RootElement ?? throw new InvalidOperationException("A Core collection requires metadata.");
        var hasMembers = value.EnumerateObject().Any();
        var json = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WritePropertyName("value");
            value.WriteTo(writer);
            writer.WriteStartArray("order");
            foreach (var member in value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteStringValue(member.Name);
            }
            writer.WriteEndArray();
            if (page is null)
            {
                writer.WriteEndObject();
                writer.WriteEndObject();
                return;
            }
            writer.WriteStartObject("page");
            writer.WriteStartArray("links");
            foreach (var link in page.Links)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!link.Target.IsAbsoluteUri && link.Relation == "self" && link.Target.OriginalString.Length == 0)
                {
                    // Core uses a relative self link when the whole result fits without a retained cursor.
                    continue;
                }
                const string cursorPrefix = "?cursor=";
                if (!link.Target.IsAbsoluteUri || !link.Target.Query.StartsWith(cursorPrefix, StringComparison.Ordinal) ||
                    !IsToken(link.Target.Query.AsSpan(cursorPrefix.Length)))
                {
                    throw new InvalidOperationException("A Core pagination link did not identify one retained cursor.");
                }
                writer.WriteStartObject();
                writer.WriteString("rel", link.Relation);
                writer.WriteString("cursor", Protect(scope, link.Target.Query[cursorPrefix.Length..]));
                writer.WriteNumber("count", page.TotalCount);
                if (hasMembers && link.Offset is { } offset) { writer.WriteNumber("offset", offset); }
                if (link.Limit is { } limit) { writer.WriteNumber("limit", limit); }
                if (page.ExpiresAt is { } expires)
                {
                    writer.WriteString("expires", expires.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
                        CultureInfo.InvariantCulture));
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }, limits);
        return Encoding.UTF8.GetBytes(json.RootElement.GetRawText());
    }

    private string Protect(byte[] scope, string token)
    {
        Span<byte> data = stackalloc byte[71];
        var nonce = data[..12];
        RandomNumberGenerator.Fill(nonce);
        using var protection = new AesGcm(_key, tagSizeInBytes: 16);
        protection.Encrypt(nonce, Encoding.ASCII.GetBytes(token), data[28..], data[12..28], scope);
        return Convert.ToHexString(data);
    }

    private string Unprotect(byte[] scope, string cursor)
    {
        if (cursor.Length != 142 || !cursor.All(char.IsAsciiHexDigit))
        {
            throw Error("bad_request", "Invalid native MQTT page cursor.");
        }
        var data = Convert.FromHexString(cursor);
        Span<byte> token = stackalloc byte[43];
        using var protection = new AesGcm(_key, tagSizeInBytes: 16);
        try { protection.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), token, scope); }
        catch (AuthenticationTagMismatchException)
        {
            throw Error("bad_request", "The native MQTT page cursor does not match the selected request.");
        }
        var text = Encoding.ASCII.GetString(token);
        return IsToken(text) ? text : throw Error("bad_request", "Invalid native MQTT page cursor.");
    }

    private static bool IsToken(ReadOnlySpan<char> value)
    {
        if (value.Length != 43) { return false; }
        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')) { return false; }
        }
        return true;
    }

    private static RegistryException Error(string code, string message) => new(new(code, "/page", message));
}
