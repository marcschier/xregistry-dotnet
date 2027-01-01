// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;

namespace XRegistry.Federation;

public sealed partial class HttpsDeploymentReceiver
{
    internal async ValueTask<bool> HasMqttGrantAsync(string brokerIdentity, string requestTopic,
        HttpsDeploymentGrantHandle grant, CancellationToken cancellationToken) =>
        !Volatile.Read(ref _restoreInvalidationPending) &&
        await FindMqttBindingAsync(brokerIdentity, requestTopic, cancellationToken).ConfigureAwait(false) is { } binding &&
        binding.Owner.GrantId == grant.Id && binding.Owner.GrantGeneration == grant.Generation;

    // The verified broker session supplies the identity and packet ID. The callback writes the reply without waiting for PUBACK.
    internal async ValueTask<bool> DispatchMqttAsync(MqttPublishPacket delivery, string brokerIdentity,
        ushort replyPacketIdentifier, int maxReplyPacketBytes,
        Func<DeploymentStageOwner, CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> publishReply, TimeSpan elapsedSinceDelivery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(resolveCaller);
        ArgumentNullException.ThrowIfNull(publishReply);
        ArgumentOutOfRangeException.ThrowIfZero(replyPacketIdentifier);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReplyPacketBytes, 2);
        var started = _clock.GetTimestamp();
        cancellationToken.ThrowIfCancellationRequested();
        var request = delivery.Properties;
        if (Volatile.Read(ref _restoreInvalidationPending) || request.Retain ||
            request.MessageExpiryInterval is not > 0 || RemainingExpiry() == 0)
        {
            return false;
        }

        var active = await FindMqttBindingAsync(brokerIdentity, request.Topic, cancellationToken).ConfigureAwait(false);
        if (active is not { } binding ||
            !MqttDeploymentRequest.IsAdmitted(request, binding.Topics.Request, binding.Topics.Reply))
        {
            return false;
        }
        var caller = await resolveCaller(binding.Owner, cancellationToken).ConfigureAwait(false);
        if (caller is null || !caller.Identities.Any(static identity => identity.IsAuthenticated) || RemainingExpiry() == 0)
        {
            return false;
        }

        DeploymentRequest? operation = null;
        byte[]? body = null;
        try
        {
            // The control budget bounds allocation. Only after resolving an authorized live stage
            // may we compare the offset, descriptor and grant-specific chunk limit, in that order.
            operation = MqttDeploymentRequest.Decode(delivery.Payload.Span, _controlLimits, _controlLimits.MaxBytes);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "invalid_request" or "unsupported_operation" or "limit_exceeded")
        {
            body = HttpsDeploymentResponse.EncodeMqtt(Error(exception.Diagnostic.Code),
                MqttReplyLimits(binding.Topics.Reply, maxReplyPacketBytes));
        }
        if (operation is not null)
        {
            var handle = new HttpsDeploymentGrantHandle(binding.Owner.GrantId, binding.Owner.GrantGeneration);
            body = await ExecuteMqttAsync(operation, caller, binding.Owner.Principal, handle, binding.Topics.Reply,
                maxReplyPacketBytes, cancellationToken).ConfigureAwait(false);
        }

        await _stageGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_restoreInvalidationPending ||
                await FindMqttBindingAsync(brokerIdentity, request.Topic, cancellationToken).ConfigureAwait(false) != binding)
            {
                return false;
            }
            var remaining = RemainingExpiry();
            if (remaining == 0) { return false; }
            var frame = MqttPublishPacket.EncodeDeploymentReply(request, binding.Topics.Request, binding.Topics.Reply,
                replyPacketIdentifier, remaining, body ?? throw new InvalidOperationException("No MQTT deployment reply was prepared."),
                maxReplyPacketBytes);
            await publishReply(frame, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _stageGate.Release();
        }

        uint RemainingExpiry()
        {
            var elapsedSeconds = (elapsedSinceDelivery + _clock.GetElapsedTime(started)).Ticks / TimeSpan.TicksPerSecond;
            var advertised = request.MessageExpiryInterval!.Value;
            return elapsedSeconds < advertised ? advertised - (uint)Math.Max(elapsedSeconds, 0) : 0;
        }
    }

    private async ValueTask<(MqttDeploymentTopics Topics, DeploymentStageOwner Owner)?> FindMqttBindingAsync(
        string brokerIdentity, string topic, CancellationToken cancellationToken)
    {
        using var snapshot = await _engine.DeploymentPersistence.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var binding = MqttDeploymentTopics.FindActive(snapshot, brokerIdentity, topic);
        return binding is { } active && active.Owner.Registry == _registry && active.Owner.Binding == _binding ? binding : null;
    }

    private RegistryJsonLimits MqttReplyLimits(string replyTopic, int maxReplyPacketBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxReplyPacketBytes, 2);
        return _controlLimits with
        {
            MaxBytes = MqttPublishPacket.DeploymentReplyPayloadLimit(replyTopic, maxReplyPacketBytes, _controlLimits.MaxBytes)
        };
    }
}
