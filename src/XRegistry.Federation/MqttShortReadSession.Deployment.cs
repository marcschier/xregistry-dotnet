// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace XRegistry.Federation;

internal sealed class MqttDeploymentCommitUnknownException(HttpsDeploymentReply.Stage stage, Exception cause) :
    IOException("The MQTT deployment commit has no usable outcome. Recover the exact stage and target before another attempt.", cause)
{
    internal HttpsDeploymentReply.Stage Stage { get; } = stage;
}

internal sealed partial class MqttShortReadSession
{
    private HttpsDeploymentReply.Limits? _deploymentLimits;
    private string? _deploymentRequestTopic;

    internal bool IsDeploymentSubscription(string topic) => _deployment && _topic == topic;

    internal int DeploymentRequestPayloadLimit(string requestTopic, int maxControlBytes) =>
        MqttPublishPacket.DeploymentRequestPayloadLimit(requestTopic, _topic, _maxOutboundBytes, maxControlBytes);

    internal static async ValueTask<(Stream Connection, MqttShortReadSession Session)> OpenAuthenticatedDeploymentAsync(
        Uri broker, string clientId, string subscriptionTopic, MqttConnectCredentials credentials, TimeSpan timeout,
        X509Certificate2? trustRoot, int maxPacketBytes, ushort keepAliveSeconds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        credentials.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPacketBytes, 268_435_460);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        _ = MqttSubscribePacket.Encode(subscriptionTopic, 1, maxPacketBytes, retainAsPublished: true);
        _ = MqttConnectHandshake.Encode(clientId, keepAliveSeconds, maxPacketBytes);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(timeout);
        var stream = await MqttTlsConnection.ConnectAsync(broker, timeout, trustRoot, lifetime.Token).ConfigureAwait(false);
        try
        {
            var session = await OpenCoreAsync(stream, clientId, subscriptionTopic, keepAliveSeconds, maxPacketBytes,
                maxPacketBytes, 64, deployment: true, credentials, lifetime.Token).ConfigureAwait(false);
            return (stream, session);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async ValueTask<HttpsDeploymentReply> RequestDeploymentAsync(string requestTopic, DeploymentRequest request,
        uint expiry, RegistryJsonLimits limits, int maxChunkBytes, HttpsDeploymentReply.Stage? commitStage,
        Func<CancellationToken, ValueTask>? beforeCommit, CancellationToken cancellationToken)
    {
        if (!_deployment) { throw new InvalidOperationException("The session is not subscribed for MQTT deployment."); }
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        ArgumentOutOfRangeException.ThrowIfZero(expiry);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChunkBytes, 1);
        if (request is DeploymentRequest.Commit commit &&
            (commitStage is null || commitStage.Id != commit.Stage || commitStage.NextOffset != (commitStage.Descriptor?.Size ?? 0) ||
             beforeCommit is null))
        {
            throw new InvalidOperationException("MQTT deployment commit requires a complete inspected stage and a durable attempt callback.");
        }

        BeginExchange(cancellationToken);
        var sent = false;
        try
        {
            if (_deploymentRequestTopic is not null && requestTopic != _deploymentRequestTopic)
            {
                throw new InvalidOperationException("The MQTT deployment session is pinned to one request topic.");
            }
            if (request is DeploymentRequest.Limits) { _deploymentLimits = null; }
            else if (_deploymentLimits is null)
            {
                throw new InvalidOperationException("The destination must confirm its MQTT deployment limits first.");
            }
            var control = _deploymentLimits is { } confirmed
                ? limits with { MaxBytes = (int)Math.Min((ulong)limits.MaxBytes, confirmed.MaxControlBytes) } : limits;
            if (_deploymentLimits is { } bounds)
            {
                maxChunkBytes = (int)Math.Min((ulong)maxChunkBytes, bounds.MaxChunkBytes);
                if (request is DeploymentRequest.Begin { Descriptor.Size: var size } && size > bounds.MaxDocumentBytes)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded, "The Document exceeds the confirmed deployment limit.");
                }
            }
            var payload = MqttDeploymentRequest.Encode(request, control, maxChunkBytes);
            var (frame, correlation) = MqttPublishPacket.EncodeDeploymentRequest(requestTopic, _topic, _nextPacketId,
                expiry, payload, _maxOutboundBytes);
            _deploymentRequestTopic ??= requestTopic;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(expiry, 4_294_967U)));
            if (request is DeploymentRequest.Commit)
            {
                await beforeCommit!(deadline.Token).ConfigureAwait(false);
            }
            deadline.Token.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            sent = true;
            await WriteAsync(frame, deadline.Token).ConfigureAwait(false);
            var receipt = await ReadUntilAsync(0x40, deadline.Token).ConfigureAwait(false);
            if (!MqttPubAckPacket.Decode(receipt, _nextPacketId, _maxInboundBytes, _maxUserProperties).Accepted)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The MQTT broker rejected the deployment request.");
            }
            AdvancePacketId();

            const int maxReplyDeliveries = 16;
            for (var index = 0; index < maxReplyDeliveries; index++)
            {
                var delivery = await TakeDeliveryAsync(deadline.Token).ConfigureAwait(false);
                if (delivery.PacketIdentifier is { } identifier)
                {
                    await WriteAsync(MqttPubAckPacket.EncodeSuccess(identifier), deadline.Token).ConfigureAwait(false);
                }
                var elapsed = Stopwatch.GetElapsedTime(started, delivery.ReceivedTimestamp).Ticks / TimeSpan.TicksPerSecond;
                var remaining = elapsed < expiry ? expiry - (uint)Math.Max(elapsed, 0) : 0;
                if (!MqttDeploymentReply.MatchesExchange(delivery.Properties, _topic, correlation, remaining))
                {
                    continue;
                }
                var reply = HttpsDeploymentReply.DecodeMqtt(request, delivery.Payload.Span, control, commitStage);
                // A duplicate delivery can fail after another delivery committed. A stale token cannot become valid again.
                if (request is DeploymentRequest.Commit && reply is HttpsDeploymentReply.Error { Code: not "stale_precondition" })
                {
                    continue;
                }
                if (request is DeploymentRequest.Limits && reply is HttpsDeploymentReply.Limits admitted)
                {
                    _deploymentLimits = admitted;
                }
                return reply;
            }
            throw new FederationException(FederationErrorCode.LimitExceeded, "No usable MQTT deployment reply arrived within the delivery budget.");
        }
        catch (Exception exception) when (sent && request is DeploymentRequest.Commit &&
            exception is IOException or SocketException or OperationCanceledException or RegistryException or FederationException)
        {
            _failed = true;
            throw new MqttDeploymentCommitUnknownException(commitStage!, exception);
        }
        catch
        {
            if (sent) { _failed = true; }
            throw;
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
}
