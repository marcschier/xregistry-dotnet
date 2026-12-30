// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Models;

namespace XRegistry.Federation;

internal static class MqttDeploymentReply
{
    internal static HttpsDeploymentReply Decode(DeploymentRequest request, MqttPublishProperties reply,
        string replyTopic, ReadOnlySpan<byte> correlation, uint remainingExpiry, ReadOnlySpan<byte> payload,
        RegistryJsonLimits limits, HttpsDeploymentReply.Stage? commitStage = null)
    {
        if (!MatchesExchange(reply, replyTopic, correlation, remainingExpiry))
        {
            throw new RegistryException(new("invalid_deployment_reply", "",
                "The MQTT reply does not match the deployment exchange."));
        }
        return HttpsDeploymentReply.DecodeMqtt(request, payload, limits, commitStage);
    }

    internal static bool MatchesExchange(MqttPublishProperties reply, string replyTopic, ReadOnlySpan<byte> correlation,
        uint remainingExpiry) =>
        CatalogBindingSyntax.IsMqttTopicName(replyTopic) && reply.Topic == replyTopic && reply.ResponseTopic is null &&
        reply.QualityOfService == 1 && !reply.Retain && correlation.Length == 16 &&
        reply.CorrelationData.Span.SequenceEqual(correlation) &&
        reply.MessageExpiryInterval is { } expiry && expiry > 0 && expiry <= remainingExpiry &&
        reply.ContentType == "application/json" && reply.PayloadFormatIndicator == 1 &&
        !reply.UserProperties.Any(static property => property.Key is "__protVer" or "__stat" or "xregtxid");
}
