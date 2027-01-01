// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography.X509Certificates;

namespace XRegistry.Federation;

/// <summary>Reports what the host sent for one MQTT delivery, not whether the requester received it.</summary>
/// <param name="Acknowledged">Whether the host acknowledged the incoming QoS 1 delivery.</param>
/// <param name="Replied">Whether the broker acknowledged the outgoing reply publication.</param>
/// <param name="ReplyLimitExceeded">Whether the full packet limit prevented an application reply.</param>
public sealed record MqttRegistryDeliveryOutcome(bool Acknowledged, bool Replied, bool ReplyLimitExceeded);

/// <summary>Serves MQTT reads and explicitly enabled exact-Version deletion.</summary>
/// <remarks>The host must authorize the configured broker and enforce request and reply topic ACLs at the broker.
/// MQTT delivery metadata does not authenticate the original publisher. Reserve the full topic-base subtree
/// for this Registry view and authorize the configured response topics separately.</remarks>
public sealed class MqttRegistryReadHost : IAsyncDisposable
{
    private readonly Stream _connection;
    private readonly MqttShortReadSession _session;
    private readonly IFederationReadSource _source;
    private readonly Func<string, CancellationToken, ValueTask<bool>> _authorizeReply;
    private readonly Func<NativeRegistryContext, string> _originLabel;
    private readonly Func<string, NativeRegistryContext, bool>? _discloseRegistryUri;
    private readonly RegistryJsonLimits _jsonLimits;
    private readonly TimeSpan _timeout;
    private readonly bool _enableNativeModelReads;
    private readonly bool _enableNativeDocumentViewCollections;
    private readonly MqttVersionDeletion? _versionDeletion;
    private readonly Uri _broker;
    private readonly MqttPaginationRoute? _pagination;
    private int _disposed;

    private MqttRegistryReadHost(Stream connection, MqttShortReadSession session, IFederationReadSource source,
        Func<string, CancellationToken, ValueTask<bool>> authorizeReply, Func<NativeRegistryContext, string> originLabel,
        RegistryJsonLimits jsonLimits, TimeSpan timeout, bool enableNativeModelReads, bool enableNativeDocumentViewCollections,
        MqttVersionDeletion? versionDeletion, Uri broker, MqttPaginationRoute? pagination,
        Func<string, NativeRegistryContext, bool>? discloseRegistryUri)
    {
        _connection = connection;
        _session = session;
        _source = source;
        _authorizeReply = authorizeReply;
        _originLabel = originLabel;
        _discloseRegistryUri = discloseRegistryUri;
        _jsonLimits = jsonLimits;
        _timeout = timeout;
        _enableNativeModelReads = enableNativeModelReads;
        _enableNativeDocumentViewCollections = enableNativeDocumentViewCollections;
        _versionDeletion = versionDeletion;
        _broker = broker;
        _pagination = pagination;
    }

    /// <summary>Gets the negotiated interval the caller uses to schedule keepalive while idle.</summary>
    public ushort KeepAliveSeconds => _session.Limits.KeepAliveSeconds;

    /// <summary>Connects to an explicit TLS broker and subscribes to the Registry topic-base subtree at QoS 1.</summary>
    /// <remarks>The caller retains ownership of <paramref name="source"/> and must keep it available for the host's lifetime.
    /// The source must provide root, model and capability reads. Native model options are opt-in.
    /// Source-backed collections support both API and document views when enabled.
    /// With native document-view collections and <paramref name="pagination"/> both enabled, unpaginated
    /// document-view collection reads also use the Core engine and trusted caller resolver.
    /// If deletion or pagination is enabled, the engine and read source must expose the same authorized Registry.
    /// Pagination also requires native Registry service reads from the same engine.
    /// The optional disclosure policy receives the authorized Response Topic and supplying context.
    /// Without it, Registry identities already disclosed by the source are forwarded in origins.</remarks>
    public static async ValueTask<MqttRegistryReadHost> OpenAsync(Uri broker, string clientId, string requestTopic,
        IFederationReadSource source, Func<string, CancellationToken, ValueTask<bool>> authorizeReply,
        Func<NativeRegistryContext, string> originLabel, X509Certificate2? trustRoot = null, TimeSpan? timeout = null,
        RegistryJsonLimits? jsonLimits = null, int maxPacketBytes = 4 * 1024 * 1024, ushort keepAliveSeconds = 30,
        bool enableNativeModelReads = false, bool enableNativeDocumentViewCollections = true,
        MqttVersionDeletion? versionDeletion = null, MqttRegistryPagination? pagination = null,
        MqttConnectCredentials? credentials = null, Func<string, NativeRegistryContext, bool>? discloseRegistryUri = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(authorizeReply);
        ArgumentNullException.ThrowIfNull(originLabel);
        credentials?.Validate();
        if (!enableNativeDocumentViewCollections && versionDeletion?.EnableRegistryServiceReads != true &&
            source.Capabilities is { ValueKind: System.Text.Json.JsonValueKind.Object } profile &&
            FederationCapabilities.GetResolutionOwner(profile) == FederationResolutionOwner.Producer)
        {
            throw new ArgumentException("A producer-resolved MQTT view must serve collection reads.",
                nameof(enableNativeDocumentViewCollections));
        }
        if (versionDeletion is not null)
        {
            ArgumentNullException.ThrowIfNull(versionDeletion.Engine);
            ArgumentNullException.ThrowIfNull(versionDeletion.ResolveCaller);
            if (versionDeletion.EnableMetadataWrites && !versionDeletion.EnableMetadataReads)
            {
                throw new ArgumentException("Exact-Version metadata writes require the corresponding native read route.",
                    nameof(versionDeletion));
            }
            if ((versionDeletion.EnableDocumentWrites || versionDeletion.EnableDocumentMetadataWrites) &&
                !versionDeletion.EnableDocumentReads)
            {
                throw new ArgumentException("Exact-Version Document writes require the corresponding native read route.",
                    nameof(versionDeletion));
            }
            if (versionDeletion.EnableResourceReads && !versionDeletion.EnableMetadataReads && !versionDeletion.EnableDocumentReads)
            {
                throw new ArgumentException("Resource reads require a corresponding native Version read route.",
                    nameof(versionDeletion));
            }
            if ((versionDeletion.EnableResourceUpsert || versionDeletion.EnableResourceMutations || versionDeletion.EnableMetaMutations) &&
                !versionDeletion.EnableResourceReads)
            {
                throw new ArgumentException("Resource mutations require native reads of the affected Resources and Versions.",
                    nameof(versionDeletion));
            }
            if (versionDeletion.EnableGroupReads && !(versionDeletion.EnableResourceReads &&
                versionDeletion.EnableMetadataReads && versionDeletion.EnableDocumentReads))
            {
                throw new ArgumentException("Group reads require Resource reads and both Version read types.", nameof(versionDeletion));
            }
            if (versionDeletion.EnableRegistryReads && !versionDeletion.EnableGroupReads)
            {
                throw new ArgumentException("Registry reads require the native Group and collection routes.", nameof(versionDeletion));
            }
            if (versionDeletion.EnableRegistryServiceReads && !versionDeletion.EnableRegistryReads)
            {
                throw new ArgumentException("Registry service reads require the native Registry-root route.", nameof(versionDeletion));
            }
            if ((versionDeletion.EnableModelSourceMutation || versionDeletion.EnableCapabilityMutations) &&
                !versionDeletion.EnableRegistryServiceReads)
            {
                throw new ArgumentException("Service mutations require native Registry service reads.", nameof(versionDeletion));
            }
            if ((versionDeletion.EnableGroupMutations || versionDeletion.EnableCollectionMutations) && !versionDeletion.EnableGroupReads ||
                versionDeletion.EnableRegistryMutations && !versionDeletion.EnableRegistryReads)
            {
                throw new ArgumentException("Group and Registry-root mutations require the corresponding native read routes.",
                    nameof(versionDeletion));
            }
            if (!versionDeletion.EnableRegistryServiceReads &&
                (versionDeletion.EnableDocumentReads || versionDeletion.EnableMetadataReads) &&
                source.Capabilities is { ValueKind: System.Text.Json.JsonValueKind.Object } capabilities &&
                FederationCapabilities.GetResolutionOwner(capabilities) == FederationResolutionOwner.Producer)
            {
                throw new ArgumentException("A producer-resolved source cannot delegate its reads to local Core routes.",
                    nameof(versionDeletion));
            }
        }
        MqttPaginationRoute? paginationRoute = null;
        if (pagination is not null)
        {
            ArgumentNullException.ThrowIfNull(pagination.Engine);
            ArgumentNullException.ThrowIfNull(pagination.ResolveCaller);
            if (versionDeletion?.EnableRegistryServiceReads != true || !ReferenceEquals(versionDeletion.Engine, pagination.Engine))
            {
                throw new ArgumentException("Pagination requires native capability reads from the same Registry engine.",
                    nameof(pagination));
            }
            paginationRoute = new(new MqttNativePagination(pagination.Engine, pagination.RetainSinglePageCursor), pagination.ResolveCaller);
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPacketBytes, 64);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPacketBytes, 268_435_460);
        var limits = jsonLimits ?? new();
        limits.Validate();
        var duration = timeout ?? TimeSpan.FromSeconds(30);
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }
        cancellationToken.ThrowIfCancellationRequested();
        _ = MqttSubscribePacket.Encode(requestTopic, 1, maxPacketBytes, serveRegistry: true);
        _ = MqttConnectHandshake.Encode(clientId, keepAliveSeconds, maxPacketBytes);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(duration);
        var stream = await MqttTlsConnection.ConnectAsync(broker, duration, trustRoot, lifetime.Token).ConfigureAwait(false);
        try
        {
            var session = await MqttShortReadSession.OpenAsync(stream, clientId, requestTopic, keepAliveSeconds,
                maxPacketBytes, maxPacketBytes, 64, lifetime.Token, credentials, serveRegistry: true).ConfigureAwait(false);
            return new(stream, session, source, authorizeReply, originLabel, limits, duration,
                enableNativeModelReads, enableNativeDocumentViewCollections, versionDeletion, broker, paginationRoute,
                discloseRegistryUri);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Processes one delivery, authorizing its Response Topic before accessing Registry data.</summary>
    public async ValueTask<MqttRegistryDeliveryOutcome> ProcessNextAsync(uint replyExpiry,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentOutOfRangeException.ThrowIfZero(replyExpiry);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(ExchangeTimeout());
        var result = await _session.ProcessNextAsync(replyExpiry, _jsonLimits, _jsonLimits, _authorizeReply,
            _source, _originLabel, lifetime.Token, _enableNativeModelReads, _enableNativeDocumentViewCollections,
            _versionDeletion, _broker, _pagination, _discloseRegistryUri)
            .ConfigureAwait(false);
        return new(result.Acknowledgment is not null, result.Reply is not null, result.ReplyLimitExceeded);
    }

    /// <summary>Sends a keepalive ping. Do not call concurrently with delivery processing.</summary>
    public async ValueTask PingAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(ExchangeTimeout());
        await _session.PingAsync(lifetime.Token).ConfigureAwait(false);
    }

    private TimeSpan ExchangeTimeout() => KeepAliveSeconds != 0 && TimeSpan.FromSeconds(KeepAliveSeconds) < _timeout
        ? TimeSpan.FromSeconds(KeepAliveSeconds) : _timeout;

    /// <summary>Closes the broker connection without disposing the caller's Registry source.</summary>
    public ValueTask DisposeAsync() =>
        Interlocked.Exchange(ref _disposed, 1) == 0 ? _connection.DisposeAsync() : ValueTask.CompletedTask;
}
