// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua;
using XRegistry;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Session-local ObjectType mapping for one model-declared Resource collection.</summary>
public sealed record OpcUaResourceTypeBinding
{
    /// <summary>Creates a mapping for a ResourceType and its typed Versions component.</summary>
    public OpcUaResourceTypeBinding(NodeId resourceType, NodeId resourceVersionsType)
    {
        if (resourceType.IsNull || resourceVersionsType.IsNull)
        {
            throw new ArgumentException("Resource and ResourceVersions type NodeIds must be non-null.");
        }
        ResourceType = resourceType;
        ResourceVersionsType = resourceVersionsType;
        IsMetadataOnly = false;
    }

    private OpcUaResourceTypeBinding(NodeId metadataResourceType)
    {
        if (metadataResourceType.IsNull)
        {
            throw new ArgumentException("MetadataResourceType NodeId must be non-null.", nameof(metadataResourceType));
        }
        ResourceType = metadataResourceType;
        ResourceVersionsType = NodeId.Null;
        IsMetadataOnly = true;
    }

    /// <summary>Creates a mapping for a metadata-only ResourceType and its Metadata FileType view.</summary>
    public static OpcUaResourceTypeBinding ForMetadataOnly(NodeId metadataResourceType) =>
        new(metadataResourceType);

    /// <summary>The selected model's ResourceType, MetadataResourceType or subtype.</summary>
    public NodeId ResourceType { get; }
    /// <summary>The selected model's ResourceVersionsType or subtype, or Null for metadata-only mappings.</summary>
    public NodeId ResourceVersionsType { get; }
    /// <summary>Whether this mapping uses the metadata-only Resource contract.</summary>
    public bool IsMetadataOnly { get; }
}

/// <summary>Explicit mapping from xRegistry model collections to OPC UA ObjectTypes.</summary>
public sealed class OpcUaRegistryTypeMap
{
    /// <summary>Creates mappings. Collection names are exact, ordinal xRegistry model names.</summary>
    public OpcUaRegistryTypeMap(IReadOnlyDictionary<string, NodeId> groupTypes,
        IReadOnlyDictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding> resourceTypes,
        NodeId attributesType, NodeId groupCollectionType, NodeId resourceCollectionType)
    {
        if (groupTypes is null || resourceTypes is null || attributesType.IsNull)
        {
            throw new ArgumentException("Type maps and a non-null AttributesType NodeId are required.");
        }
        if (groupCollectionType.IsNull)
        {
            throw new ArgumentException("GroupCollectionType NodeId must be non-null.", nameof(groupCollectionType));
        }
        if (resourceCollectionType.IsNull)
        {
            throw new ArgumentException("ResourceCollectionType NodeId must be non-null.", nameof(resourceCollectionType));
        }

        var groups = new Dictionary<string, NodeId>(StringComparer.Ordinal);
        foreach (var entry in groupTypes)
        {
            ArgumentException.ThrowIfNullOrEmpty(entry.Key);
            if (entry.Value.IsNull)
            {
                throw new ArgumentException("GroupType NodeIds must be non-null.", nameof(groupTypes));
            }
            groups.Add(entry.Key, entry.Value);
        }

        var resources = new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>();
        foreach (var entry in resourceTypes)
        {
            ArgumentException.ThrowIfNullOrEmpty(entry.Key.GroupCollection);
            ArgumentException.ThrowIfNullOrEmpty(entry.Key.ResourceCollection);
            if (entry.Value is null)
            {
                throw new ArgumentException("Resource type mappings must be non-null.", nameof(resourceTypes));
            }
            resources.Add(entry.Key, entry.Value);
        }

        GroupTypes = new ReadOnlyDictionary<string, NodeId>(groups);
        ResourceTypes = new ReadOnlyDictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>(resources);
        AttributesType = attributesType;
        GroupCollectionType = groupCollectionType;
        ResourceCollectionType = resourceCollectionType;
    }

    /// <summary>The GroupType mapping by Group collection name.</summary>
    public IReadOnlyDictionary<string, NodeId> GroupTypes { get; }
    /// <summary>The Resource type mapping by Group and Resource collection names.</summary>
    public IReadOnlyDictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding> ResourceTypes { get; }

    internal OpcUaResourceTypeBinding RequireResource(string groupCollection, string resourceCollection,
        RegistryResourceDefinition definition)
    {
        if (!ResourceTypes.TryGetValue((groupCollection, resourceCollection), out var binding))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                $"No OPC UA ResourceType mapping was supplied for '{groupCollection}/{resourceCollection}'.");
        }
        if (binding.IsMetadataOnly != !definition.HasDocument ||
            binding.IsMetadataOnly && definition.MaxVersions != 1)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OPC UA ResourceType mapping does not match the model's document and Version contract.");
        }
        return binding;
    }

    /// <summary>The AttributesType used by Labels and MetaLabels Objects.</summary>
    public NodeId AttributesType { get; }
    /// <summary>The GroupCollectionType used by Registry collection folders.</summary>
    public NodeId GroupCollectionType { get; }
    /// <summary>The ResourceCollectionType used by Group collection folders.</summary>
    public NodeId ResourceCollectionType { get; }
}

/// <summary>A bounded, read-only federation source over one already selected OPC UA Registry Session.</summary>
/// <remarks>The source owns neither the Session nor its connection. It materializes Core metadata document views
/// with local JSON Pointers. A Registry entity read rechecks its root metadata after traversal but is not an
/// atomic snapshot across nodes.</remarks>
public sealed class OpcUaRegistryReadSource : IFederationReadSource
{
    private readonly OpcUaRegistryReader _reader;
    private readonly NodeId _registryRoot;
    private readonly string _registryId;
    private readonly NodeId? _sessionIdentity;
    private readonly OpcUaRegistryTypeMap _types;
    private readonly JsonElement _modelDocument;
    private int _reading;

    private OpcUaRegistryReadSource(OpcUaRegistryReader reader, NodeId registryRoot,
        NativeRegistryContext context, OpcUaRegistryTypeMap types, RegistryModel model,
        JsonElement modelDocument, JsonElement capabilities, string specVersion, string registryId,
        NodeId? sessionIdentity)
    {
        _reader = reader;
        _registryRoot = registryRoot;
        _registryId = registryId;
        _sessionIdentity = sessionIdentity;
        _types = types;
        Context = context;
        Model = model;
        _modelDocument = modelDocument.Clone();
        Capabilities = capabilities.Clone();
        SpecVersion = specVersion;
    }

    /// <inheritdoc />
    public NativeRegistryContext Context { get; }
    /// <inheritdoc />
    public JsonElement Capabilities { get; }
    /// <inheritdoc />
    public RegistryModel Model { get; }
    /// <summary>The accepted Core version reported by the selected Registry.</summary>
    public string SpecVersion { get; }

    internal bool UsesMetadataResource(string groupCollection, string resourceCollection) =>
        ResourceType(groupCollection, resourceCollection).IsMetadataOnly;

    internal int MaxMetadataBytes => _reader.MaxBytes;

    /// <summary>Validates the selected root, compiles its Model, checks type mappings and captures enabled Capabilities.</summary>
    public static async ValueTask<OpcUaRegistryReadSource> OpenAsync(OpcUaRegistryReader reader,
        NodeId registryRoot, NativeRegistryContext context, OpcUaRegistryTypeMap types,
        CancellationToken cancellationToken = default)
    {
        if (reader is null || context is null || types is null || registryRoot.IsNull)
        {
            throw new ArgumentException("A reader, selected Registry root and type map are required.");
        }
        if (!string.Equals(context.Binding, "opcua", StringComparison.Ordinal))
        {
            throw new ArgumentException("The source context binding must be 'opcua'.", nameof(context));
        }
        if (context.IsImmutable)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Live OPC UA Browse and Read operations cannot supply an immutable Registry snapshot.");
        }

        var sessionIdentity = reader.Session.SessionIdentity;
        _ = await reader.VerifyRegistryRootAsync(registryRoot, cancellationToken).ConfigureAwait(false);
        var registry = await reader.ReadRegistryPropertiesAsync(registryRoot, cancellationToken).ConfigureAwait(false);
        RequireSameSession(reader, sessionIdentity);
        var selectedContext = context with
        {
            RegistryUri = FederationSyntax.RegistryIdentity(registry),
            RootIdentityChecked = true
        };
        selectedContext.CheckIdentity(FederationSyntax.RegistryIdentity(context.RegistryUri));
        var (model, modelDocument) = await ReadUsableModelAsync(reader, registryRoot, cancellationToken)
            .ConfigureAwait(false);
        RequireSameSession(reader, sessionIdentity);
        using var capabilitiesDocument = await reader.ReadCapabilitiesAsync(registryRoot, cancellationToken)
            .ConfigureAwait(false);
        var capabilities = capabilitiesDocument.RootElement.Clone();
        RequireSameSession(reader, sessionIdentity);
        _ = FederationCapabilities.GetResolutionOwner(capabilities);
        var source = new OpcUaRegistryReadSource(reader, registryRoot, selectedContext, types, model,
            modelDocument, capabilities, registry.GetProperty("specversion").GetString()!,
            registry.GetProperty("registryid").GetString()!, sessionIdentity);
        foreach (var group in model.Groups)
        {
            _ = source.GroupType(group.Key);
            foreach (var resource in group.Value.Resources)
            {
                _ = source.ResourceType(group.Key, resource.Key);
            }
        }
        return source;
    }

    private static async ValueTask<(RegistryModel Model, JsonElement Document)> ReadUsableModelAsync(
        OpcUaRegistryReader reader, NodeId registryRoot, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await reader.ReadModelAsync(registryRoot, cancellationToken).ConfigureAwait(false);
            return (reader.CompileModelDefinition(document.RootElement, cancellationToken: cancellationToken),
                document.RootElement.Clone());
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound ||
            exception.Code == FederationErrorCode.InvalidPackage &&
            exception.InnerException is JsonException or RegistryException)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected Registry has no usable Model for native federation.",
                exception.Diagnostic, exception);
        }
    }

    /// <summary>
    /// Resolves an external NodeId only through a caller-supplied trusted-provider lease.
    /// The caller must retain the logical or explicitly exact-Version role from the source reference.
    /// The returned result owns the lease and must remain alive while its read source is used.
    /// </summary>
    public static ValueTask<OpcUaResolvedExternalResource> ResolveExternalTargetAsync(
        OpcUaExternalNodeId identity, OpcUaTrustedProviderResolver trustedProviderResolver,
        Func<string, bool> isSupportedSpecVersion, OpcUaExternalTargetRole role,
        CancellationToken cancellationToken = default) =>
        ResolveExternalTargetCoreAsync(identity, trustedProviderResolver, isSupportedSpecVersion, role, null,
            null, cancellationToken);

    /// <summary>Reads a source Resource's origin and reference, then acquires only its independently approved provider.</summary>
    public ValueTask<OpcUaResolvedExternalResource> ResolveExternalResourceAsync(
        string sourceXid, NodeId originDataType, OpcUaRegistryOrigin trustedOrigin,
        OpcUaOriginProviderResolver trustedProviderResolver, Func<string, bool> isSupportedSpecVersion,
        OpcUaExternalTargetRole role, CancellationToken cancellationToken = default) =>
        ResolveExternalResourceCoreAsync(sourceXid, originDataType, trustedOrigin, trustedProviderResolver,
            isSupportedSpecVersion, role, null, cancellationToken);

    /// <summary>Revalidates a source's current origin and reference against its persisted target pin before acquisition.</summary>
    public ValueTask<OpcUaResolvedExternalResource> ResolvePinnedExternalResourceAsync(
        string sourceXid, NodeId originDataType, OpcUaFederationSourcePin pin, OpcUaRegistryOrigin trustedOrigin,
        OpcUaOriginProviderResolver trustedProviderResolver, Func<string, bool> isSupportedSpecVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        return ResolveExternalResourceCoreAsync(sourceXid, originDataType, trustedOrigin, trustedProviderResolver,
            isSupportedSpecVersion, pin.Role, pin, cancellationToken);
    }

    private async ValueTask<OpcUaResolvedExternalResource> ResolveExternalResourceCoreAsync(
        string sourceXid, NodeId originDataType, OpcUaRegistryOrigin trustedOrigin,
        OpcUaOriginProviderResolver trustedProviderResolver, Func<string, bool> isSupportedSpecVersion,
        OpcUaExternalTargetRole role, OpcUaFederationSourcePin? expectedPin,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trustedOrigin);
        ArgumentNullException.ThrowIfNull(trustedProviderResolver);
        ArgumentNullException.ThrowIfNull(isSupportedSpecVersion);
        if (originDataType.IsNull)
        {
            throw new ArgumentException("The expected RegistryOriginDataType is required.", nameof(originDataType));
        }
        if (role is not (OpcUaExternalTargetRole.LogicalResource or OpcUaExternalTargetRole.ExactVersion))
        {
            throw new ArgumentOutOfRangeException(nameof(role));
        }
        if (expectedPin is not null && !expectedPin.Origin.Equals(trustedOrigin))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The stored source origin does not match the current independent provider binding.");
        }
        var request = new FederationReadRequest(FederationOperation.Entity, sourceXid);
        var parts = ParseParts(request.Target);
        if (parts.Length is not (4 or 6) || parts.Length == 6 && parts[4] != "versions" ||
            (role == OpcUaExternalTargetRole.LogicalResource) != (parts.Length == 4))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The source XID does not identify the declared logical Resource or exact Version role.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        var (groupNode, binding) = await ResolveResourceParentAsync(parts, cancellationToken).ConfigureAwait(false);
        RequireSameSession(_reader, _sessionIdentity);
        var value = await _reader.ReadOriginRegistryAsync(groupNode, XidOf(parts[..2]), parts[2], parts[3],
            binding.ResourceType, originDataType, cancellationToken).ConfigureAwait(false);
        RequireSameSession(_reader, _sessionIdentity);
        var origin = await OpcUaRegistryOrigin.CaptureAsync(value, _reader.Session, cancellationToken)
            .ConfigureAwait(false);
        RequireSameSession(_reader, _sessionIdentity);
        if (!origin.Equals(trustedOrigin))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The source Resource origin does not match the independent provider binding.");
        }
        var identity = await _reader.ReadExternalNodeIdAsync(groupNode, XidOf(parts[..2]), parts[2], parts[3],
            binding.ResourceType, parts.Length == 6 ? parts[5] : null, binding.ResourceVersionsType,
            cancellationToken).ConfigureAwait(false);
        RequireSameSession(_reader, _sessionIdentity);
        if (identity is null)
        {
            throw new FederationException(FederationErrorCode.NotFound,
                "The selected source Resource or Version has no ExternalReference.");
        }
        OpcUaResolvedExternalResource resolved;
        if (expectedPin is not null)
        {
            expectedPin.ValidateReconnect(new(origin, expectedPin.Xid, role, identity));
            resolved = await ResolvePinnedTargetAsync(expectedPin, trustedOrigin, trustedProviderResolver,
                isSupportedSpecVersion, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            resolved = await ResolveOriginTargetAsync(origin, trustedOrigin, identity, trustedProviderResolver,
                isSupportedSpecVersion, role, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSameSession(_reader, _sessionIdentity);
            return resolved;
        }
        catch (Exception failure)
        {
            await DisposeFailedLeaseAsync(resolved, failure).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Admits a captured origin against independent configuration before acquiring its target provider.</summary>
    public static ValueTask<OpcUaResolvedExternalResource> ResolveOriginTargetAsync(
        OpcUaRegistryOrigin origin, OpcUaRegistryOrigin trustedOrigin, OpcUaExternalNodeId identity,
        OpcUaOriginProviderResolver trustedProviderResolver, Func<string, bool> isSupportedSpecVersion,
        OpcUaExternalTargetRole role, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(trustedOrigin);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(trustedProviderResolver);
        ArgumentNullException.ThrowIfNull(isSupportedSpecVersion);
        if (!origin.Equals(trustedOrigin) ||
            origin.RegistryRoot is { } root &&
            !string.Equals(root.ServerApplicationUri, identity.ServerApplicationUri, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The source origin or target application does not match the independent provider binding.");
        }
        return ResolveExternalTargetCoreAsync(identity,
            (requested, token) => trustedProviderResolver(trustedOrigin, requested, token),
            isSupportedSpecVersion, role, trustedOrigin, null, cancellationToken);
    }

    /// <summary>Reopens a persisted source pin using current independent origin and endpoint policy.</summary>
    public static ValueTask<OpcUaResolvedExternalResource> ResolvePinnedTargetAsync(
        OpcUaFederationSourcePin pin, OpcUaRegistryOrigin trustedOrigin,
        OpcUaOriginProviderResolver trustedProviderResolver, Func<string, bool> isSupportedSpecVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pin);
        ArgumentNullException.ThrowIfNull(trustedOrigin);
        ArgumentNullException.ThrowIfNull(trustedProviderResolver);
        ArgumentNullException.ThrowIfNull(isSupportedSpecVersion);
        if (!pin.Origin.Equals(trustedOrigin))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The stored source origin does not match the current independent provider binding.");
        }
        return ResolveExternalTargetCoreAsync(pin.RemoteNode,
            (identity, token) => trustedProviderResolver(trustedOrigin, identity, token),
            isSupportedSpecVersion, pin.Role, trustedOrigin, pin, cancellationToken);
    }

    private static async ValueTask<OpcUaResolvedExternalResource> ResolveExternalTargetCoreAsync(
        OpcUaExternalNodeId identity, OpcUaTrustedProviderResolver trustedProviderResolver,
        Func<string, bool> isSupportedSpecVersion, OpcUaExternalTargetRole role, OpcUaRegistryOrigin? origin,
        OpcUaFederationSourcePin? expectedPin, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(trustedProviderResolver);
        ArgumentNullException.ThrowIfNull(isSupportedSpecVersion);
        if (role is not (OpcUaExternalTargetRole.LogicalResource or OpcUaExternalTargetRole.ExactVersion))
        {
            throw new ArgumentOutOfRangeException(nameof(role));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var lease = await trustedProviderResolver(identity, cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The trusted-provider resolver returned no target lease.");
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reader = lease.Reader;
            var context = lease.Context;
            var types = lease.Types;
            var registryRoot = lease.RegistryRoot;
            var serverApplicationUri = lease.ServerApplicationUri;
            var leaseSpecVersion = lease.SpecVersion;
            if (reader is null || context is null || types is null || registryRoot.IsNull ||
                string.IsNullOrEmpty(serverApplicationUri))
            {
                throw new FederationException(FederationErrorCode.Unavailable,
                    "The trusted-provider resolver returned an incomplete target lease.");
            }

            var serverArray = await reader.Session.ReadServerArrayAsync(cancellationToken).ConfigureAwait(false);
            if (serverArray.Count == 0 ||
                !string.Equals(serverArray[0], serverApplicationUri, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "The target Session ServerArray does not match the trusted-provider lease identity.");
            }

            var namespaces = await reader.Session.ReadNamespaceArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            OpcUaRegistryReader.ValidateServerNamespaceIdentity(serverArray, namespaces);
            var targetNode = identity.MapToLocalNodeId(serverApplicationUri, namespaces);
            if (origin?.RegistryRoot is { } expectedRoot &&
                expectedRoot.MapToLocalNodeId(serverApplicationUri, namespaces) != registryRoot)
            {
                throw new FederationException(FederationErrorCode.PolicyDenied,
                    "The selected provider Registry root does not match the independently bound origin root.");
            }
            var root = await reader.VerifyRegistryRootAsync(registryRoot, cancellationToken)
                .ConfigureAwait(false);
            var acceptedVersion = await reader.ReadSpecVersionAsync(registryRoot,
                isSupportedSpecVersion, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(acceptedVersion, leaseSpecVersion, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The target Registry SpecVersion changed after its Session was opened.");
            }

            var targetSource = await OpenAsync(reader, root, context, types, cancellationToken)
                .ConfigureAwait(false);
            if (targetSource.Context.RegistryUri is not null && origin?.OriginUri is { } originUri)
            {
                targetSource.Context.CheckIdentity(originUri);
            }
            if (!string.Equals(targetSource.SpecVersion, acceptedVersion, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The target Registry SpecVersion changed while its model and Capabilities were read.");
            }
            var targetXid = await reader.ReadStringPropertyAsync(targetNode, "Xid", cancellationToken)
                .ConfigureAwait(false);
            var target = new FederationReadRequest(FederationOperation.Entity, targetXid);
            var parts = ParseParts(target.Target);
            if (parts.Length is not (4 or 6) || parts.Length == 6 && parts[4] != "versions")
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The external NodeId does not identify a Resource or Version XID.");
            }
            if ((role == OpcUaExternalTargetRole.LogicalResource) != (parts.Length == 4))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The external target XID does not match the declared reference role.");
            }
            if (expectedPin is not null)
            {
                expectedPin.ValidateReconnect(new(origin!, target.Target, role, identity));
            }

            var (groupNode, binding) = await targetSource.ResolveResourceParentAsync(parts, cancellationToken)
                .ConfigureAwait(false);
            var versionId = parts.Length == 6 ? parts[5] : null;
            if (binding.IsMetadataOnly)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage, versionId is null
                    ? "An ExternalReference cannot identify a metadata-only Resource."
                    : "A metadata-only Resource cannot contain a Version.");
            }
            var resolvedNode = await reader.ResolveResourceNodeAsync(groupNode, XidOf(parts[..2]), parts[2], parts[3],
                binding.ResourceType, versionId, binding.ResourceVersionsType, requireFileType: true, cancellationToken)
                .ConfigureAwait(false);

            if (resolvedNode != targetNode)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The external NodeId does not match the Resource or Version selected by its XID.");
            }

            RequireSameSession(reader, targetSource._sessionIdentity);
            return new OpcUaResolvedExternalResource(lease, targetSource, resolvedNode, target.Target,
                acceptedVersion, role, origin, identity);
        }
        catch (Exception failure)
        {
            await DisposeFailedLeaseAsync(lease, failure).ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask DisposeFailedLeaseAsync(IAsyncDisposable lease, Exception failure)
    {
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception disposalFailure)
        {
            failure.Data["OpcUa.TrustedProviderDisposeFailure"] = disposalFailure;
        }
    }

    /// <inheritdoc />
    public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Context.CheckIdentity(request.ExpectedRegistryUri);
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            throw new InvalidOperationException("An OPC UA source permits only one active read.");
        }

        try
        {
            RequireSameSession(_reader, _sessionIdentity);
            if (request.Operation == FederationOperation.Model)
            {
                return Metadata("/", new JsonObject
                {
                    ["model"] = JsonNode.Parse(_modelDocument.GetRawText())
                });
            }
            if (request.Operation == FederationOperation.Capabilities)
            {
                return Metadata("/", JsonNode.Parse(Capabilities.GetRawText())!.AsObject());
            }
            if (request.Operation == FederationOperation.Document)
            {
                var result = await ReadDocumentAsync(request, false, cancellationToken).ConfigureAwait(false);
                RequireSameSession(_reader, _sessionIdentity);
                return result;
            }
            if (request.Representation != FederationRepresentation.DocumentView)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The OPC UA source can materialize the Core document view but has no retrievable Core API URL.");
            }

            var parts = ParseParts(request.Target);
            if (request.Operation == FederationOperation.Entity)
            {
                ValidateEntityPath(parts);
                var entity = await BuildEntityAsync(parts, "/entity", cancellationToken).ConfigureAwait(false);
                return Metadata(request.Target, new JsonObject
                {
                    ["kind"] = Kind(parts.Length),
                    ["entity"] = entity
                });
            }
            if (request.Operation == FederationOperation.Collection)
            {
                ValidateCollectionPath(parts);
                var collection = await BuildCollectionAsync(parts, cancellationToken).ConfigureAwait(false);
                if (request.Selector is null)
                {
                    return Metadata(request.Target, new JsonObject
                    {
                        ["kind"] = "collection",
                        ["xid"] = request.Target,
                        ["complete"] = true,
                        ["entities"] = collection
                    });
                }

                var matches = new List<KeyValuePair<string, JsonObject>>();
                var aliasTargets = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
                foreach (var member in collection)
                {
                    using var document = JsonDocument.Parse(member.Value!.ToJsonString());
                    JsonElement labels;
                    if (parts.Length == 3)
                    {
                        var observation = await ResourceSelectionLabelsAsync([.. parts, member.Key],
                            document.RootElement, cancellationToken).ConfigureAwait(false);
                        labels = observation.Labels;
                        if (observation.IsAlias)
                        {
                            aliasTargets.Add(member.Key, observation.Target);
                        }
                    }
                    else
                    {
                        labels = document.RootElement.TryGetProperty("labels", out var value) ? value : default;
                    }
                    if (request.Selector.Matches(labels))
                    {
                        matches.Add(new(member.Key, JsonNode.Parse(member.Value.ToJsonString())!.AsObject()));
                    }
                }
                JsonObject afterCollection;
                try
                {
                    afterCollection = await BuildCollectionAsync(parts, cancellationToken).ConfigureAwait(false);
                }
                catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The collection disappeared while evaluating its selector.", innerException: exception);
                }
                if (!JsonNode.DeepEquals(collection, afterCollection))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The collection changed while evaluating its selector.");
                }
                foreach (var (id, beforeTarget) in aliasTargets)
                {
                    using var document = JsonDocument.Parse(afterCollection[id]!.ToJsonString());
                    var after = await ResourceSelectionLabelsAsync([.. parts, id], document.RootElement,
                        cancellationToken).ConfigureAwait(false);
                    if (!after.IsAlias || !JsonNode.DeepEquals(beforeTarget, after.Target))
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "An alias target changed while evaluating its selector.");
                    }
                }
                if (matches.Count != 1)
                {
                    throw new FederationException(matches.Count == 0 ? FederationErrorCode.NotFound :
                        FederationErrorCode.Ambiguous,
                        "The complete OPC UA collection does not contain exactly one literal label match.");
                }

                var selected = matches[0];
                RebasePointers(selected.Value, "/entities/" + PointerToken(selected.Key), "/entity");
                var selectedParts = parts.Append(selected.Key).ToArray();
                return Metadata(XidOf(selectedParts), new JsonObject
                {
                    ["kind"] = Kind(selectedParts.Length),
                    ["entity"] = selected.Value
                });
            }

            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OPC UA source does not support this abstract read operation.");
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    /// <summary>Exports the selected Registry's metadata and all local exact-Version documents as Core document view.</summary>
    /// <remarks>The budget limits raw document bytes in each observation, before base64 encoding.
    /// An unknown-size file may need a one-byte read to establish EOF. External documents are not fetched.
    /// The export is not an atomic snapshot.</remarks>
    public ValueTask<FederationReadResult> ReadExportAsync(int maxTotalDocumentBytes,
        CancellationToken cancellationToken = default) =>
        ReadExportAsync(maxTotalDocumentBytes, includeModel: false, includeCapabilities: false, cancellationToken);

    /// <summary>Exports local exact-Version documents and optionally includes the Model and enabled Capabilities.</summary>
    public ValueTask<FederationReadResult> ReadExportAsync(int maxTotalDocumentBytes,
        bool includeModel, bool includeCapabilities, CancellationToken cancellationToken = default) =>
        ReadExportCoreAsync(maxTotalDocumentBytes, retainExternalLinks: false, includeModel, includeCapabilities,
            cancellationToken);

    /// <summary>Exports local exact-Version bytes and preserves mapped external document URLs.</summary>
    /// <remarks>Relative URLs are resolved against their declared base without fetching content. Native references
    /// without a Core document URL are unsupported. The result is neither offline-complete nor an atomic snapshot.</remarks>
    public ValueTask<FederationReadResult> ReadLinkedExportAsync(int maxTotalDocumentBytes,
        CancellationToken cancellationToken = default) =>
        ReadLinkedExportAsync(maxTotalDocumentBytes, includeModel: false, includeCapabilities: false, cancellationToken);

    /// <summary>Exports local documents and mapped links, optionally including the Model and enabled Capabilities.</summary>
    public ValueTask<FederationReadResult> ReadLinkedExportAsync(int maxTotalDocumentBytes,
        bool includeModel, bool includeCapabilities, CancellationToken cancellationToken = default) =>
        ReadExportCoreAsync(maxTotalDocumentBytes, retainExternalLinks: true, includeModel, includeCapabilities,
            cancellationToken);

    /// <summary>Exports selected Group and Resource subtrees using Core inline paths.</summary>
    /// <remarks>For document-bearing Resources, include both <c>meta</c> and <c>versions</c> so their required
    /// navigation targets are present. Version documents are read only when selected. ModelSource requires a
    /// configured domain Property.</remarks>
    public ValueTask<FederationReadResult> ReadInlineExportAsync(int maxTotalDocumentBytes,
        IReadOnlyList<string> inlinePaths, CancellationToken cancellationToken = default) =>
        ReadInlineExportCoreAsync(maxTotalDocumentBytes, inlinePaths, retainExternalLinks: false, cancellationToken);

    /// <summary>Exports selected Core inline paths and preserves mapped document links without fetching them.</summary>
    public ValueTask<FederationReadResult> ReadInlineLinkedExportAsync(int maxTotalDocumentBytes,
        IReadOnlyList<string> inlinePaths, CancellationToken cancellationToken = default) =>
        ReadInlineExportCoreAsync(maxTotalDocumentBytes, inlinePaths, retainExternalLinks: true, cancellationToken);

    private ValueTask<FederationReadResult> ReadInlineExportCoreAsync(int maxTotalDocumentBytes,
        IReadOnlyList<string> inlinePaths, bool retainExternalLinks, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inline = new ProducerViewOptions { Inline = inlinePaths }.Capture(Model, RegistryPath.Parse("/")).Inline;
        if (inline.Any(path => !SupportsInlineExportPath(path)))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OPC UA exporter does not support one or more requested inline paths.");
        }
        return ReadExportCoreAsync(maxTotalDocumentBytes, retainExternalLinks,
            ProducerViewOptions.Includes(inline, "model", configuration: true),
            ProducerViewOptions.Includes(inline, "capabilities", configuration: true), cancellationToken, inline);
    }

    private bool SupportsInlineExportPath(string path)
    {
        var segments = path.Split('.');
        return segments switch
        {
            [_] => true,
            [var group, "*"] => Model.Groups.ContainsKey(group),
            [var group, var resource] => Model.Groups.TryGetValue(group, out var definition) &&
                definition.Resources.ContainsKey(resource),
            [_, _, "*" or "meta" or "versions"] => true,
            [_, _, "versions", _] => true,
            _ => false
        };
    }

    private async ValueTask<FederationReadResult> ReadExportCoreAsync(int maxTotalDocumentBytes,
        bool retainExternalLinks, bool includeModel, bool includeCapabilities, CancellationToken cancellationToken,
        IReadOnlyList<string>? inline = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxTotalDocumentBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            throw new InvalidOperationException("An OPC UA source permits only one active read.");
        }

        try
        {
            const string pointer = "/entity";
            inline ??= ["*"];
            var includeModelSource = ProducerViewOptions.Includes(inline, "modelsource", configuration: true);
            var tables = await ReadExportIdentityTablesAsync(cancellationToken).ConfigureAwait(false);
            await VerifyRequestedRegistryDocumentsAsync(includeModel, includeCapabilities, cancellationToken)
                .ConfigureAwait(false);
            var modelSource = includeModelSource
                ? await _reader.ReadModelSourceAsync(_registryRoot, cancellationToken).ConfigureAwait(false)
                : default;
            var registry = await BuildEntityAsync([], pointer, cancellationToken, inline).ConfigureAwait(false);
            var documents = new List<(string Xid, JsonObject Version, string Field, string Value, int? Length)>();
            var remaining = maxTotalDocumentBytes;
            foreach (var (groupCollection, groupDefinition) in Model.Groups)
            {
                if (registry[groupCollection] is not JsonObject groups)
                {
                    continue;
                }
                var groupInline = ProducerViewOptions.Child(inline, groupCollection);
                foreach (var (groupId, group) in groups)
                {
                    foreach (var (collection, definition) in groupDefinition.Resources)
                    {
                        if (!definition.HasDocument || group![collection] is not JsonObject resources)
                        {
                            continue;
                        }
                        if (!ProducerViewOptions.Includes(
                                ProducerViewOptions.Child(ProducerViewOptions.Child(groupInline, collection), "versions"),
                                definition.Singular))
                        {
                            continue;
                        }
                        foreach (var (resourceId, resource) in resources)
                        {
                            if (resource!["meta"] is JsonObject meta && meta.ContainsKey("xref"))
                            {
                                continue;
                            }
                            foreach (var (versionId, version) in resource["versions"]!.AsObject())
                            {
                                var metadata = version!.AsObject();
                                var urlField = definition.Singular + "url";
                                var xid = XidOf([groupCollection, groupId, collection, resourceId, "versions", versionId]);
                                var result = await ReadExportVersionAsync(xid, remaining, recheck: false, cancellationToken)
                                    .ConfigureAwait(false);
                                if (result.SelectedXid != xid)
                                {
                                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                        "An exact Version changed identity while exporting its Document.");
                                }
                                if (result.Document is not { } document)
                                {
                                    if (retainExternalLinks)
                                    {
                                        var link = ExportDocumentLink(result.ExternalDocument, metadata, urlField);
                                        documents.Add((xid, metadata, urlField, link, null));
                                        continue;
                                    }
                                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                                        "An offline OPC UA export cannot supply an external Document.");
                                }
                                if (metadata.ContainsKey(urlField))
                                {
                                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                                        "A mapped Document URL was replaced by local bytes during OPC UA export.");
                                }
                                var length = (int)document.Length;
                                remaining -= length;
                                documents.Add((xid, metadata, definition.Singular + "base64",
                                    Convert.ToBase64String(document.ExactBytes), length));
                            }
                        }
                    }
                }
            }

            foreach (var (xid, version, field, value, length) in documents)
            {
                var observed = await ReadExportVersionAsync(xid, length ?? 0, recheck: true, cancellationToken)
                    .ConfigureAwait(false);
                var unchanged = observed.SelectedXid == xid &&
                    (length is not null
                        ? observed.Document is { } document && document.Length == length &&
                            string.Equals(value, Convert.ToBase64String(document.ExactBytes), StringComparison.Ordinal)
                        : observed.Document is null && string.Equals(value,
                            ExportDocumentLink(observed.ExternalDocument, version, field), StringComparison.Ordinal));
                if (!unchanged)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "A Version Document changed during OPC UA export.");
                }
            }
            await VerifyEntityMetadataAsync("Registry export", registry,
                token => BuildEntityAsync([], pointer, token, inline), cancellationToken).ConfigureAwait(false);
            await VerifyRequestedRegistryDocumentsAsync(includeModel, includeCapabilities, cancellationToken)
                .ConfigureAwait(false);
            if (includeModel)
            {
                registry["model"] = Object(_modelDocument);
            }
            if (includeCapabilities)
            {
                registry["capabilities"] = Object(Capabilities);
            }
            if (includeModelSource)
            {
                await VerifyRegistryDocumentAsync("ModelSource", modelSource,
                    token => _reader.ReadModelSourceAsync(_registryRoot, token), cancellationToken).ConfigureAwait(false);
                registry["modelsource"] = Object(modelSource);
            }
            foreach (var (_, version, field, value, _) in documents)
            {
                version[field] = value;
            }
            var observedTables = await ReadExportIdentityTablesAsync(cancellationToken).ConfigureAwait(false);
            if (!tables.Servers.SequenceEqual(observedTables.Servers, StringComparer.Ordinal) ||
                !tables.Namespaces.SequenceEqual(observedTables.Namespaces, StringComparer.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The OPC UA Session's identity tables changed during Registry export.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            RequireSameSession(_reader, _sessionIdentity);
            return Metadata("/", new JsonObject { ["kind"] = Kind(0), ["entity"] = registry });
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    private async ValueTask<(string[] Servers, string?[] Namespaces)> ReadExportIdentityTablesAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        var servers = (await _reader.Session.ReadServerArrayAsync(cancellationToken).ConfigureAwait(false)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        var namespaces = await _reader.Session.ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        return (servers, Enumerable.Range(0, namespaces.Count).Select(index => namespaces.GetString((uint)index)).ToArray());
    }

    private async ValueTask<FederationReadResult> ReadExportVersionAsync(string xid, int maximumBytes, bool recheck,
        CancellationToken cancellationToken)
    {
        RequireSameSession(_reader, _sessionIdentity);
        try
        {
            var result = await ReadDocumentAsync(new(FederationOperation.Document, xid), false, cancellationToken, maximumBytes)
                .ConfigureAwait(false);
            RequireSameSession(_reader, _sessionIdentity);
            return result;
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A previously observed Version or its Document disappeared during OPC UA export.",
                innerException: exception);
        }
        catch (FederationException exception) when (recheck && exception.Code == FederationErrorCode.LimitExceeded)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A Version Document exceeded its captured size during OPC UA export.", innerException: exception);
        }
    }

    private async ValueTask VerifyRequestedRegistryDocumentsAsync(bool includeModel, bool includeCapabilities,
        CancellationToken cancellationToken)
    {
        if (includeModel)
        {
            await VerifyRegistryDocumentAsync("Model", _modelDocument, async token =>
            {
                using var model = await _reader.ReadModelAsync(_registryRoot, token).ConfigureAwait(false);
                return model.RootElement.Clone();
            }, cancellationToken).ConfigureAwait(false);
        }
        if (includeCapabilities)
        {
            await VerifyRegistryDocumentAsync("Capabilities", Capabilities, async token =>
            {
                using var capabilities = await _reader.ReadCapabilitiesAsync(_registryRoot, token).ConfigureAwait(false);
                return capabilities.RootElement.Clone();
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask VerifyRegistryDocumentAsync(string name, JsonElement captured,
        Func<CancellationToken, ValueTask<JsonElement>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        JsonElement current;
        try
        {
            current = await read(cancellationToken).ConfigureAwait(false);
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                $"The previously observed Registry {name} disappeared during OPC UA export.",
                innerException: exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        if (!string.Equals(captured.GetRawText(), current.GetRawText(), StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                $"The Registry {name} changed during OPC UA export.");
        }
    }

    private static void RequireSameSession(OpcUaRegistryReader reader, NodeId? expected)
    {
        if (expected is not null && reader.Session.SessionIdentity != expected)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The OPC UA Session changed after selecting the Registry.");
        }
    }

    private static string ExportDocumentLink(JsonElement descriptor, JsonObject version, string field)
    {
        if (descriptor.ValueKind != JsonValueKind.Object || !descriptor.TryGetProperty("uri", out var uri) ||
            uri.ValueKind != JsonValueKind.String || uri.GetString() is not { } link ||
            !UriSyntax.IsReference(link, out var absolute))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A linked OPC UA export requires a mapped Document URL.");
        }
        if (version[field] is not JsonValue url || !url.TryGetValue<string>(out var value) ||
            !string.Equals(value, link, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A mapped Document URL changed during the linked OPC UA export.");
        }
        if (absolute)
        {
            return link;
        }
        if (!descriptor.TryGetProperty("base", out var baseValue) ||
            baseValue.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(baseValue.GetString(), UriKind.Absolute, out var baseUri))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A relative Document URL requires an absolute base for linked OPC UA export.");
        }
        if (link.StartsWith("//", StringComparison.Ordinal))
        {
            return baseUri.Scheme + ":" + link;
        }
        if (!DocumentUriReference.ReinterpretsIpv4Host(baseUri.OriginalString, baseUri) &&
            DocumentUriReference.TryResolve(baseUri, link, out var resolved) &&
            string.Equals(baseUri.Scheme, resolved.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(baseUri.IdnHost, resolved.IdnHost, DocumentUriReference.HasIpv6Scope(baseUri)
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            baseUri.Port == resolved.Port && resolved.UserInfo.Length == 0)
        {
            var result = DocumentUriReference.Serialize(resolved);
            if (UriSyntax.IsReference(result, out var resolvedAbsolute) && resolvedAbsolute)
            {
                return result;
            }
        }
        throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The relative Document URL cannot be represented without changing its declared authority.");
    }

    private async ValueTask<JsonObject> BuildEntityAsync(string[] parts, string pointer,
        CancellationToken cancellationToken, IReadOnlyList<string>? inline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        if (parts.Length == 0)
        {
            var before = await ReadRegistryMetadataAsync(cancellationToken).ConfigureAwait(false);
            var entity = (JsonObject)before.DeepClone();
            entity["self"] = Fragment(pointer);
            foreach (var groupCollection in Model.Groups.Keys)
            {
                if (inline is not null && !ProducerViewOptions.Includes(inline, groupCollection))
                {
                    continue;
                }
                var members = await BuildCollectionAsync([groupCollection], cancellationToken, pointer,
                    inline is null ? null : ProducerViewOptions.Child(inline, groupCollection)).ConfigureAwait(false);
                entity[groupCollection] = members;
                entity[groupCollection + "url"] = Fragment(pointer + "/" + PointerToken(groupCollection));
            }
            await VerifyEntityMetadataAsync("Registry", before, ReadRegistryMetadataAsync, cancellationToken)
                .ConfigureAwait(false);
            return entity;
        }
        if (parts.Length == 2)
        {
            var groupCollection = parts[0];
            var before = await ReadGroupMetadataAsync(groupCollection, parts[1], cancellationToken).ConfigureAwait(false);
            var entity = (JsonObject)before.DeepClone();
            entity["self"] = Fragment(pointer);
            foreach (var resourceCollection in GroupDefinition(groupCollection).Resources.Keys)
            {
                if (inline is not null && !ProducerViewOptions.Includes(inline, resourceCollection))
                {
                    continue;
                }
                var members = await BuildCollectionAsync([.. parts, resourceCollection], cancellationToken, pointer,
                    inline is null ? null : ProducerViewOptions.Child(inline, resourceCollection)).ConfigureAwait(false);
                entity[resourceCollection] = members;
                entity[resourceCollection + "url"] = Fragment(pointer + "/" + PointerToken(resourceCollection));
            }
            await VerifyEntityMetadataAsync("Group", before,
                token => ReadGroupMetadataAsync(groupCollection, parts[1], token), cancellationToken)
                .ConfigureAwait(false);
            return entity;
        }
        if (parts.Length == 4)
        {
            return await BuildResourceAsync(parts, pointer, cancellationToken, inline).ConfigureAwait(false);
        }
        if (parts.Length == 5 && parts[4] == "meta")
        {
            var (groupNode, binding) = await ResolveResourceParentAsync(parts, cancellationToken).ConfigureAwait(false);
            if (binding.IsMetadataOnly)
            {
                var resource = Object(await _reader.ReadMetadataResourceAsync(groupNode, XidOf(parts[..2]),
                    parts[2], parts[3], binding.ResourceType, cancellationToken: cancellationToken)
                    .ConfigureAwait(false));
                if (resource["meta"] is not JsonObject metadata)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The metadata-only Resource has no declared Resource Meta projection.");
                }
                if (metadata.ContainsKey("xref"))
                {
                    return AliasMeta(parts[..4], metadata, pointer);
                }
                metadata["self"] = Fragment(pointer);
                return (JsonObject)metadata.DeepClone();
            }
            var meta = Object(await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false));
            if (meta.ContainsKey("xref"))
            {
                return AliasMeta(parts[..4], meta, pointer);
            }
            AddLabels(meta, await _reader.ReadOptionalMetaLabelsAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, _types.AttributesType, cancellationToken)
                .ConfigureAwait(false));
            meta["self"] = Fragment(pointer);
            return meta;
        }
        if (parts.Length == 6 && parts[4] == "versions")
        {
            return await BuildVersionAsync(parts, pointer, cancellationToken).ConfigureAwait(false);
        }

        throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The OPC UA source does not support this entity path shape.");
    }

    private async ValueTask<JsonObject> BuildResourceAsync(string[] parts, string pointer,
        CancellationToken cancellationToken, IReadOnlyList<string>? inline = null)
    {
        var (groupNode, binding) = await ResolveResourceParentAsync(parts, cancellationToken).ConfigureAwait(false);
        if (binding.IsMetadataOnly)
        {
            var metadataEntity = Object(await _reader.ReadMetadataResourceAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, cancellationToken: cancellationToken)
                .ConfigureAwait(false));
            if (metadataEntity["meta"] is JsonObject metadata)
            {
                if (metadata.ContainsKey("xref"))
                {
                    return AliasResource(parts, metadata, pointer);
                }
                metadata["self"] = Fragment(pointer + "/meta");
                metadataEntity["metaurl"] = Fragment(pointer + "/meta");
            }
            else if (inline is not null)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The metadata-only Resource has no Meta entity for its required export navigation.");
            }
            RequireResourceInlineNavigation(inline, hasDocument: false);
            metadataEntity["self"] = Fragment(pointer);
            return metadataEntity;
        }
        var entity = new JsonObject();
        var meta = Object(await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false));
        if (meta.ContainsKey("xref"))
        {
            return AliasResource(parts, meta, pointer);
        }
        RequireResourceInlineNavigation(inline, hasDocument: true);

        AddLabels(meta, await _reader.ReadOptionalMetaLabelsAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, _types.AttributesType, cancellationToken)
            .ConfigureAwait(false));
        entity = Object(await _reader.ReadResourcePropertiesAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, cancellationToken: cancellationToken).ConfigureAwait(false));
        var logicalResource = await _reader.ResolveResourceNodeAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, cancellationToken: cancellationToken).ConfigureAwait(false);
        AddLabels(entity, await _reader.ReadOptionalLabelsAsync(logicalResource, _types.AttributesType, cancellationToken)
            .ConfigureAwait(false));

        var defaultVersionId = meta["defaultversionid"]?.GetValue<string>();
        if (string.IsNullOrEmpty(defaultVersionId))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A non-alias Resource Meta has no defaultversionid.");
        }
        if (!string.Equals(entity["versionid"]?.GetValue<string>(), defaultVersionId, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Resource's delegated VersionId changed during projection.");
        }
        var versions = await BuildCollectionAsync([.. parts, "versions"], cancellationToken, pointer)
            .ConfigureAwait(false);
        if (!versions.ContainsKey(defaultVersionId))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "Resource Meta selects a Version absent from the complete Versions collection.");
        }
        await VerifyResourceMetaAsync(groupNode, binding, parts, meta, includeLabels: true, cancellationToken)
            .ConfigureAwait(false);
        var resourceAttributes = ResourceDefinition(parts[0], parts[2]).ResourceAttributes;
        foreach (var name in entity.Select(property => property.Key)
                     .Where(name => name == "shortself" || !resourceAttributes.ContainsKey(name)).ToArray())
        {
            entity.Remove(name);
        }
        meta["self"] = Fragment(pointer + "/meta");
        entity["meta"] = meta;
        entity["metaurl"] = Fragment(pointer + "/meta");
        entity["versions"] = versions;
        entity["versionscount"] = versions.Count;
        entity["versionsurl"] = Fragment(pointer + "/versions");
        meta["defaultversionurl"] = Fragment(pointer + "/versions/" + PointerToken(defaultVersionId));
        entity["self"] = Fragment(pointer);
        return entity;
    }

    private async ValueTask<JsonObject> BuildVersionAsync(string[] parts, string pointer,
        CancellationToken cancellationToken, bool? collectionDefault = null)
    {
        var (groupNode, binding) = await ResolveResourceParentAsync(parts, cancellationToken).ConfigureAwait(false);
        if (binding.IsMetadataOnly)
        {
            var snapshot = await _reader.ReadMetadataResourceSnapshotAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, null, cancellationToken).ConfigureAwait(false);
            if (snapshot.Metadata.TryGetProperty("meta", out var metadataMeta) &&
                metadataMeta.ValueKind == JsonValueKind.Object)
            {
                RejectAliasVersionView(parts, metadataMeta);
            }
            if (snapshot.ObservedVersionId is null)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The metadata Resource has no observed VersionId to select.");
            }
            if (!string.Equals(snapshot.ObservedVersionId, parts[5], StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.NotFound,
                    "The requested metadata VersionId does not match the observed sole Version.");
            }
            var metadataVersion = Object(snapshot.Metadata);
            metadataVersion["xid"] = XidOf(parts);
            metadataVersion["isdefault"] = true;
            metadataVersion["self"] = Fragment(pointer);
            return metadataVersion;
        }
        var sourceMeta = await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false);
        RejectAliasVersionView(parts, sourceMeta);
        JsonElement metadata;
        NodeId exactVersion;
        if (collectionDefault is { } selectedDefault)
        {
            var snapshot = await _reader.ReadVersionPropertiesForCollectionAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, parts[5], binding.ResourceVersionsType, selectedDefault,
                cancellationToken).ConfigureAwait(false);
            metadata = snapshot.Metadata;
            exactVersion = snapshot.Node;
        }
        else
        {
            metadata = await _reader.ReadResourcePropertiesAsync(groupNode, XidOf(parts[..2]), parts[2], parts[3],
                binding.ResourceType, parts[5], binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
            exactVersion = await _reader.ResolveResourceNodeAsync(groupNode, XidOf(parts[..2]), parts[2], parts[3],
                binding.ResourceType, parts[5], binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
        }
        var version = Object(metadata);
        AddLabels(version, await _reader.ReadOptionalLabelsAsync(exactVersion, _types.AttributesType, cancellationToken)
            .ConfigureAwait(false));
        await VerifyResourceMetaAsync(groupNode, binding, parts, Object(sourceMeta), includeLabels: false,
            cancellationToken).ConfigureAwait(false);
        if (sourceMeta.TryGetProperty("defaultversionid", out var defaultId) &&
            defaultId.ValueKind == JsonValueKind.String)
        {
            var isDefault = string.Equals(defaultId.GetString(), parts[5], StringComparison.Ordinal);
            if (version["isdefault"] is JsonValue mapped && mapped.GetValue<bool>() != isDefault)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Version's default state contradicts Resource Meta.");
            }
            version["isdefault"] = isDefault;
        }
        else if (version["isdefault"] is null && collectionDefault is { } collectionIsDefault)
        {
            version["isdefault"] = collectionIsDefault;
        }
        else if (version["isdefault"] is null)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected mapping does not establish whether the Version is the default.");
        }
        if (collectionDefault is { } observedDefault &&
            version["isdefault"]!.GetValue<bool>() != observedDefault)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Version's default state changed while constructing the Versions collection.");
        }
        version.Remove("shortself");
        version.Remove("formatvalidated");
        version.Remove("formatvalidatedreason");
        version.Remove("compatibilityvalidated");
        version.Remove("compatibilityvalidatedreason");
        version["self"] = Fragment(pointer);
        return version;
    }

    private async ValueTask<JsonObject> ReadRegistryMetadataAsync(CancellationToken cancellationToken)
    {
        var properties = await _reader.ReadRegistryPropertiesAsync(_registryRoot, cancellationToken).ConfigureAwait(false);
        RequireSameSession(_reader, _sessionIdentity);
        if (!string.Equals(_registryId, properties.GetProperty("registryid").GetString(), StringComparison.Ordinal) ||
            FederationSyntax.RegistryIdentity(properties) != Context.RegistryUri)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The OPC UA Registry identity changed after selecting the Registry.");
        }
        var metadata = Object(properties);
        AddLabels(metadata, await _reader.ReadOptionalLabelsAsync(_registryRoot, _types.AttributesType, cancellationToken)
            .ConfigureAwait(false));
        return metadata;
    }

    private async ValueTask<JsonObject> ReadGroupMetadataAsync(string collection, string id,
        CancellationToken cancellationToken)
    {
        var type = GroupType(collection);
        var group = await _reader.ResolveGroupNodeAsync(_registryRoot, collection, id, type, _types.GroupCollectionType,
            cancellationToken).ConfigureAwait(false);
        var metadata = Object(await _reader.ReadGroupPropertiesAsync(_registryRoot, collection, id, type,
            _types.GroupCollectionType, cancellationToken).ConfigureAwait(false));
        RequireSameSession(_reader, _sessionIdentity);
        AddLabels(metadata, await _reader.ReadOptionalLabelsAsync(group, _types.AttributesType, cancellationToken)
            .ConfigureAwait(false));
        return metadata;
    }

    private static async ValueTask VerifyEntityMetadataAsync(string kind, JsonObject before,
        Func<CancellationToken, ValueTask<JsonObject>> read, CancellationToken cancellationToken)
    {
        JsonObject after;
        try
        {
            after = await read(cancellationToken).ConfigureAwait(false);
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                $"{kind} metadata disappeared during document-view construction.", innerException: exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!JsonNode.DeepEquals(before, after))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                $"{kind} metadata changed during document-view construction.");
        }
    }

    private async ValueTask<JsonObject> BuildCollectionAsync(string[] parts, CancellationToken cancellationToken,
        string parentPointer = "", IReadOnlyList<string>? inline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        JsonObject? capturedMeta = null;
        NodeId? metaGroupNode = null;
        OpcUaResourceTypeBinding? metaBinding = null;
        if (parts.Length == 5 && parts[4] == "versions")
        {
            var (groupNode, binding) = await ResolveResourceParentAsync(parts[..4], cancellationToken)
                .ConfigureAwait(false);
            if (binding.IsMetadataOnly)
            {
                var resource = await _reader.ReadMetadataResourceAsync(groupNode, XidOf(parts[..2]),
                    parts[2], parts[3], binding.ResourceType, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (resource.TryGetProperty("meta", out var metadataMeta) &&
                    metadataMeta.ValueKind == JsonValueKind.Object)
                {
                    RejectAliasVersionView(parts, metadataMeta);
                }
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The metadata-only Resource has no materialized Versions collection.");
            }
            var sourceMeta = await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false);
            RejectAliasVersionView(parts, sourceMeta);
            capturedMeta = Object(sourceMeta);
            metaGroupNode = groupNode;
            metaBinding = binding;
        }

        var members = IndexCollectionMembers(parts,
            await ReadCollectionMembersAsync(parts, cancellationToken).ConfigureAwait(false));
        var result = new JsonObject();
        foreach (var member in members)
        {
            var id = member.Key;
            var childParts = parts.Append(id).ToArray();
            var childPointer = parentPointer.Length == 0
                ? "/entities/" + PointerToken(id)
                : parentPointer + "/" + PointerToken(parts[^1]) + "/" + PointerToken(id);
            JsonObject child;
            try
            {
                child = capturedMeta is not null
                    ? await BuildVersionAsync(childParts, childPointer, cancellationToken,
                        member.Value is JsonObject version && version["isdefault"] is JsonValue state
                            ? state.GetValue<bool>() : null).ConfigureAwait(false)
                    : await BuildEntityAsync(childParts, childPointer, cancellationToken, inline).ConfigureAwait(false);
            }
            catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "A previously observed collection member could not be read during document-view construction.",
                    innerException: exception);
            }
            result.Add(id, child);
        }
        JsonObject afterMembers;
        RequireSameSession(_reader, _sessionIdentity);
        try
        {
            afterMembers = IndexCollectionMembers(parts,
                await ReadCollectionMembersAsync(parts, cancellationToken).ConfigureAwait(false));
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The collection disappeared during document-view construction.", innerException: exception);
        }
        if (!JsonNode.DeepEquals(members, afterMembers))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The collection changed during document-view construction.");
        }
        if (capturedMeta is not null)
        {
            await VerifyResourceMetaAsync(metaGroupNode!.Value, metaBinding!, parts, capturedMeta, includeLabels: false,
                cancellationToken).ConfigureAwait(false);
            if (result.Count != 0 && result.Count(static member =>
                    member.Value is JsonObject version && version["isdefault"]?.GetValue<bool>() == true) != 1)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Versions collection does not identify exactly one default Version.");
            }
        }
        return result;
    }

    private static void RequireResourceInlineNavigation(IReadOnlyList<string>? inline, bool hasDocument)
    {
        if (inline is not null && (!ProducerViewOptions.Includes(inline, "meta") ||
            hasDocument && !ProducerViewOptions.Includes(inline, "versions") ||
            !hasDocument && ProducerViewOptions.Includes(inline, "versions", configuration: true)))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The selected Resource view cannot supply the requested collections and its required navigation without a Core API URL.");
        }
    }

    private async ValueTask<JsonElement> ReadCollectionMembersAsync(string[] parts,
        CancellationToken cancellationToken)
    {
        if (parts.Length == 1)
        {
            return await _reader.ReadGroupCollectionAsync(_registryRoot, parts[0], GroupType(parts[0]),
                _types.GroupCollectionType, cancellationToken).ConfigureAwait(false);
        }
        if (parts.Length == 3)
        {
            var (groupNode, binding) = await ResolveResourceParentAsync(parts, cancellationToken).ConfigureAwait(false);
            return binding.IsMetadataOnly
                ? await _reader.ReadMetadataResourceCollectionAsync(groupNode, XidOf(parts[..2]), parts[2],
                    binding.ResourceType, cancellationToken).ConfigureAwait(false)
                : await _reader.ReadResourceCollectionAsync(groupNode, XidOf(parts[..2]), parts[2],
                    binding.ResourceType, cancellationToken).ConfigureAwait(false);
        }
        if (parts.Length == 5 && parts[4] == "versions")
        {
            var (groupNode, binding) = await ResolveResourceParentAsync(parts[..4], cancellationToken)
                .ConfigureAwait(false);
            return await _reader.ReadVersionCollectionAsync(groupNode, XidOf(parts[..2]), parts[2], parts[3],
                binding.ResourceType, binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
        }
        throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The OPC UA source does not support this collection path shape.");
    }

    private JsonObject IndexCollectionMembers(string[] parts, JsonElement members)
    {
        var idName = parts.Length switch
        {
            1 => GroupDefinition(parts[0]).Singular + "id",
            3 => ResourceDefinition(parts[0], parts[2]).Singular + "id",
            _ => "versionid"
        };
        var indexed = new JsonObject();
        var folded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members.EnumerateArray())
        {
            if (!member.TryGetProperty(idName, out var idValue) || idValue.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(idValue.GetString()))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"A {idName} is missing from the OPC UA collection.");
            }
            var id = idValue.GetString()!;
            if (!folded.Add(id))
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    "The OPC UA collection contains case-insensitively colliding identifiers.");
            }
            indexed.Add(id, JsonNode.Parse(member.GetRawText()));
        }
        return indexed;
    }

    private async ValueTask VerifyResourceMetaAsync(NodeId groupNode, OpcUaResourceTypeBinding binding,
        string[] parts, JsonObject before, bool includeLabels, CancellationToken cancellationToken)
    {
        JsonObject after;
        try
        {
            after = Object(await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false));
            if (includeLabels && !after.ContainsKey("xref"))
            {
                AddLabels(after, await _reader.ReadOptionalMetaLabelsAsync(groupNode, XidOf(parts[..2]),
                    parts[2], parts[3], binding.ResourceType, _types.AttributesType, cancellationToken)
                    .ConfigureAwait(false));
            }
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "Resource Meta disappeared during document-view construction.", innerException: exception);
        }
        if (!JsonNode.DeepEquals(before, after))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "Resource Meta changed during document-view construction.");
        }
    }

    private async ValueTask<FederationReadResult> ReadDocumentAsync(FederationReadRequest request,
        bool followedXref, CancellationToken cancellationToken, int? maximumBytes = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        var parts = ParseParts(request.Target);
        if (parts.Length is not (4 or 6))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "An OPC UA document read targets a Resource or an exact Version.");
        }
        if (parts.Length == 6 && parts[4] != "versions")
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "An exact Version document path must contain the versions segment.");
        }
        var bindingForDocument = ResourceType(parts[0], parts[2]);
        if (bindingForDocument.IsMetadataOnly)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The resource model declares hasdocument=false.");
        }
        var (groupNode, binding) = await ResolveResourceParentAsync(parts[..4], cancellationToken)
            .ConfigureAwait(false);
        var meta = await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false);
        if (meta.TryGetProperty("xref", out var xref))
        {
            if (followedXref)
            {
                throw new FederationException(FederationErrorCode.NotFound,
                    "A second alias hop has no retrievable Document.");
            }
            var targetParts = ValidateXref(parts, xref.GetString()!);
            if (parts.Length == 6)
            {
                targetParts = [.. targetParts, "versions", parts[5]];
            }
            FederationReadResult targetDocument;
            try
            {
                targetDocument = await ReadDocumentAsync(new(FederationOperation.Document, XidOf(targetParts)), true,
                    cancellationToken, maximumBytes).ConfigureAwait(false);
            }
            catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
            {
                await VerifyAliasMetaAsync().ConfigureAwait(false);
                throw;
            }
            await VerifyAliasMetaAsync().ConfigureAwait(false);
            return targetDocument;
        }

        var versionId = parts.Length == 6
            ? parts[5]
            : meta.TryGetProperty("defaultversionid", out var defaultId) &&
                defaultId.ValueKind == JsonValueKind.String
                ? defaultId.GetString()!
                : throw new FederationException(FederationErrorCode.InvalidPackage,
                    "Resource Meta has no defaultversionid for document selection.");
        var selectedVersionXid = XidOf([.. parts[..4], "versions", versionId]);
        var firstSnapshot = await _reader.ReadResourceWithExternalReferenceAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, versionId,
            binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
        var selected = firstSnapshot.Projection.Metadata;
        var contentType = selected.TryGetProperty("contenttype", out var contentTypeValue) &&
            contentTypeValue.ValueKind == JsonValueKind.String ? contentTypeValue.GetString() : null;
        var snapshot = await _reader.ReadResourceWithExternalReferenceAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, versionId,
            binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
        EnsureSameSelection(firstSnapshot, snapshot);
        var externalReference = snapshot.ExternalReference;
        var resourceUrl = snapshot.Projection.ResourceUrl;
        var useResourceUrl = resourceUrl?.Mapping.Kind == OpcUaResourceUrlKind.DomainDocument &&
            (externalReference is null ||
             resourceUrl.Mapping.ConflictResolution == OpcUaResourceUrlConflictResolution.UseResourceUrl);
        if (useResourceUrl)
        {
            await VerifyExternalSelectionAsync(snapshot).ConfigureAwait(false);
            var descriptor = new JsonObject { ["kind"] = "external", ["uri"] = resourceUrl!.Value };
            if (resourceUrl.Mapping.RelativeBase is { } baseUri)
            {
                descriptor["base"] = baseUri.OriginalString;
            }
            return FederationReadResult.FromExternalDocument(selectedVersionXid, Context,
                RegistryJson.Parse(descriptor.ToJsonString()).RootElement);
        }
        if (externalReference is { } selectedReference)
        {
            await VerifyExternalSelectionAsync(snapshot).ConfigureAwait(false);
            var externalNodeId = await _reader.Session.MapExternalNodeIdAsync(selectedReference,
                cancellationToken).ConfigureAwait(false);
            var descriptor = new JsonObject
            {
                ["kind"] = "external",
                ["binding"] = "opcua",
                ["expandednodeid"] = new JsonObject
                {
                    ["serverapplicationuri"] = externalNodeId.ServerApplicationUri,
                    ["namespaceuri"] = externalNodeId.NamespaceUri,
                    ["identifiertype"] = externalNodeId.IdentifierType.ToString(),
                    ["identifier"] = externalNodeId.Identifier switch
                    {
                        uint numeric => JsonValue.Create(numeric),
                        string text => JsonValue.Create(text),
                        Guid guid => JsonValue.Create(guid),
                        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
                        _ => throw new FederationException(FederationErrorCode.InvalidPackage,
                            "The external OPC UA identifier type is not supported.")
                    }
                }
            };
            return FederationReadResult.FromExternalDocument(selectedVersionXid, Context,
                RegistryJson.Parse(descriptor.ToJsonString()).RootElement);
        }

        var file = await _reader.ResolveResourceDocumentAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, versionId,
            binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
        RequireSameSession(_reader, _sessionIdentity);
        var document = maximumBytes is { } limit
            ? await _reader.ReadFileWithinBudgetAsync(file, limit, cancellationToken).ConfigureAwait(false)
            : await _reader.ReadFileAsync(file, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireSameSession(_reader, _sessionIdentity);
        var afterVersion = await _reader.ReadResourceWithExternalReferenceAsync(groupNode, XidOf(parts[..2]),
            parts[2], parts[3], binding.ResourceType, versionId,
            binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSameSelection(snapshot, afterVersion);
        if (parts.Length == 4)
        {
            await VerifyDefaultMetaAsync().ConfigureAwait(false);
        }
        return FederationReadResult.FromDocument(selectedVersionXid, Context,
            new FederationDocument(document, contentType));

        async ValueTask VerifyExternalSelectionAsync(
            (OpcUaResourceProjection Projection, ExpandedNodeId? ExternalReference) before)
        {
            var after = await _reader.ReadResourceWithExternalReferenceAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, versionId,
                binding.ResourceVersionsType, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSameSelection(before, after);
            if (parts.Length == 4)
            {
                await VerifyDefaultMetaAsync().ConfigureAwait(false);
            }
        }

        async ValueTask VerifyDefaultMetaAsync()
        {
            var after = await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!JsonNode.DeepEquals(JsonNode.Parse(meta.GetRawText()), JsonNode.Parse(after.GetRawText())))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "Resource Meta changed while selecting and reading the default Version document.");
            }
        }

        async ValueTask VerifyAliasMetaAsync()
        {
            var after = await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
                parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!JsonNode.DeepEquals(JsonNode.Parse(meta.GetRawText()), JsonNode.Parse(after.GetRawText())))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "Resource Meta changed while reading the alias target document.");
            }
        }
    }

    private static void EnsureSameSelection(
        (OpcUaResourceProjection Projection, ExpandedNodeId? ExternalReference) before,
        (OpcUaResourceProjection Projection, ExpandedNodeId? ExternalReference) after)
    {
        EnsureSameProjection(before.Projection, after.Projection);
        if (!Equals(before.ExternalReference, after.ExternalReference))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The selected Version changed while reading its document.");
        }
    }

    private static void EnsureSameProjection(OpcUaResourceProjection before, OpcUaResourceProjection after)
    {
        if (!OpcUaRegistryReader.ResourceProjectionsEqual(before, after))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The selected Version changed while reading its document.");
        }
    }

    private JsonObject AliasResource(string[] parts, JsonObject meta, string pointer) => new()
    {
        [ResourceDefinition(parts[0], parts[2]).Singular + "id"] = parts[3],
        ["xid"] = XidOf(parts),
        ["self"] = Fragment(pointer),
        ["metaurl"] = Fragment(pointer + "/meta"),
        ["meta"] = AliasMeta(parts, meta, pointer + "/meta")
    };

    private JsonObject AliasMeta(string[] parts, JsonObject meta, string pointer)
    {
        if (meta["xref"] is not JsonValue value || !value.TryGetValue<string>(out var xref) ||
            string.IsNullOrEmpty(xref))
        {
            throw MalformedXref();
        }
        _ = ValidateXref(parts, xref);
        return new JsonObject
        {
            [ResourceDefinition(parts[0], parts[2]).Singular + "id"] = parts[3],
            ["xid"] = XidOf([.. parts[..4], "meta"]),
            ["self"] = Fragment(pointer),
            ["xref"] = xref
        };
    }

    private async ValueTask<(JsonElement Labels, JsonObject? Target, bool IsAlias)> ResourceSelectionLabelsAsync(
        string[] parts, JsonElement resource, CancellationToken cancellationToken)
    {
        if (!resource.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The Resource has no Meta for label selection.");
        }
        if (!meta.TryGetProperty("xref", out var xref))
        {
            return (DefaultVersionLabels(parts, resource), null, false);
        }

        var target = ValidateXref(parts, xref.GetString()!);
        JsonElement labels;
        JsonObject? targetEntity;
        try
        {
            targetEntity = await BuildResourceAsync(target, "/selection", cancellationToken)
                .ConfigureAwait(false);
            using var targetDocument = JsonDocument.Parse(targetEntity.ToJsonString());
            var observedLabels = DefaultVersionLabels(target, targetDocument.RootElement);
            labels = observedLabels.ValueKind == JsonValueKind.Undefined ? default : observedLabels.Clone();
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            labels = default;
            targetEntity = null;
        }

        JsonElement after;
        try
        {
            var (groupNode, binding) = await ResolveResourceParentAsync(parts, cancellationToken).ConfigureAwait(false);
            if (binding.IsMetadataOnly)
            {
                var source = await _reader.ReadMetadataResourceAsync(groupNode, XidOf(parts[..2]),
                    parts[2], parts[3], binding.ResourceType, cancellationToken: cancellationToken).ConfigureAwait(false);
                after = source.TryGetProperty("meta", out var observedMeta) ? observedMeta : default;
            }
            else
            {
                after = await _reader.ReadResourceMetaPropertiesAsync(groupNode, XidOf(parts[..2]),
                    parts[2], parts[3], binding.ResourceType, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The source alias disappeared while selecting its target's labels.", innerException: exception);
        }
        if (after.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "Resource Meta disappeared while selecting an alias by its target's labels.");
        }
        if (!after.TryGetProperty("xref", out var afterXref) ||
            afterXref.ValueKind != JsonValueKind.String ||
            !string.Equals(xref.GetString(), afterXref.GetString(), StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "Resource Meta changed while selecting an alias by its target's labels.");
        }
        return (labels, targetEntity, true);
    }

    private JsonElement DefaultVersionLabels(string[] parts, JsonElement resource)
    {
        if (resource.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("xref", out _))
        {
            return default;
        }
        if (ResourceType(parts[0], parts[2]).IsMetadataOnly)
        {
            return resource.TryGetProperty("labels", out var metadataLabels) ? metadataLabels : default;
        }
        if (!resource.TryGetProperty("meta", out meta) || meta.ValueKind != JsonValueKind.Object ||
            !meta.TryGetProperty("defaultversionid", out var defaultId) ||
            defaultId.ValueKind != JsonValueKind.String ||
            !resource.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Object ||
            !versions.TryGetProperty(defaultId.GetString()!, out var version) ||
            version.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The Resource has no selected Version for label selection.");
        }
        return version.TryGetProperty("labels", out var labels) ? labels : default;
    }

    private void RejectAliasVersionView(string[] parts, JsonElement meta)
    {
        if (meta.TryGetProperty("xref", out var xref))
        {
            if (xref.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(xref.GetString()))
            {
                throw MalformedXref();
            }
            _ = ValidateXref(parts, xref.GetString()!);
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "An alias has no local Version hierarchy in Core document view.", "cannot_doc_xref");
        }
    }

    private static FederationException MalformedXref() => new(FederationErrorCode.InvalidPackage,
        "MetaXref must name a same-typed Resource in the selected Registry.", "malformed_xref");

    private string[] ValidateXref(string[] source, string xref)
    {
        string[] parts;
        try
        {
            var target = new FederationReadRequest(FederationOperation.Entity, xref);
            parts = ParseParts(target.Target);
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.InvalidPackage)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "MetaXref must name a same-typed Resource in the selected Registry.", "malformed_xref", exception);
        }
        if (parts.Length != 4 ||
            !Model.Groups.TryGetValue(parts[0], out var group) ||
            !group.Resources.TryGetValue(parts[2], out var definition) ||
            !ReferenceEquals(ResourceDefinition(source[0], source[2]), definition))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "MetaXref must name a same-typed Resource in the selected Registry.", "malformed_xref");
        }
        return parts;
    }

    private async ValueTask<(NodeId Collection, OpcUaResourceTypeBinding Binding)> ResolveResourceParentAsync(
        string[] parts, CancellationToken cancellationToken)
    {
        if (parts.Length < 3)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A Resource operation requires a Group and a Resource collection.");
        }
        var groupNode = await _reader.ResolveGroupNodeAsync(_registryRoot, parts[0], parts[1],
            GroupType(parts[0]), _types.GroupCollectionType, cancellationToken).ConfigureAwait(false);
        var collection = await _reader.ResolveResourceCollectionNodeAsync(groupNode, XidOf(parts[..2]), parts[2],
            _types.ResourceCollectionType, cancellationToken).ConfigureAwait(false);
        return (collection, ResourceType(parts[0], parts[2]));
    }

    private NodeId GroupType(string collection)
    {
        _ = GroupDefinition(collection);
        return _types.GroupTypes.TryGetValue(collection, out var type)
            ? type
            : throw new FederationException(FederationErrorCode.UnsupportedOperation,
                $"No OPC UA GroupType mapping was supplied for model collection '{collection}'.");
    }

    private RegistryGroupDefinition GroupDefinition(string collection) =>
        Model.Groups.TryGetValue(collection, out var group)
            ? group
            : throw new FederationException(FederationErrorCode.NotFound,
                $"The Registry Model has no group collection '{collection}'.");

    private RegistryResourceDefinition ResourceDefinition(string groupCollection, string resourceCollection)
    {
        var group = GroupDefinition(groupCollection);
        return group.Resources.TryGetValue(resourceCollection, out var definition)
            ? definition
            : throw new FederationException(FederationErrorCode.NotFound,
                $"The Registry Model has no resource collection '{resourceCollection}' in '{groupCollection}'.");
    }

    private OpcUaResourceTypeBinding ResourceType(string groupCollection, string resourceCollection) =>
        _types.RequireResource(groupCollection, resourceCollection, ResourceDefinition(groupCollection, resourceCollection));

    private static void ValidateEntityPath(string[] parts)
    {
        if (parts.Length is not (0 or 2 or 4 or 5 or 6) ||
            parts.Length == 5 && parts[4] != "meta" ||
            parts.Length == 6 && parts[4] != "versions")
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OPC UA source does not support this entity path shape.");
        }
    }

    private static void ValidateCollectionPath(string[] parts)
    {
        if (parts.Length is not (1 or 3 or 5) || parts.Length == 5 && parts[4] != "versions")
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OPC UA source does not support this collection path shape.");
        }
    }

    private static string[] ParseParts(string xid) => xid == "/"
        ? []
        : xid[1..].Split('/').Select(Uri.UnescapeDataString).ToArray();

    private static string XidOf(IEnumerable<string> parts) =>
        "/" + string.Join('/', parts.Select(Uri.EscapeDataString));

    private static string Kind(int segments) => segments switch
    {
        0 => "registry",
        2 => "group",
        4 => "resource",
        5 => "meta",
        6 => "version",
        _ => throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The OPC UA source does not support this entity path shape.")
    };

    private static string PointerToken(string token) =>
        token.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string Fragment(string pointer) => "#" + pointer;

    private static JsonObject Object(JsonElement element) =>
        JsonNode.Parse(element.GetRawText())!.AsObject();

    private static void AddLabels(JsonObject entity, JsonElement? labels)
    {
        if (labels is { } map)
        {
            entity["labels"] = JsonNode.Parse(map.GetRawText());
        }
    }

    private static void RebasePointers(JsonNode node, string from, string to)
    {
        if (node is JsonObject obj)
        {
            foreach (var entry in obj.ToArray())
            {
                if (entry.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                    (entry.Key == "self" || entry.Key == "shortself" ||
                     entry.Key.EndsWith("url", StringComparison.Ordinal)))
                {
                    var prefix = Fragment(from);
                    if (text == prefix || text.StartsWith(prefix + "/", StringComparison.Ordinal))
                    {
                        obj[entry.Key] = Fragment(to) + text[prefix.Length..];
                    }
                }
                else if (entry.Value is not null)
                {
                    RebasePointers(entry.Value, from, to);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                if (item is not null)
                {
                    RebasePointers(item, from, to);
                }
            }
        }
    }

    private FederationReadResult Metadata(string selectedXid, JsonObject metadata)
    {
        RegistryJson output;
        try
        {
            output = RegistryJson.Create(writer => metadata.WriteTo(writer));
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The OPC UA metadata response exceeds the JSON budget.", exception.Diagnostic.Code, exception);
        }
        RequireSameSession(_reader, _sessionIdentity);
        return FederationReadResult.FromMetadata(selectedXid, Context, output.RootElement);
    }
}
