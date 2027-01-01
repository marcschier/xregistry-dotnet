// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace XRegistry.Models;

public static partial class RegistryDomainRules
{
    private static string[] MessageTextFields(string? protocol) =>
        HttpProtocolSemantics.IsHttp(protocol) ? ["path", "method", "status"] :
            AsciiCase.ToUpper(protocol) switch
            {
                "MQTT/3.1.1" => ["topic_name"],
                "MQTT/5.0" => ["topic_name", "response_topic", "content_type", "correlation_data"],
                "KAFKA" => ["topic", "key"],
                "NATS" => ["subject", "reply-to"],
                _ => []
            };

    private static void ValidateMessageProtocol(JsonElement message, CancellationToken cancellationToken)
    {
        if (!TryObject(message, "protocoloptions", out var options))
        {
            return;
        }

        var protocol = OptionalText(message, "protocol", "/protocol");
        foreach (var name in MessageTextFields(protocol))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = At("/protocoloptions", name);
            if (OptionalText(options, name, path, nonempty: false) is { } value)
            {
                _ = TemplateLiteral(value, path, true);
                if (name == "path" && !UriSyntax.IsTemplate(value))
                {
                    throw Invalid("The HTTP path must be a URI template.", path);
                }
            }
        }

        if (SelectorIs(message, "protocol", "AMQP/1.0") && Present(options, "header"))
        {
            var headerValues = options.GetProperty("header");
            if (headerValues.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("The AMQP header must be an object of native scalar fields.", "/protocoloptions/header");
            }
            foreach (var name in new[] { "durable", "first-acquirer" })
            {
                ProtocolBoolean(headerValues, name, "/protocoloptions/header");
            }
            ProtocolInteger(headerValues, "priority", byte.MaxValue, "/protocoloptions/header");
            ProtocolInteger(headerValues, "ttl", uint.MaxValue, "/protocoloptions/header");
            ProtocolInteger(headerValues, "delivery-count", uint.MaxValue, "/protocoloptions/header");
        }
        if (SelectorIs(message, "protocol", "MQTT/3.1.1") || SelectorIs(message, "protocol", "MQTT/5.0"))
        {
            ProtocolBoolean(options, "retain", "/protocoloptions");
            ProtocolInteger(options, "qos", 2, "/protocoloptions");
            ProtocolInteger(options, "payload_format_indicator", 1, "/protocoloptions");
            ProtocolInteger(options, "message_expiry_interval", uint.MaxValue, "/protocoloptions");
        }
        if (SelectorIs(message, "protocol", "MQTT/5.0"))
        {
            ProtocolBinary(options, "correlation_data", "correlation_data_binary");
        }
        if (SelectorIs(message, "protocol", "KAFKA"))
        {
            if (options.TryGetProperty("partition", out var partition) &&
                (partition.ValueKind != JsonValueKind.Number || !RegistryNumber.FromElement(partition).IsInteger))
            {
                throw Invalid("The Kafka partition declaration must be an integer.", "/protocoloptions/partition");
            }
            if (Present(options, "key_base64"))
            {
                throw Invalid("The binary Kafka key must use key_binary.", "/protocoloptions/key_base64");
            }
            ProtocolBinary(options, "key", "key_binary");
        }

        if (SelectorIs(message, "protocol", "HTTP"))
        {
            if (OptionalText(options, "status", "/protocoloptions/status", nonempty: false) is { } status)
            {
                if (Present(options, "method"))
                {
                    throw Invalid("HTTP method and status declarations are mutually exclusive.", "/protocoloptions/status");
                }
                if (!status.Contains('{', StringComparison.Ordinal) &&
                    (status.Length != 3 || status[0] is < '1' or > '5' ||
                        !char.IsAsciiDigit(status[1]) || !char.IsAsciiDigit(status[2])))
                {
                    throw Invalid("The HTTP status declaration must be a three-digit response code from 100 through 599.",
                        "/protocoloptions/status");
                }
            }
            if (OptionalText(options, "method", "/protocoloptions/method", nonempty: false) is { } method)
            {
                ValidateHttpToken(method, "/protocoloptions/method");
            }
        }
    }

    private static void ProtocolBoolean(JsonElement options, string name, string path)
    {
        if (options.TryGetProperty(name, out var value) &&
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Invalid("The protocol field must be boolean.", At(path, name));
        }
    }

    private static void ProtocolInteger(JsonElement options, string name, uint maximum, string path)
    {
        if (options.TryGetProperty(name, out var value) && !IntegerRange(value, 0, maximum))
        {
            throw Invalid("The integer is outside the underlying protocol's permitted range.", At(path, name));
        }
    }

    private static void ProtocolBinary(JsonElement options, string textName, string name)
    {
        if (Present(options, textName) && Present(options, name))
        {
            throw Invalid("The text and binary representations are mutually exclusive.", At("/protocoloptions", name));
        }
        if (options.TryGetProperty(name, out var value) &&
            (value.ValueKind != JsonValueKind.String || !ScalarValues.IsCanonicalBase64(value.GetString()!)))
        {
            throw Invalid("The binary protocol declaration must be a canonical base64 string.", At("/protocoloptions", name));
        }
    }

    private static void ValidateHttpToken(string value, string path)
    {
        var literal = TemplateLiteral(value, path, true);
        if (literal.Length == 0 || literal.Any(static character =>
            !char.IsAsciiLetterOrDigit(character) && !"!#$%&'*+-.^_`|~".Contains(character, StringComparison.Ordinal)))
        {
            throw Invalid("The HTTP declaration must be a valid field-name or method token.", path);
        }
    }

    private static string TemplateLiteral(string value, string path, bool strict)
    {
        StringBuilder? literal = null;
        var start = 0;
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '}' && strict)
            {
                throw Invalid("A Message template has an unmatched closing brace.", path);
            }
            if (value[index] != '{')
            {
                continue;
            }
            if (!strict && (index + 1 == value.Length ||
                !char.IsAsciiLetterOrDigit(value[index + 1]) && value[index + 1] != '_' &&
                !"+#./;?&".Contains(value[index + 1], StringComparison.Ordinal)))
            {
                continue;
            }
            var end = value.IndexOf('}', index + 1);
            if (end < 0 || end == index + 1 ||
                value.AsSpan(index + 1, end - index - 1)
                    .ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_".AsSpan()))
            {
                throw Invalid("Message placeholders must be Level-1 expansions with nonempty symbol names.", path);
            }
            literal ??= new StringBuilder(value.Length);
            literal.Append(value, start, index - start).Append('x');
            index = end;
            start = end + 1;
        }
        return literal is null ? value : literal.Append(value, start, value.Length - start).ToString();
    }
}
