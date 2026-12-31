// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>A structured MQTT change event and the corresponding metadata read locator. No read is issued.</summary>
public sealed record MqttRegistryEvent(RegistryJson CloudEvent, string ReadAddress)
{
    /// <summary>Checks a received structured event against a caller-authorized event topic and Registry.
    /// The subscriber is responsible for broker authentication, receive policy and duplicate suppression.</summary>
    public static MqttRegistryEvent Parse(Uri broker, string topicBase, string authorizedEventTopic,
        string receivedTopic, string contentType, ReadOnlySpan<byte> payload, RegistryJsonLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(topicBase);
        ArgumentNullException.ThrowIfNull(authorizedEventTopic);
        if (!CatalogBindingSyntax.IsMqttTopicName(authorizedEventTopic) ||
            authorizedEventTopic.StartsWith("$share/", StringComparison.Ordinal) || receivedTopic != authorizedEventTopic ||
            receivedTopic == topicBase || receivedTopic.StartsWith(topicBase + "/", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "Unexpected MQTT event topic.");
        }
        if (!string.Equals(contentType, MqttPublishPacket.EventContentType, StringComparison.OrdinalIgnoreCase))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "Expected structured CloudEvents JSON.");
        }
        var json = RegistryJson.Parse(payload, limits);
        var item = json.RootElement;
        var txid = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("xregtxid", out var transaction) &&
            transaction.ValueKind == JsonValueKind.String ? transaction.GetString() : null;
        var entry = RegistryChangeEvent.ReadStructuredEvent(item, txid ?? "");
        if (entry.Source != MqttNavigationAddress.EncodeRead(broker, topicBase, "/", null, false))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "Unexpected MQTT event Registry root.");
        }
        var service = entry.CanonicalSubject is "/model" or "/modelsource" or "/capabilities"
            ? entry.CanonicalSubject[1..] : null;
        var address = MqttNavigationAddress.EncodeRead(broker, topicBase, entry.CanonicalSubject, service, false);
        return new(json, address);
    }
}
