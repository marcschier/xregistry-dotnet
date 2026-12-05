// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>Connection settings for one configured MQTT deployment topic pair.</summary>
public sealed record MqttDeploymentSenderConnection(Uri Broker, string ClientId, string RequestTopic, string ReplyTopic, string UserName)
{
    /// <summary>Gets the optional private trust root for the broker connection.</summary>
    public X509Certificate2? TrustRoot { get; init; }

    /// <summary>Gets the maximum duration of a connection or operation.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the requested MQTT keepalive in seconds.</summary>
    public ushort KeepAliveSeconds { get; init; } = 30;

    /// <summary>Gets the maximum complete MQTT packet size.</summary>
    public int MaxPacketBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Gets the expiry in seconds attached to each request.</summary>
    public uint RequestExpirySeconds { get; init; } = 30;
}

/// <summary>Runs explicit deployment batches for one configured MQTT broker, topic pair, and grant generation.</summary>
/// <remarks>Use sender-specific broker credentials and configure ACLs for the exact topic pair.
/// After a broker session fails, open a new sender with the same configuration and journal to recover.
/// Do not share the journal with another active sender for the same destination and grant.</remarks>
public sealed class MqttDeploymentSender : IDisposable
{
    private readonly HttpsDeploymentSender _runner;

    private MqttDeploymentSender(HttpsDeploymentSender runner) => _runner = runner;

    /// <summary>Connects and subscribes to the exact reply topic before a batch sends requests.</summary>
    /// <remarks>The grant identity is a stable non-secret identifier for this grant incarnation.
    /// The password remains caller-owned and is not retained by the sender.</remarks>
    public static async ValueTask<MqttDeploymentSender> OpenAsync(MqttDeploymentSenderConnection options,
        ReadOnlyMemory<byte> password, string journalDirectory, string grantIdentity,
        Func<string, JsonElement, JsonElement, bool> equivalentValue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(journalDirectory);
        ArgumentNullException.ThrowIfNull(equivalentValue);
        ArgumentOutOfRangeException.ThrowIfZero(options.RequestExpirySeconds);
        HttpsDeploymentSender.ValidateGrantIdentity(grantIdentity);
        var topics = new MqttDeploymentTopics(MqttDeploymentTopics.BrokerEndpointIdentity(options.Broker),
            options.RequestTopic, options.ReplyTopic);
        topics.Validate();
        var (connection, session) = await MqttShortReadSession.OpenAuthenticatedDeploymentAsync(options.Broker, options.ClientId,
            options.ReplyTopic, new(options.UserName, password), options.Timeout, options.TrustRoot, options.MaxPacketBytes,
            options.KeepAliveSeconds, cancellationToken).ConfigureAwait(false);
        try
        {
            var keepAlive = TimeSpan.FromSeconds(session.Limits.KeepAliveSeconds);
            var operationTimeout = keepAlive > TimeSpan.Zero && keepAlive < options.Timeout ? keepAlive : options.Timeout;
            return new(new(() => new(connection, session, topics, new(), 64 * 1024, operationTimeout, options.RequestExpirySeconds),
                journalDirectory, grantIdentity, equivalentValue));
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Runs one batch of explicit Version mappings. Concurrent calls are rejected.</summary>
    public ValueTask<HttpsDeploymentBatchResult> RunAsync(IReadOnlyList<HttpsDeploymentMapping> mappings,
        CancellationToken cancellationToken = default) => _runner.RunAsync(mappings, cancellationToken);

    /// <summary>Closes this broker connection after the active batch, if any, has finished.</summary>
    public void Dispose() => _runner.Dispose();
}
