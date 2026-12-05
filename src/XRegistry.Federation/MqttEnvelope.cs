// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Models;

namespace XRegistry.Federation;

internal enum MqttEnvelopeDisposition
{
    Discard,
    Invalid,
    Admitted
}

internal readonly record struct MqttPublishProperties(
    string Topic, int QualityOfService, bool Retain, string? ResponseTopic,
    ReadOnlyMemory<byte> CorrelationData, uint? MessageExpiryInterval,
    string? ContentType, byte? PayloadFormatIndicator,
    IReadOnlyList<KeyValuePair<string, string>> UserProperties);

internal static class MqttEnvelope
{
    internal static MqttEnvelopeDisposition ValidateRequest(MqttPublishProperties request, string requestTopic)
    {
        if (Discard(request) || !string.Equals(request.Topic, requestTopic, StringComparison.Ordinal))
        {
            return MqttEnvelopeDisposition.Discard;
        }
        if (request.ResponseTopic is not { } response || !CatalogBindingSyntax.IsMqttTopicName(response) ||
            string.Equals(response, request.Topic, StringComparison.Ordinal) || request.CorrelationData.Length != 16)
        {
            return MqttEnvelopeDisposition.Discard;
        }
        return IsUuidV4(request.CorrelationData.Span) && request.MessageExpiryInterval is > 0 &&
            request.ContentType == "application/json" && request.PayloadFormatIndicator == 1 &&
            ValidateUserProperties(request.UserProperties, reply: false, out _)
            ? MqttEnvelopeDisposition.Admitted
            : MqttEnvelopeDisposition.Invalid;
    }

    internal static bool TryValidateReply(MqttPublishProperties reply, string responseTopic,
        ReadOnlySpan<byte> correlation, int payloadLength, out string? status)
    {
        status = null;
        if (Discard(reply) || !string.Equals(reply.Topic, responseTopic, StringComparison.Ordinal) ||
            !IsUuidV4(correlation) || !reply.CorrelationData.Span.SequenceEqual(correlation) ||
            reply.ResponseTopic is not null || reply.MessageExpiryInterval is not > 0 ||
            !ValidateUserProperties(reply.UserProperties, reply: true, out var replyStatus))
        {
            return false;
        }
        if (replyStatus == "200"
            ? payloadLength <= 0 || reply.ContentType != "application/json" || reply.PayloadFormatIndicator != 1
            : payloadLength != 0 || reply.ContentType is not null || reply.PayloadFormatIndicator is not null)
        {
            return false;
        }
        status = replyStatus;
        return true;
    }

    private static bool Discard(MqttPublishProperties publish) =>
        publish.QualityOfService != 1 || publish.Retain ||
        publish.UserProperties.Any(static item => item.Key == "mrpc-chunk");

    private static bool IsUuidV4(ReadOnlySpan<byte> bytes) =>
        bytes.Length == 16 && (bytes[6] & 0xf0) == 0x40 && (bytes[8] & 0xc0) == 0x80;

    private static bool ValidateUserProperties(IReadOnlyList<KeyValuePair<string, string>> properties,
        bool reply, out string? status)
    {
        status = null;
        string? version = null;
        string? applicationError = null;
        var diagnostics = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties)
        {
            if (!CatalogBindingSyntax.IsMqttString(property.Key) || !CatalogBindingSyntax.IsMqttString(property.Value))
            {
                return false;
            }
            switch (property.Key)
            {
                case "mrpc-version" when version is null:
                    version = property.Value;
                    break;
                case "mrpc-status" when reply && status is null:
                    status = property.Value;
                    break;
                case "mrpc-application-error" when reply && applicationError is null:
                    applicationError = property.Value;
                    break;
                case "mrpc-status-message" or "mrpc-property-name" or "mrpc-property-value"
                    when reply && diagnostics.Add(property.Key):
                    break;
                case "mrpc-version" or "mrpc-status" or "mrpc-application-error" or
                    "mrpc-status-message" or "mrpc-property-name" or "mrpc-property-value":
                    return false;
            }
        }
        if (version != "mrpc/1.0" || reply && status is not ("200" or "204" or "400" or "408" or "415" or "500" or "503" or "505"))
        {
            return false;
        }
        return (diagnostics.Count == 0 || status is not ("200" or "204")) &&
            (applicationError is null || status == "500" && applicationError is "true" or "false");
    }
}
