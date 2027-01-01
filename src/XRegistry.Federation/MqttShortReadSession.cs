// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;

namespace XRegistry.Federation;

internal sealed record MqttShortReadOutcome(string Status, MqttShortReadReply? Reply);

internal sealed partial class MqttShortReadSession
{
    private readonly Stream _stream;
    private readonly string _topic;
    private readonly int _maxInboundBytes;
    private readonly int _maxOutboundBytes;
    private readonly int _maxUserProperties;
    private readonly bool _deployment;
    private readonly bool _serveRegistry;
    private MqttPublishPacket? _pending;
    private ushort _nextPacketId = 2;
    private int _busy;
    private bool _failed;

    internal Func<RegistryPath, string?, MqttCatalogOriginExpectation?>? CatalogOriginExpectation { private get; set; }
    internal Func<RegistryPath, string?, string?>? ExpectedRegistryUri { private get; set; }
    internal RegistryJsonLimits JsonLimits { private get; set; } = new();

    private MqttShortReadSession(Stream stream, string topic, int maxInboundBytes, MqttConnectionLimits limits,
        int maxUserProperties, bool deployment, bool serveRegistry)
    {
        _stream = stream;
        _topic = topic;
        _maxInboundBytes = maxInboundBytes;
        _maxOutboundBytes = (int)limits.MaximumPacketBytes;
        _maxUserProperties = maxUserProperties;
        _deployment = deployment;
        _serveRegistry = serveRegistry;
        Limits = limits;
    }

    internal MqttConnectionLimits Limits { get; }

    // The caller owns the authenticated stream and must close it after cancellation or failure.
    // The caller also runs this bounded exchange within the negotiated keepalive.
    internal static ValueTask<MqttShortReadSession> OpenAsync(Stream stream, string clientId, string topic,
        ushort keepAliveSeconds, int maxInboundBytes, int maxOutboundBytes, int maxUserProperties,
        CancellationToken cancellationToken, MqttConnectCredentials? credentials = null, bool serveRegistry = false) =>
        OpenCoreAsync(stream, clientId, topic, keepAliveSeconds, maxInboundBytes, maxOutboundBytes,
            maxUserProperties, deployment: false, credentials, cancellationToken, serveRegistry);

    internal static ValueTask<MqttShortReadSession> OpenDeploymentAsync(Stream stream, string clientId, string topic,
        ushort keepAliveSeconds, int maxInboundBytes, int maxOutboundBytes, int maxUserProperties,
        CancellationToken cancellationToken) =>
        OpenCoreAsync(stream, clientId, topic, keepAliveSeconds, maxInboundBytes, maxOutboundBytes,
            maxUserProperties, deployment: true, credentials: null, cancellationToken);

    private static async ValueTask<MqttShortReadSession> OpenCoreAsync(Stream stream, string clientId, string topic,
        ushort keepAliveSeconds, int maxInboundBytes, int maxOutboundBytes, int maxUserProperties, bool deployment,
        MqttConnectCredentials? credentials, CancellationToken cancellationToken, bool serveRegistry = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxUserProperties);
        var subscribe = MqttSubscribePacket.Encode(topic, packetIdentifier: 1, maxOutboundBytes,
            retainAsPublished: deployment, serveRegistry);
        var limits = await MqttConnectHandshake.OpenAsync(stream, clientId, keepAliveSeconds,
            maxInboundBytes, maxOutboundBytes, credentials, cancellationToken).ConfigureAwait(false);
        var session = new MqttShortReadSession(stream, topic, maxInboundBytes, limits, maxUserProperties, deployment, serveRegistry);
        await session.WriteAsync(subscribe, cancellationToken).ConfigureAwait(false);
        var response = await session.ReadUntilAsync(0x90, cancellationToken).ConfigureAwait(false);
        MqttSubscribePacket.RequireAcknowledgment(response, 1, maxInboundBytes, maxUserProperties);
        return session;
    }

    internal async ValueTask<MqttShortReadExchange> ProcessNextAsync(uint replyExpiry, RegistryJsonLimits requestLimits,
        RegistryJsonLimits replyLimits, Func<string, CancellationToken, ValueTask<bool>> authorizeReply,
        IFederationReadSource source, Func<NativeRegistryContext, string> originLabel, CancellationToken cancellationToken,
        bool enableNativeModelReads = false, bool enableNativeDocumentViewCollections = false,
        MqttVersionDeletion? versionDeletion = null, Uri? broker = null, MqttPaginationRoute? pagination = null,
        Func<string, NativeRegistryContext, bool>? discloseRegistryUri = null)
    {
        BeginExchange(cancellationToken);
        try
        {
            var packet = await TakeDeliveryAsync(cancellationToken).ConfigureAwait(false);
            var identifier = _nextPacketId;
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(packet, _topic, identifier, replyExpiry,
                _maxOutboundBytes, requestLimits, replyLimits, authorizeReply, source, originLabel, cancellationToken,
                enableNativeModelReads, enableNativeDocumentViewCollections, versionDeletion, broker, pagination, discloseRegistryUri)
                .ConfigureAwait(false);
            if (exchange.Acknowledgment is { } acknowledgment)
            {
                await WriteAsync(acknowledgment, cancellationToken).ConfigureAwait(false);
            }
            if (exchange.Reply is { } reply)
            {
                await WriteAsync(reply, cancellationToken).ConfigureAwait(false);
                await ConfirmReplyPublicationAsync(identifier, cancellationToken).ConfigureAwait(false);
            }

            return exchange;
        }
        catch
        {
            _failed = true;
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal async ValueTask<(bool Acknowledged, bool Replied)> ProcessNextDeploymentAsync(
        HttpsDeploymentReceiver receiver, string brokerIdentity,
        Func<DeploymentStageOwner, CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller,
        CancellationToken cancellationToken)
    {
        if (!_deployment) { throw new InvalidOperationException("The session is not subscribed for MQTT deployment."); }
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(resolveCaller);
        BeginExchange(cancellationToken);
        try
        {
            var packet = await TakeDeliveryAsync(cancellationToken).ConfigureAwait(false);
            if (packet.PacketIdentifier is not { } incoming)
            {
                return (false, false);
            }
            await WriteAsync(MqttPubAckPacket.EncodeSuccess(incoming), cancellationToken).ConfigureAwait(false);
            var identifier = _nextPacketId;
            var replied = await receiver.DispatchMqttAsync(packet, brokerIdentity, identifier, _maxOutboundBytes,
                resolveCaller, WriteAsync, Stopwatch.GetElapsedTime(packet.ReceivedTimestamp), cancellationToken).ConfigureAwait(false);
            if (replied)
            {
                await ConfirmReplyPublicationAsync(identifier, cancellationToken).ConfigureAwait(false);
            }
            return (true, replied);
        }
        catch
        {
            _failed = true;
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private async ValueTask ConfirmReplyPublicationAsync(ushort identifier, CancellationToken cancellationToken)
    {
        var frame = await ReadUntilAsync(0x40, cancellationToken).ConfigureAwait(false);
        var ack = MqttPubAckPacket.Decode(frame, identifier, _maxInboundBytes, _maxUserProperties);
        if (!ack.Accepted)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The MQTT broker rejected the reply publication.");
        }
        AdvancePacketId();
    }

    // The session must subscribe to the authorized response topic before publishing a request.
    // The caller supplies a resource type only when its model is independently established for this reply.
    internal async ValueTask<MqttShortReadOutcome> RequestAsync(string requestTopic, ReadOnlyMemory<byte> payload,
        uint expiry, RegistryJsonLimits requestLimits, RegistryJsonLimits replyLimits,
        RegistryResourceDefinition? verifiedResourceType, CancellationToken cancellationToken,
        Func<RegistryPath, JsonElement, CancellationToken, ValueTask<RegistryResourceDefinition?>>?
            verifyDocumentReply = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(requestLimits);
        ArgumentNullException.ThrowIfNull(replyLimits);
        replyLimits.Validate();
        var request = MqttShortReadRequest.Parse(payload, requestLimits);
        if (request.Label is not null)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Apply selectors locally to a complete native collection.");
        }
        var nativeInput = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("operation", "read");
            writer.WriteString("target", request.Target.EscapedPath);
            if (request.Operation is "model" or "capabilities") { writer.WriteString("surface", request.Operation); }
            else
            {
                if (request.Operation == "document") { writer.WriteString("view", "document"); }
                writer.WriteStartObject("flags");
                writer.WriteBoolean("doc", true);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, requestLimits);
        var descriptor = System.Text.Encoding.UTF8.GetBytes(nativeInput.RootElement.GetRawText());
        var native = MqttNativeRequest.ParseRecord(nativeInput.RootElement, requestLimits);
        return await ExchangeAsync<MqttShortReadOutcome>(requestTopic, descriptor, expiry, async (status, data, token) =>
        {
            if (status != "200") { return new(status, null); }
            var json = RegistryJson.Parse(data.Span, replyLimits).RootElement;
            if (request.Operation == "document" && verifyDocumentReply is not null &&
                json.ValueKind == JsonValueKind.Object && json.EnumerateObject().Count() == 1 &&
                json.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
            {
                verifiedResourceType = await verifyDocumentReply(request.Target, result, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (request.Operation == "collection")
            {
                var collection = MqttNativeCollectionReply.Parse(data.Span, native, replyLimits);
                return new(status, new(collection.Result, collection.Error, null));
            }
            var address = verifiedResourceType is null ? null :
                new MqttNativeAddress(request.Target, verifiedResourceType, verifiedResourceType.HasDocument);
            var read = MqttNativeReadReply.Parse(data.Span, native, replyLimits, address);
            if (request.Operation == "document" && address is null && read.Result.ValueKind == JsonValueKind.Object)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The applicable model was not established for this MQTT document reply.");
            }
            return new(status, new(read.Result, read.Error, read.Document));
        }, cancellationToken).ConfigureAwait(false);
    }

    internal ValueTask<(string Status, MqttNativeCollectionReply? Reply)> RequestNativeCollectionAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, MqttNativeRequest request, uint expiry,
        RegistryJsonLimits limits, ulong? continuationLimit, bool sortedByDefault, MqttNativeAddress? verifiedAddress,
        CancellationToken cancellationToken) =>
        ExchangeAsync(requestTopic, payload, expiry, (status, data, _) => ValueTask.FromResult(
            (status, status == "200" ? MqttNativeCollectionReply.Parse(data.Span, request, limits,
                continuationLimit, sortedByDefault, verifiedAddress) : null)), cancellationToken);

    internal ValueTask<(string Status, MqttNativeReadReply? Reply)> RequestNativeReadAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, MqttNativeRequest request, uint expiry,
        RegistryJsonLimits limits, MqttNativeAddress? verifiedAddress, CancellationToken cancellationToken) =>
        ExchangeAsync(requestTopic, payload, expiry, (status, data, _) => ValueTask.FromResult(
            (status, status == "200" ? MqttNativeReadReply.Parse(data.Span, request, limits,
                verifiedAddress) : null)), cancellationToken);

    internal ValueTask<MqttVersionDeletionOutcome> RequestNativeDeleteAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryPath target, uint expiry,
        RegistryJsonLimits limits, CancellationToken cancellationToken) =>
        ExchangeAsync(requestTopic, payload, expiry, (status, data, token) => ValueTask.FromResult(status == "200"
            ? MqttNativeMutationReply.ParseDelete(data.Span, limits,
                result =>
                {
                    MqttCatalogOriginExpectation.Validate(result, target, CatalogOriginExpectation, token);
                    MqttCatalogOriginExpectation.ValidateIdentities(result, target, ExpectedRegistryUri, false, token);
                })
            : new MqttVersionDeletionOutcome(status, false, default)), cancellationToken, mutationTarget: target);

    internal ValueTask<MqttVersionMetadataMutationOutcome> RequestNativeMetadataWriteAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryPath target, uint expiry,
        RegistryJsonLimits limits, CancellationToken cancellationToken, bool documentProjection = false) =>
        ExchangeMutationAsync(requestTopic, payload, expiry, (status, data) => status == "200"
            ? MqttNativeMutationReply.ParseMetadataWrite(data.Span, target, limits, documentProjection)
            : new MqttVersionMetadataMutationOutcome(status, default, default), static outcome => outcome.Result, target, cancellationToken);

    internal ValueTask<MqttVersionDocumentMutationOutcome> RequestNativeDocumentWriteAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryPath target, uint expiry,
        RegistryJsonLimits limits, CancellationToken cancellationToken, bool documentProjection = false) =>
        ExchangeMutationAsync(requestTopic, payload, expiry, (status, data) => status == "200"
            ? MqttNativeMutationReply.ParseDocumentWrite(data.Span, target, limits, documentProjection)
            : new MqttVersionDocumentMutationOutcome(status, default, default, null), static outcome => outcome.Result, target, cancellationToken);

    internal ValueTask<MqttResourceUpsertOutcome> RequestNativeResourceUpsertAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryPath target, bool documentView, RegistryId? requestedVersion,
        uint expiry, RegistryJsonLimits limits, CancellationToken cancellationToken, bool documentProjection = false) =>
        ExchangeMutationAsync(requestTopic, payload, expiry, (status, data) => status == "200"
            ? MqttNativeMutationReply.ParseResourceUpsert(data.Span, target, limits, documentView, requestedVersion, documentProjection)
            : new MqttResourceUpsertOutcome(status, default, default, null), static outcome => outcome.Result, target, cancellationToken);

    internal ValueTask<MqttResourceMutationOutcome> RequestNativeResourceMutationAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryPath target, bool documentView, bool delete,
        uint expiry, RegistryJsonLimits limits, CancellationToken cancellationToken, bool documentProjection = false) =>
        ExchangeMutationAsync(requestTopic, payload, expiry, (status, data) => status == "200"
            ? MqttNativeMutationReply.ParseResourceMutation(data.Span, target, limits, documentView, delete, documentProjection)
            : new MqttResourceMutationOutcome(status, default, default), static outcome => outcome.Result, target, cancellationToken);

    internal ValueTask<MqttContainerMutationOutcome> RequestNativeContainerMutationAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, MqttNativeRequest request, uint expiry,
        RegistryJsonLimits limits, CancellationToken cancellationToken) =>
        ExchangeMutationAsync(requestTopic, payload, expiry, (status, data) => status == "200"
            ? MqttNativeMutationReply.ParseContainerMutation(data.Span, request, limits)
            : new MqttContainerMutationOutcome(status, default, default), static outcome => outcome.Result, request.Target, cancellationToken);

    internal ValueTask<MqttRegistryServiceMutationOutcome> RequestNativeServiceMutationAsync(
        string requestTopic, ReadOnlyMemory<byte> payload, RegistryPath target, string surface,
        uint expiry, RegistryJsonLimits limits, CancellationToken cancellationToken) =>
        ExchangeMutationAsync(requestTopic, payload, expiry, (status, data) => status == "200"
            ? MqttNativeMutationReply.ParseServiceMutation(data.Span, surface, limits)
            : new MqttRegistryServiceMutationOutcome(status, default, default), static outcome => outcome.Result, target, cancellationToken);

    private ValueTask<T> ExchangeMutationAsync<T>(string requestTopic, ReadOnlyMemory<byte> payload, uint expiry,
        Func<string, ReadOnlyMemory<byte>, T> decode, Func<T, JsonElement> result, RegistryPath target,
        CancellationToken cancellationToken) =>
        ExchangeAsync(requestTopic, payload, expiry, (status, data, token) =>
        {
            var outcome = decode(status, data);
            MqttCatalogOriginExpectation.Validate(result(outcome), target, CatalogOriginExpectation, token);
            MqttCatalogOriginExpectation.ValidateIdentities(result(outcome), target, ExpectedRegistryUri, false, token);
            return ValueTask.FromResult(outcome);
        }, cancellationToken, mutationTarget: target);

    private async ValueTask<T> ExchangeAsync<T>(string requestTopic, ReadOnlyMemory<byte> payload, uint expiry,
        Func<string, ReadOnlyMemory<byte>, CancellationToken, ValueTask<T>> decode, CancellationToken cancellationToken,
        RegistryPath? mutationTarget = null)
    {
        BeginExchange(cancellationToken);
        var sent = false;
        try
        {
            var wire = MqttNativeRequest.Encode(requestTopic, payload.Span, JsonLimits);
            var (frame, correlation) = MqttPublishPacket.EncodeRequest(wire.Topic, _topic, _nextPacketId,
                expiry, wire.Payload, _maxOutboundBytes);
            sent = true;
            await WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            var receipt = await ReadUntilAsync(0x40, cancellationToken).ConfigureAwait(false);
            if (!MqttPubAckPacket.Decode(receipt, _nextPacketId, _maxInboundBytes, _maxUserProperties).Accepted)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The MQTT broker rejected the request publication.");
            }
            AdvancePacketId();

            const int maxReplyDeliveries = 16;
            for (var index = 0; index < maxReplyDeliveries; index++)
            {
                var delivery = await TakeDeliveryAsync(cancellationToken).ConfigureAwait(false);
                if (delivery.PacketIdentifier is { } identifier)
                {
                    await WriteAsync(MqttPubAckPacket.EncodeSuccess(identifier), cancellationToken).ConfigureAwait(false);
                }
                if (!MqttEnvelope.TryValidateReply(delivery.Properties, _topic, correlation, delivery.Payload.Length,
                    out var status))
                {
                    continue;
                }
                if (status == "200") { MqttEnvelope.ValidateTransaction(delivery, JsonLimits); }
                return await decode(status!, delivery.Payload, cancellationToken).ConfigureAwait(false);
            }
            throw new FederationException(FederationErrorCode.LimitExceeded, "Too many MQTT deliveries arrived without a matching reply.");
        }
        catch (Exception exception) when (sent && mutationTarget is not null &&
            exception is IOException or SocketException or OperationCanceledException or RegistryException or FederationException)
        {
            _failed = true;
            throw new MqttMutationOutcomeUnknownException(mutationTarget, exception);
        }
        catch
        {
            if (sent) { _failed = true; }
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal async ValueTask PingAsync(CancellationToken cancellationToken)
    {
        BeginExchange(cancellationToken);
        try
        {
            await WriteAsync(new byte[] { 0xc0, 0 }, cancellationToken).ConfigureAwait(false);
            var frame = await ReadUntilAsync(0xd0, cancellationToken).ConfigureAwait(false);
            if (frame.Length != 2 || frame[1] != 0)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "The MQTT PINGRESP must be empty.");
            }
        }
        catch
        {
            _failed = true;
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private void BeginExchange(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _busy, 1) != 0)
        {
            throw new InvalidOperationException("The MQTT short-read session already has an active exchange.");
        }
        if (_failed)
        {
            Volatile.Write(ref _busy, 0);
            throw new InvalidOperationException("The MQTT session can no longer process exchanges.");
        }
    }

    private void AdvancePacketId() => _nextPacketId = _nextPacketId == ushort.MaxValue ? (ushort)1 : (ushort)(_nextPacketId + 1);

    private async ValueTask<MqttPublishPacket> TakeDeliveryAsync(CancellationToken cancellationToken)
    {
        if (_pending is { } pending)
        {
            _pending = null;
            return pending;
        }
        var frame = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return DecodeDelivery(frame);
    }

    private async ValueTask<byte[]> ReadUntilAsync(byte expectedHeader, CancellationToken cancellationToken)
    {
        // Receive Maximum is one; defer the single early QoS 1 delivery until the outstanding ACK arrives.
        // A broker can also interleave QoS 0 deliveries, which are not xRegistry requests.
        const int maxInterleavedPackets = 16;
        for (var index = 0; index <= maxInterleavedPackets; index++)
        {
            var frame = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (frame[0] == expectedHeader) { return frame; }
            var early = DecodeDelivery(frame);
            if (early.Properties.QualityOfService == 0) { continue; }
            if (_pending is not null)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, "The MQTT broker exceeded the advertised Receive Maximum.");
            }
            _pending = early;
        }
        throw new FederationException(FederationErrorCode.LimitExceeded, "Too many MQTT packets arrived before the expected acknowledgment.");
    }

    private MqttPublishPacket DecodeDelivery(byte[] frame)
    {
        var received = Stopwatch.GetTimestamp();
        var packet = MqttPublishPacket.Decode(frame, _maxInboundBytes, _maxUserProperties) with { ReceivedTimestamp = received };
        if (packet.Properties.QualityOfService > 1 || packet.Properties.Topic != _topic &&
            !(_serveRegistry && packet.Properties.Topic.StartsWith(_topic + "/", StringComparison.Ordinal)))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, "The MQTT delivery does not match the selected subscription.");
        }
        return packet;
    }

    private async ValueTask<byte[]> ReadAsync(CancellationToken cancellationToken)
    {
        var frame = await MqttPacketStream.ReadAsync(_stream, _maxInboundBytes, cancellationToken).ConfigureAwait(false);
        if (frame is null || frame[0] == 0xe0)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The MQTT broker disconnected.");
        }
        return frame;
    }

    private async ValueTask WriteAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
    {
        if (frame.Length > _maxOutboundBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The MQTT packet exceeds the broker's packet limit.");
        }
        await _stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
