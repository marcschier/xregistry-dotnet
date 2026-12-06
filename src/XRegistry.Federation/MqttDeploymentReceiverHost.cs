// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;

namespace XRegistry.Federation;

/// <summary>Connection settings for an explicit MQTT deployment receiver subscription.</summary>
public sealed record MqttDeploymentReceiverConnection(Uri Broker, string ClientId, string RequestTopic, string UserName)
{
    /// <summary>Gets the optional private trust root for the broker connection.</summary>
    public X509Certificate2? TrustRoot { get; init; }

    /// <summary>Gets the maximum duration of a connection or operation.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the maximum complete MQTT packet size.</summary>
    public int MaxPacketBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Gets the requested MQTT keepalive in seconds.</summary>
    public ushort KeepAliveSeconds { get; init; } = 30;
}

/// <summary>Hosts one provisioned MQTT deployment grant on an authenticated broker connection.</summary>
/// <remarks>Configure broker ACLs for the exact topic pair and separate sender and receiver identities.
/// The host cannot verify or replace those ACLs. The caller retains ownership of the deployment receiver.</remarks>
public sealed class MqttDeploymentReceiverHost : IAsyncDisposable
{
    private readonly HttpsDeploymentReceiver _receiver;
    private readonly string _brokerIdentity;
    private readonly HttpsDeploymentGrantHandle _grant;
    private readonly Func<CancellationToken, ValueTask<ClaimsPrincipal?>> _resolveCaller;
    private readonly Stream _connection;
    private readonly MqttShortReadSession _session;
    private readonly TimeSpan _timeout;
    private int _disposed;

    private MqttDeploymentReceiverHost(HttpsDeploymentReceiver receiver, string brokerIdentity, HttpsDeploymentGrantHandle grant,
        Func<CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller, Stream connection, MqttShortReadSession session, TimeSpan timeout)
    {
        _receiver = receiver;
        _brokerIdentity = brokerIdentity;
        _grant = grant;
        _resolveCaller = resolveCaller;
        _connection = connection;
        _session = session;
        _timeout = timeout;
    }

    /// <summary>Reserves the two exact topics and creates their configuration-owned deployment grant atomically.</summary>
    /// <remarks>Use the same canonical broker endpoint when provisioning and connecting. Revoking the grant
    /// disables the topic mapping but does not permit topic reuse.</remarks>
    public static ValueTask<HttpsDeploymentGrantHandle> ProvisionGrantAsync(HttpsDeploymentReceiver receiver,
        Uri broker, string requestTopic, string replyTopic, HttpsDeploymentGrantOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        return receiver.ProvisionMqttGrantAsync(options,
            new(MqttDeploymentTopics.BrokerEndpointIdentity(broker), requestTopic, replyTopic), cancellationToken);
    }

    /// <summary>Connects and subscribes using the configured receiver credentials and exact active grant generation.</summary>
    /// <remarks>The callback supplies the authenticated application caller for this grant, not the broker
    /// identity or a value from the delivered message. The password remains caller-owned.</remarks>
    public static async ValueTask<MqttDeploymentReceiverHost> OpenAsync(HttpsDeploymentReceiver receiver,
        MqttDeploymentReceiverConnection options, HttpsDeploymentGrantHandle grant, ReadOnlyMemory<byte> password,
        Func<CancellationToken, ValueTask<ClaimsPrincipal?>> resolveCaller, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(resolveCaller);
        var brokerIdentity = MqttDeploymentTopics.BrokerEndpointIdentity(options.Broker);
        if (!await receiver.HasMqttGrantAsync(brokerIdentity, options.RequestTopic, grant, cancellationToken).ConfigureAwait(false))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied, "The MQTT subscription does not identify an active deployment grant.");
        }
        var (connection, session) = await MqttShortReadSession.OpenAuthenticatedDeploymentAsync(options.Broker, options.ClientId,
            options.RequestTopic, new(options.UserName, password), options.Timeout, options.TrustRoot, options.MaxPacketBytes,
            options.KeepAliveSeconds, cancellationToken).ConfigureAwait(false);
        return new(receiver, brokerIdentity, grant, resolveCaller, connection, session, options.Timeout);
    }

    /// <summary>Gets the negotiated interval for idle keepalive scheduling.</summary>
    public ushort KeepAliveSeconds => _session.Limits.KeepAliveSeconds;

    /// <summary>Processes one delivery, reporting transport acknowledgment and reply publication separately.</summary>
    public async ValueTask<(bool Acknowledged, bool Replied)> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = StartOperation(cancellationToken);
        return await _session.ProcessNextDeploymentAsync(_receiver, _brokerIdentity,
            (owner, token) => owner.GrantId == _grant.Id && owner.GrantGeneration == _grant.Generation
                ? _resolveCaller(token) : ValueTask.FromResult<ClaimsPrincipal?>(null), lifetime.Token).ConfigureAwait(false);
    }

    /// <summary>Sends a keepalive ping. Do not call concurrently with delivery processing.</summary>
    public async ValueTask PingAsync(CancellationToken cancellationToken = default)
    {
        using var lifetime = StartOperation(cancellationToken);
        await _session.PingAsync(lifetime.Token).ConfigureAwait(false);
    }

    /// <summary>Closes this broker connection without disposing the deployment receiver.</summary>
    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? _connection.DisposeAsync() : ValueTask.CompletedTask;

    private CancellationTokenSource StartOperation(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var keepAlive = TimeSpan.FromSeconds(KeepAliveSeconds);
        lifetime.CancelAfter(keepAlive > TimeSpan.Zero && keepAlive < _timeout ? keepAlive : _timeout);
        return lifetime;
    }

}
