// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;
using Opc.Ua.Client;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Owns a discovered, caller-approved OPC UA Session and its selected Registry root.</summary>
public sealed class OpcUaSessionConnection : IAsyncDisposable
{
    /// <summary>The default connection-lifetime limit for remembered event Subscription IDs.</summary>
    public const int DefaultMaxRememberedEventSubscriptionIds = 65_536;

    private OpcUaSessionConnection(ManagedSession session, OpcUaSessionAdapter adapter,
        OpcUaRegistryReader reader, NodeId registryRoot, string specVersion, string serverApplicationUri,
        OpcUaEventSubscriptionEngineFactory eventSubscriptionEngine, OpcUaFederationTarget target, NodeId verifiedSessionId)
    {
        Session = session;
        Adapter = adapter;
        Reader = reader;
        RegistryRoot = registryRoot;
        SpecVersion = specVersion;
        ServerApplicationUri = serverApplicationUri;
        EventSubscriptionEngine = eventSubscriptionEngine;
        Target = target;
        VerifiedSessionId = verifiedSessionId;
    }

    /// <summary>The connected OPC UA client Session.</summary>
    public ManagedSession Session { get; }
    /// <summary>The OPC UA 2.0.1 service adapter.</summary>
    public OpcUaSessionAdapter Adapter { get; }
    /// <summary>The bounded protocol-level Registry reader.</summary>
    public OpcUaRegistryReader Reader { get; }
    /// <summary>The advertisement's Registry root mapped to this Session's NamespaceArray.</summary>
    public NodeId RegistryRoot { get; }
    /// <summary>The validated Core SpecVersion reported by the selected Registry.</summary>
    public string SpecVersion { get; }
    /// <summary>The exact Application URI of the connected Server.</summary>
    public string ServerApplicationUri { get; }
    /// <summary>Unresolved Publish responses ignored for IDs remembered by this connection.</summary>
    public long IgnoredEventSubscriptionPublishResponses => EventSubscriptionEngine.IgnoredResponses;
    internal OpcUaEventSubscriptionEngineFactory EventSubscriptionEngine { get; }
    internal OpcUaFederationTarget Target { get; }
    internal NodeId VerifiedSessionId { get; }

    /// <summary>Checks enabled capabilities and caller-specific indicators without dispatching a mutation.</summary>
    /// <remarks>Supply the mapped Variable, File or Method owner. For label operations supply the entity,
    /// not its label container. A positive observation is not a grant; the Server rechecks each write.</remarks>
    public async ValueTask<bool> CanWriteAsync(NodeId target, OpcUaWriteOperation operation,
        CancellationToken cancellationToken = default)
    {
        if (target.IsNull) { throw new ArgumentException("A mapped target is required.", nameof(target)); }
        if (!Enum.IsDefined(operation)) { throw new ArgumentOutOfRangeException(nameof(operation)); }
        cancellationToken.ThrowIfCancellationRequested();
        if (Session.SessionId != VerifiedSessionId)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The verified Registry Session has changed.");
        }
        if (Session.Endpoint?.SecurityMode != MessageSecurityMode.SignAndEncrypt) { return false; }
        try
        {
            using var capabilities = await Reader.ReadCapabilitiesAsync(RegistryRoot, cancellationToken).ConfigureAwait(false);
            return await Adapter.CanWriteAsync(target, operation, capabilities.RootElement, VerifiedSessionId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FederationException error) when (error.Code is FederationErrorCode.PolicyDenied or FederationErrorCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>Discovers endpoints, applies caller policy, connects, maps the root, and checks Core version.</summary>
    public static ValueTask<OpcUaSessionConnection> OpenAsync(OpcUaFederationTarget target,
        ApplicationConfiguration configuration, ITelemetryContext telemetry, IUserIdentity userIdentity,
        NodeId registryType, Func<EndpointDescription, bool> isPermitted,
        Func<string, bool> isSupportedTransportProfile, Func<string, bool> isSupportedSpecVersion,
        CancellationToken cancellationToken = default) =>
        OpenAsync(target, configuration, telemetry, userIdentity, registryType, isPermitted,
            isSupportedTransportProfile, isSupportedSpecVersion, DefaultMaxRememberedEventSubscriptionIds,
            cancellationToken);

    /// <summary>Opens a Session with an explicit limit on remembered event Subscription IDs.</summary>
    public static async ValueTask<OpcUaSessionConnection> OpenAsync(OpcUaFederationTarget target,
        ApplicationConfiguration configuration, ITelemetryContext telemetry, IUserIdentity userIdentity,
        NodeId registryType, Func<EndpointDescription, bool> isPermitted,
        Func<string, bool> isSupportedTransportProfile, Func<string, bool> isSupportedSpecVersion,
        int maxRememberedEventSubscriptionIds, CancellationToken cancellationToken = default) =>
        await OpenAsync(target, configuration, telemetry, userIdentity, registryType, isPermitted,
            isSupportedTransportProfile, isSupportedSpecVersion, maxRememberedEventSubscriptionIds, null,
            cancellationToken).ConfigureAwait(false);

    /// <summary>Opens a Session with an explicit ResourceUrl mapping and remembered Subscription ID limit.</summary>
    public static async ValueTask<OpcUaSessionConnection> OpenAsync(OpcUaFederationTarget target,
        ApplicationConfiguration configuration, ITelemetryContext telemetry, IUserIdentity userIdentity,
        NodeId registryType, Func<EndpointDescription, bool> isPermitted,
        Func<string, bool> isSupportedTransportProfile, Func<string, bool> isSupportedSpecVersion,
        int maxRememberedEventSubscriptionIds,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping,
        CancellationToken cancellationToken = default) =>
        await OpenAsync(target, configuration, telemetry, userIdentity, registryType, isPermitted,
            isSupportedTransportProfile, isSupportedSpecVersion, maxRememberedEventSubscriptionIds,
            resourceUrlMapping, null, cancellationToken).ConfigureAwait(false);

    /// <summary>Opens a Session with explicit ResourceUrl and wildcard Property mappings.</summary>
    public static async ValueTask<OpcUaSessionConnection> OpenAsync(OpcUaFederationTarget target,
        ApplicationConfiguration configuration, ITelemetryContext telemetry, IUserIdentity userIdentity,
        NodeId registryType, Func<EndpointDescription, bool> isPermitted,
        Func<string, bool> isSupportedTransportProfile, Func<string, bool> isSupportedSpecVersion,
        int maxRememberedEventSubscriptionIds,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping,
        Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping,
        CancellationToken cancellationToken = default) =>
        await OpenAsync(target, configuration, telemetry, userIdentity, registryType, isPermitted,
            isSupportedTransportProfile, isSupportedSpecVersion, maxRememberedEventSubscriptionIds,
            resourceUrlMapping, wildcardPropertyMapping, null, cancellationToken).ConfigureAwait(false);

    /// <summary>Opens a Session with explicit wildcard and binding-name domain Property mappings.</summary>
    public static ValueTask<OpcUaSessionConnection> OpenAsync(OpcUaFederationTarget target,
        ApplicationConfiguration configuration, ITelemetryContext telemetry, IUserIdentity userIdentity,
        NodeId registryType, Func<EndpointDescription, bool> isPermitted,
        Func<string, bool> isSupportedTransportProfile, Func<string, bool> isSupportedSpecVersion,
        int maxRememberedEventSubscriptionIds,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping,
        Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping,
        Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping,
        CancellationToken cancellationToken = default) =>
        OpenAsync(target, configuration, telemetry, userIdentity, registryType, isPermitted,
            isSupportedTransportProfile, isSupportedSpecVersion, maxRememberedEventSubscriptionIds,
            resourceUrlMapping, wildcardPropertyMapping, bindingNameDomainMapping,
            modelSourceProperty: null, cancellationToken: cancellationToken);

    /// <summary>Opens a Session with explicit domain mappings, including the optional authored ModelSource Property.</summary>
    public static async ValueTask<OpcUaSessionConnection> OpenAsync(OpcUaFederationTarget target,
        ApplicationConfiguration configuration, ITelemetryContext telemetry, IUserIdentity userIdentity,
        NodeId registryType, Func<EndpointDescription, bool> isPermitted,
        Func<string, bool> isSupportedTransportProfile, Func<string, bool> isSupportedSpecVersion,
        int maxRememberedEventSubscriptionIds,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping,
        Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping,
        Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping,
        string? modelSourceProperty,
        Func<NodeId, string, NodeId?>? collectionReference = null,
        Func<NodeId, RegistryJson?>? resolvedModelSource = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(userIdentity);
        ArgumentNullException.ThrowIfNull(isPermitted);
        ArgumentNullException.ThrowIfNull(isSupportedTransportProfile);
        ArgumentNullException.ThrowIfNull(isSupportedSpecVersion);
        if (modelSourceProperty is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modelSourceProperty);
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRememberedEventSubscriptionIds);
        cancellationToken.ThrowIfCancellationRequested();

        target.RequireSupportedTransportProfile(isSupportedTransportProfile);
        var endpointUri = new Uri(target.Endpoint);
        if (!ClientChannelManager.DefaultChannelBindings.HasChannelFactory(endpointUri.Scheme))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "No OPC UA client transport factory is registered for the advertised endpoint scheme.");
        }

        using var discovery = await DiscoveryClient.CreateAsync(configuration, endpointUri,
            DiagnosticsMasks.None, cancellationToken).ConfigureAwait(false);
        var endpoints = await discovery.GetEndpointsAsync([], cancellationToken).ConfigureAwait(false);
        var selected = target.SelectEndpoint(endpoints.ToArray() ?? [], isPermitted, isSupportedTransportProfile);
        var serverApplicationUri = selected.Server?.ApplicationUri;
        if (string.IsNullOrEmpty(serverApplicationUri))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected OPC UA endpoint has no Server Application URI.");
        }
        var configuredEndpoint = new ConfiguredEndpoint(null, selected,
            EndpointConfiguration.Create(configuration));
        var eventSubscriptionEngine = new OpcUaEventSubscriptionEngineFactory(maxRememberedEventSubscriptionIds);
        var session = await new ManagedSessionBuilder(configuration, telemetry)
            .UseEndpoint(configuredEndpoint)
            .WithUserIdentity(userIdentity)
            .UseSubscriptionEngine(eventSubscriptionEngine)
            .ConnectAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var verifiedSessionId = session.SessionId;
            var adapter = new OpcUaSessionAdapter(session, registryType);
            var serverArray = await adapter.ReadServerArrayAsync(cancellationToken).ConfigureAwait(false);
            if (serverArray.Count == 0 ||
                !string.Equals(serverArray[0], serverApplicationUri, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "The connected Session ServerArray does not match the selected endpoint's Server Application URI.");
            }
            var reader = new OpcUaRegistryReader(adapter, resourceUrlMapping: resourceUrlMapping,
                wildcardPropertyMapping: wildcardPropertyMapping, bindingNameDomainMapping: bindingNameDomainMapping,
                modelSourceProperty: modelSourceProperty, collectionReference: collectionReference,
                resolvedModelSource: resolvedModelSource);
            var root = await reader.VerifyRootAsync(target, cancellationToken).ConfigureAwait(false);
            var specVersion = await reader.ReadSpecVersionAsync(root, isSupportedSpecVersion, cancellationToken)
                .ConfigureAwait(false);
            if (session.SessionId != verifiedSessionId)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The OPC UA Session changed during Registry verification.");
            }
            return new(session, adapter, reader, root, specVersion, serverApplicationUri, eventSubscriptionEngine,
                target, verifiedSessionId);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => Session.DisposeAsync();
}
