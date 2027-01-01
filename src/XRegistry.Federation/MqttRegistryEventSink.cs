// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Federation;

/// <summary>Publishes committed changes as individual structured CloudEvents over MQTT 5 QoS 1.</summary>
/// <remarks>The host independently authorizes the TLS broker, event topic and credentials. Configure
/// broker ACLs separately from RPC. The sink neither acknowledges the outbox nor retries a partial batch.</remarks>
public sealed class MqttRegistryEventSink : IRegistryEventSink
{
    private readonly Uri _broker;
    private readonly string _clientId;
    private readonly string _topic;
    private readonly string _root;
    private readonly Func<string, JsonElement, CancellationToken, ValueTask<bool>> _authorize;
    private readonly MqttConnectCredentials? _credentials;
    private readonly X509Certificate2? _trustRoot;
    private readonly int _maxPacketBytes;
    private readonly TimeSpan _timeout;

    /// <summary>Configures a dedicated event topic outside the Registry request subtree and every
    /// configured response topic. The callback must authorize each projected event before delivery.</summary>
    public MqttRegistryEventSink(Uri broker, string clientId, string topicBase, string eventTopic,
        IReadOnlyCollection<string> responseTopics,
        Func<string, JsonElement, CancellationToken, ValueTask<bool>> authorize,
        MqttConnectCredentials? credentials = null, X509Certificate2? trustRoot = null,
        int maxPacketBytes = 4 * 1024 * 1024, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(responseTopics);
        ArgumentNullException.ThrowIfNull(eventTopic);
        ArgumentNullException.ThrowIfNull(topicBase);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPacketBytes, 268_435_460);
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        if (!CatalogBindingSyntax.IsMqttTopicName(eventTopic) || eventTopic.StartsWith("$share/", StringComparison.Ordinal) ||
            eventTopic == topicBase ||
            eventTopic.StartsWith(topicBase + "/", StringComparison.Ordinal) ||
            responseTopics.Any(topic => string.IsNullOrEmpty(topic) || !CatalogBindingSyntax.IsMqttTopicName(topic) ||
                topic == eventTopic))
        {
            throw new ArgumentException("Events require a concrete non-RPC topic.", nameof(eventTopic));
        }
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        _root = MqttNavigationAddress.EncodeRead(broker, topicBase, "/", null, false);
        if (_root.Length > 16384) { throw new ArgumentException("The MQTT event source is too long.", nameof(topicBase)); }
        _ = MqttConnectHandshake.Encode(clientId, 0, maxPacketBytes);
        credentials?.Validate();
        _clientId = clientId;
        _topic = eventTopic;
        _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
        _credentials = credentials;
        _trustRoot = trustRoot;
        _maxPacketBytes = maxPacketBytes;
    }

    /// <inheritdoc />
    public async ValueTask PublishAsync(RegistryEventBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(_timeout);
        var token = lifetime.Token;
        var events = batch.Events.RootElement;
        if (events.ValueKind != JsonValueKind.Array || events.GetArrayLength() is 0 or > ushort.MaxValue)
        {
            throw new InvalidDataException("An MQTT event batch requires one to 65535 committed events.");
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var frames = new List<byte[]>(events.GetArrayLength());
        var preparedBytes = 0L;
        string? source = null;
        foreach (var item in events.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var entry = RegistryChangeEvent.ReadStructuredEvent(item, batch.CorrelationId);
            source ??= entry.Source;
            if (entry.Source != source) { throw new InvalidDataException("An event batch must name one Registry."); }
            if (!ids.Add(entry.Id)) { throw new InvalidDataException("Duplicate MQTT CloudEvent identity."); }
            var projected = JsonNode.Parse(item.GetRawText())!.AsObject();
            projected["source"] = _root;
            projected["data"]!["registry"] = _root;
            var bytes = Encoding.UTF8.GetBytes(projected.ToJsonString());
            var value = RegistryJson.Parse(bytes, new RegistryJsonLimits { MaxBytes = _maxPacketBytes });
            if (!await _authorize(_topic, value.RootElement, token).AsTask().WaitAsync(token).ConfigureAwait(false))
            {
                throw new FederationException(FederationErrorCode.PolicyDenied, "MQTT event delivery is not authorized.");
            }
            var frame = MqttPublishPacket.EncodeEvent(_topic, checked((ushort)(frames.Count + 1)), bytes, _maxPacketBytes);
            preparedBytes += frame.Length;
            if (preparedBytes > 64 * 1024 * 1024)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The prepared event batch exceeds 64 MiB.");
            }
            frames.Add(frame);
        }

        var stream = await MqttTlsConnection.ConnectAsync(_broker, _timeout, _trustRoot, token).ConfigureAwait(false);
        await using var connection = stream.ConfigureAwait(false);
        var limits = await MqttConnectHandshake.OpenAsync(stream, _clientId, 0, _maxPacketBytes, _maxPacketBytes,
            _credentials, token).ConfigureAwait(false);
        if (frames.Any(frame => frame.Length > limits.MaximumPacketBytes))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The broker cannot accept the entire event batch.");
        }
        for (var i = 0; i < frames.Count; i++)
        {
            await stream.WriteAsync(frames[i], token).ConfigureAwait(false);
            var response = await MqttPacketStream.ReadAsync(stream, _maxPacketBytes, token).ConfigureAwait(false)
                ?? throw new FederationException(FederationErrorCode.Unavailable, "The broker closed before acknowledging the event.");
            var ack = MqttPubAckPacket.Decode(response, checked((ushort)(i + 1)), _maxPacketBytes, 64);
            if (!ack.Accepted)
            {
                throw new FederationException(ack.ReasonCode == 0x87 ? FederationErrorCode.PolicyDenied :
                    FederationErrorCode.Unavailable, "The broker rejected the event.");
            }
        }
        await stream.WriteAsync(new byte[] { 0xe0, 0 }, token).ConfigureAwait(false);
    }
}
