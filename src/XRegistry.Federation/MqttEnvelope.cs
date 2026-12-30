// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

internal enum MqttEnvelopeDisposition
{
    Discard,
    Invalid,
    UnsupportedVersion,
    UnsupportedContent,
    Admitted
}

internal readonly record struct MqttPublishProperties(
    string Topic, int QualityOfService, bool Retain, string? ResponseTopic,
    ReadOnlyMemory<byte> CorrelationData, uint? MessageExpiryInterval,
    string? ContentType, byte? PayloadFormatIndicator,
    IReadOnlyList<KeyValuePair<string, string>> UserProperties);

internal static class MqttEnvelope
{
    internal static MqttEnvelopeDisposition ValidateRequest(MqttPublishProperties request, string requestTopic,
        bool empty = false)
    {
        if (request.Retain || request.Topic != requestTopic || request.ResponseTopic is not { } response ||
            !CatalogBindingSyntax.IsMqttTopicName(response) || response == request.Topic || request.CorrelationData.Length != 16)
        {
            return MqttEnvelopeDisposition.Discard;
        }
        if (request.MessageExpiryInterval is not > 0 || empty != (request.ContentType is null) ||
            empty != (request.PayloadFormatIndicator is null))
        {
            return MqttEnvelopeDisposition.Invalid;
        }
        string? version = null;
        foreach (var (name, value) in request.UserProperties)
        {
            if (name is "__stat" or "xregtxid" || name == "__protVer" && version is not null)
            {
                return MqttEnvelopeDisposition.Invalid;
            }
            if (name == "__protVer") { version = value; }
        }
        if (version is null) { return MqttEnvelopeDisposition.Invalid; }
        if (version != "1.0") { return MqttEnvelopeDisposition.UnsupportedVersion; }
        return empty || request.ContentType == "application/json" && request.PayloadFormatIndicator == 1
            ? MqttEnvelopeDisposition.Admitted : MqttEnvelopeDisposition.UnsupportedContent;
    }

    internal static bool TryValidateReply(MqttPublishProperties reply, string responseTopic,
        ReadOnlySpan<byte> correlation, int payloadLength, out string? status)
    {
        status = null;
        if (reply.Retain || reply.Topic != responseTopic || correlation.Length != 16 ||
            !reply.CorrelationData.Span.SequenceEqual(correlation) ||
            reply.ResponseTopic is not null || reply.MessageExpiryInterval == 0)
        {
            return false;
        }
        string? replyStatus = null;
        string? version = null;
        var hasTransaction = false;
        foreach (var (name, value) in reply.UserProperties)
        {
            switch (name)
            {
                case "__stat" when replyStatus is null:
                    replyStatus = value;
                    break;
                case "__protVer":
                    version = version is null ? value : "";
                    break;
                case "xregtxid" when !hasTransaction && value.Length != 0:
                    hasTransaction = true;
                    break;
                case "__stat" or "xregtxid":
                    return false;
            }
        }
        if (replyStatus is not ("200" or "204" or "400" or "408" or "415" or "500" or "503" or "505"))
        {
            return false;
        }
        if (replyStatus == "200"
            ? version != "1.0" || payloadLength <= 0 || reply.ContentType != "application/json" || reply.PayloadFormatIndicator != 1
            : hasTransaction || payloadLength != 0 || reply.ContentType is not null || reply.PayloadFormatIndicator is not null)
        {
            return false;
        }
        status = replyStatus;
        return true;
    }

    internal static void ValidateTransaction(MqttPublishPacket reply, RegistryJsonLimits limits)
    {
        var id = reply.Properties.UserProperties.FirstOrDefault(static property => property.Key == "xregtxid").Value;
        if (id is null) { return; }
        var root = RegistryJson.Parse(reply.Payload.Span, limits).RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) &&
            error.ValueKind == JsonValueKind.Object && error.TryGetProperty("txid", out var transaction) &&
            (transaction.ValueKind != JsonValueKind.String || transaction.GetString() != id))
        {
            throw new RegistryException(new("invalid_package", "/error/txid", "The MQTT transaction identifiers differ."));
        }
    }
}
