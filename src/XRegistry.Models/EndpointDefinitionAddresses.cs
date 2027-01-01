// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using static XRegistry.Models.EndpointTemplateExpansion;

namespace XRegistry.Models;

internal static partial class EndpointDefinitionSemantics
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly record struct AddressParts(string Scheme, string Path, int? Port);

    internal static void ValidateAuthoredConnectionOptions(JsonElement endpoint, EndpointDefinitionEvaluation evaluation, bool media)
    {
        endpoint.TryGetProperty("protocoloptions", out var options);
        var protocol = Protocol(endpoint);
        ValidateAddresses(protocol, options, evaluation, authored: true,
            media: media || MediaEndpointSemantics.IsDraftMediaProtocol(protocol));
        ValidateAuthorization(endpoint, options, evaluation, authored: true);
    }

    private static void ValidateAddresses(string? protocol, JsonElement options, EndpointDefinitionEvaluation evaluation,
        bool authored = false, bool media = false)
    {
        const string path = "/protocoloptions/endpoints";
        if (options.ValueKind != JsonValueKind.Object || !options.TryGetProperty("endpoints", out var endpoints))
        {
            if (!authored)
            {
                evaluation.Defer("endpoint_address", path, "A concrete network address must be supplied before communication.");
            }
            return;
        }
        RequireKind(endpoints, JsonValueKind.Array, path);
        if (!authored && endpoints.GetArrayLength() == 0)
        {
            evaluation.Defer("endpoint_address", path, "A concrete network address must be supplied before communication.");
        }
        var index = 0;
        foreach (var endpoint in endpoints.EnumerateArray())
        {
            evaluation.CancellationToken.ThrowIfCancellationRequested();
            var itemPath = At(path, (index++).ToString(CultureInfo.InvariantCulture));
            RequireKind(endpoint, JsonValueKind.Object, itemPath);
            if (protocol == "KAFKA")
            {
                ValidateKafkaAddress(endpoint, itemPath, evaluation, authored);
                continue;
            }
            var known = HttpProtocolSemantics.IsHttp(protocol) ||
                protocol is "AMQP/1.0" or "MQTT/3.1.1" or "MQTT/5.0" or "NATS" ||
                MediaEndpointSemantics.IsDraftMediaProtocol(protocol);
            var text = Text(endpoint, "uri", itemPath, required: known && !authored);
            if (text is null || authored && !media)
            {
                continue;
            }
            var uriPath = At(itemPath, "uri");
            if (authored && text.Contains('{', StringComparison.Ordinal))
            {
                CheckReferenceCredentials(text, uriPath, evaluation.CancellationToken);
                continue;
            }
            var address = ParseNetworkAddress(text, uriPath, evaluation.CancellationToken);
            var allowed = protocol switch
            {
                _ when HttpProtocolSemantics.IsHttp(protocol) => address.Scheme is "http" or "https",
                "AMQP/1.0" => address.Scheme is "amqp" or "amqps",
                "MQTT/3.1.1" or "MQTT/5.0" => address.Scheme is "mqtt" or "mqtts" or "tcp" or "ssl" or "wss",
                "NATS" => address.Scheme is "nats" or "tls" or "ws",
                "SRT" => address.Scheme == "srt",
                "WebRTC" => MediaEndpointSemantics.RequiresHttpsSignaling(options)
                    ? address.Scheme == "https"
                    : address.Scheme is not ("file" or "data" or "javascript"),
                "RTSP/1.0" or "RTSP/2.0" => address.Scheme is "rtsp" or "rtsps",
                "RTP/2" or "MPEGTS-UDP" => address.Scheme == "udp",
                "RTMP/1.0" => address.Scheme is "rtmp" or "rtmps",
                "HLS" or "DASH" => address.Scheme is "http" or "https",
                _ => address.Scheme is not ("file" or "data" or "javascript")
            };
            if (!allowed)
            {
                throw AddressError(uriPath, "The address scheme does not match the selected Endpoint protocol.");
            }
            if (protocol == "NATS" && address.Port is null)
            {
                throw AddressError(uriPath, "NATS endpoint addresses must include an explicit port.");
            }
            if ((protocol is "SRT" or "RTP/2" or "MPEGTS-UDP" or "RTMP/1.0") && address.Port is null)
            {
                throw AddressError(uriPath, "This media Endpoint address requires an explicit port.");
            }
            if (protocol is "MQTT/3.1.1" or "MQTT/5.0" && address.Path.Length != 0)
            {
                if (address.Scheme is "tcp" or "ssl" or "wss")
                {
                    throw AddressError(uriPath, "Informal MQTT transport schemes must not include a path, including '/'.");
                }
                try
                {
                    MqttTopic(DecodeUriText(address.Path, uriPath, evaluation.CancellationToken), uriPath, false);
                }
                catch (RegistryException exception) when (exception.Diagnostic.Code == "invalid_attribute")
                {
                    throw new RegistryException(new("invalid_endpoint_address", uriPath,
                        "The decoded MQTT URI path must be a concrete topic name."), exception);
                }
            }
            if (protocol == "AMQP/1.0" && !options.TryGetProperty("node", out _) && HasAmqpNodePath(address.Path))
            {
                evaluation.Defer("amqp_node_resolution", uriPath,
                    "The URI node path is syntactically valid; resolution to a terminus requires the AMQP container.");
            }
        }
    }

    private static bool HasAmqpNodePath(string path)
    {
        if (path is "" or "/") { return false; }
        // AMQP Addressing 4.3: /(reg-name)/ is a scope with an anonymous terminus.
        // The path is already URI-validated; only unescaped grammar delimiters count.
        return !path.StartsWith("/(", StringComparison.Ordinal) || !path.EndsWith(")/", StringComparison.Ordinal) ||
            path.AsSpan(2, path.Length - 4).ContainsAny('/', ':', '@');
    }

    private static void ValidateKafkaAddress(JsonElement endpoint, string path, EndpointDefinitionEvaluation evaluation, bool authored)
    {
        var serversPath = At(path, "bootstrap.servers");
        if (!endpoint.TryGetProperty("bootstrap.servers", out var servers))
        {
            if (authored)
            {
                return;
            }
            throw Invalid(serversPath, "A Kafka address entry requires a nonempty bootstrap.servers array.");
        }
        RequireKind(servers, JsonValueKind.Array, serversPath);
        if (!authored && servers.GetArrayLength() == 0)
        {
            throw Invalid(serversPath, "A Kafka address entry requires at least one bootstrap server.");
        }
        if (!authored && endpoint.TryGetProperty("uri", out _))
        {
            throw Invalid(At(path, "uri"), "Kafka uses bootstrap.servers rather than uri.");
        }
        var index = 0;
        foreach (var server in servers.EnumerateArray())
        {
            evaluation.CancellationToken.ThrowIfCancellationRequested();
            var itemPath = At(serversPath, (index++).ToString(CultureInfo.InvariantCulture));
            RequireKind(server, JsonValueKind.String, itemPath);
            if (authored)
            {
                continue;
            }
            var text = server.GetString()!;
            if (text.Contains("://", StringComparison.Ordinal))
            {
                throw AddressError(itemPath, "Kafka client bootstrap addresses must use host:port without a scheme.");
            }
            var address = ParseNetworkAddress("tcp://" + text, itemPath, evaluation.CancellationToken);
            if (address.Port is null || address.Path.Length != 0 || text.Contains('?') || text.Contains(','))
            {
                throw AddressError(itemPath, "Each Kafka bootstrap value must identify one host and explicit port, without a path or query.");
            }
        }
    }

    internal static string BuildRtmpTcUrl(string value, int addressIndex, string application, CancellationToken cancellationToken)
    {
        var result = new StringBuilder(GetMediaListenerAuthority(value, addressIndex, "RTMP"));
        foreach (var segment in application.Split('/'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Append('/').Append(segment switch
            {
                "." => "%2E",
                ".." => "%2E%2E",
                _ => Uri.EscapeDataString(segment)
            });
        }

        return result.ToString();
    }

    internal static string GetMediaListenerAuthority(string value, int addressIndex, string protocol)
    {
        var authorityStart = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var suffix = value.AsSpan(authorityStart).IndexOfAny('/', '?');
        var authorityEnd = suffix < 0 ? value.Length : authorityStart + suffix;
        if (authorityEnd != value.Length && !value.AsSpan(authorityEnd).SequenceEqual("/"))
        {
            var field = "/protocoloptions/endpoints/" + addressIndex.ToString(CultureInfo.InvariantCulture) + "/uri";
            throw AddressError(field, $"The {protocol} entry URI must contain only the listener authority to build a route.");
        }
        return value[..authorityEnd];
    }

    private static AddressParts ParseNetworkAddress(string value, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0 || !UriSyntax.IsReference(value, out var absolute) || !absolute ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            throw AddressError(path, "The address must be a well-formed, absolute network URI.");
        }
        var start = schemeEnd + 3;
        var end = value.AsSpan(start).IndexOfAny('/', '?', '#');
        end = end < 0 ? value.Length : start + end;
        var authority = value.AsSpan(start, end - start);
        if (authority.Contains('@'))
        {
            throw Error("endpoint_credentials", path, "Endpoint metadata must not contain URI credentials.");
        }
        if (value.Contains('#'))
        {
            throw AddressError(path, "A communication endpoint must not contain a fragment.");
        }
        var colon = authority.StartsWith("[", StringComparison.Ordinal) ? authority.IndexOf(']') + 1 : authority.LastIndexOf(':');
        int? port = null;
        if (colon >= 0 && colon < authority.Length && authority[colon] == ':')
        {
            var digits = authority[(colon + 1)..];
            if (digits.Length == 0 || digits.ContainsAnyExcept("0123456789".AsSpan()) ||
                !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 65535)
            {
                throw AddressError(path, "An explicit network port must be between 1 and 65,535.");
            }
            port = number;
        }
        var query = value.IndexOf('?', end);
        var uriPath = value[end..(query < 0 ? value.Length : query)];
        var uriQuery = query < 0 ? "" : value[(query + 1)..];
        var decoded = DecodeUriText(uriPath + (query < 0 ? "" : "?" + uriQuery), path, cancellationToken);
        if (decoded.Any(char.IsControl))
        {
            throw AddressError(path, "A network endpoint must not contain encoded control characters.");
        }
        RejectCredentialQuery(uriQuery, path, cancellationToken);
        return new AddressParts(uri.Scheme, uriPath, port);
    }

    private static string DecodeUriText(string text, string path, CancellationToken cancellationToken)
    {
        var bytes = new byte[text.Length];
        var count = 0;
        for (var index = 0; index < text.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (text[index] == '%')
            {
                if (index + 2 >= text.Length || !Uri.IsHexDigit(text[index + 1]) || !Uri.IsHexDigit(text[index + 2]))
                {
                    throw AddressError(path, "Percent-encoded endpoint text requires complete hexadecimal triplets.");
                }
                bytes[count++] = (byte)((Hex(text[index + 1]) << 4) | Hex(text[index + 2]));
                index += 2;
            }
            else
            {
                bytes[count++] = (byte)text[index];
            }
        }
        try
        {
            return StrictUtf8.GetString(bytes.AsSpan(0, count));
        }
        catch (DecoderFallbackException exception)
        {
            throw new RegistryException(new("invalid_endpoint_address", path, "Percent-encoded endpoint text must be valid UTF-8."), exception);
        }
    }

    private static int Hex(char character) => character <= '9' ? character - '0' : (character | 0x20) - 'a' + 10;

    internal static bool ValidateReference(string value, string path)
    {
        if (value.Length == 0 || !UriSyntax.IsReference(value, out var absolute))
        {
            throw Invalid(path, "The value must be a valid URI reference.");
        }
        return absolute;
    }

    internal static bool ReferenceHasUserInfo(string value)
    {
        var start = 2;
        if (!value.StartsWith("//", StringComparison.Ordinal))
        {
            var colon = value.IndexOf(':', StringComparison.Ordinal);
            var slash = value.IndexOf('/', StringComparison.Ordinal);
            if (colon < 0 || slash >= 0 && slash < colon || !value.AsSpan(colon + 1).StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }
            start = colon + 3;
        }
        var end = value.AsSpan(start).IndexOfAny('/', '?', '#');
        return value.AsSpan(start, end < 0 ? value.Length - start : end).Contains('@');
    }

    private static RegistryException AddressError(string path, string message) => Error("invalid_endpoint_address", path, message);
}
