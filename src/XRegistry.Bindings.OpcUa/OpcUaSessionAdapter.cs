// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Opc.Ua;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>Implements the OPC UA operations used by Registry reads and document replacement.</summary>
public sealed partial class OpcUaSessionAdapter : IOpcUaRegistrySession
{
    private const int MaxSubtypeDepth = 32;
    private const int MaxReferencesPerBrowse = 1_000_000;
    private static readonly Lazy<ITelemetryContext> s_telemetry =
        new(() => DefaultTelemetry.Create(static _ => { }));
    private readonly ISessionClient session;
    private readonly NodeId registryType;
    private readonly uint maxReferencesPerNode;
    private readonly int maxBrowsePages;
    private readonly ConcurrentDictionary<(NodeId Session, NodeId File, uint Handle), byte> readHandles = new();
    private NamespaceTable? namespaceUris;
    private NodeId namespaceSession;

    /// <summary>Creates an adapter; <paramref name="registryType"/> is the server's RegistryType NodeId.</summary>
    public OpcUaSessionAdapter(ISessionClient session, NodeId registryType, uint maxReferencesPerNode = 1000,
        int maxBrowsePages = 10_000)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfZero(maxReferencesPerNode);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBrowsePages);
        this.session = session;
        this.registryType = registryType;
        this.maxReferencesPerNode = maxReferencesPerNode;
        this.maxBrowsePages = maxBrowsePages;
    }

    /// <inheritdoc />
    public NodeId? SessionIdentity => session.SessionId;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<string>> ReadServerArrayAsync(CancellationToken cancellationToken) =>
        ReadStringArrayAsync(new NodeId(2254u, 0), "ServerArray", cancellationToken);

    /// <inheritdoc />
    public async ValueTask<NamespaceTable> ReadNamespaceArrayAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceSession = session.SessionId;
        var values = await ReadStringArrayAsync(new NodeId(2255u, 0), "NamespaceArray", cancellationToken)
            .ConfigureAwait(false);
        RequireFileSession(sourceSession);
        cancellationToken.ThrowIfCancellationRequested();
        namespaceUris = new NamespaceTable(values);
        namespaceSession = sourceSession;
        return namespaceUris;
    }

    /// <inheritdoc />
    public async ValueTask<OpcUaExternalNodeId> MapExternalNodeIdAsync(ExpandedNodeId nodeId,
        CancellationToken cancellationToken)
    {
        if (nodeId.IsNull)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The OPC UA ExternalReference is a null ExpandedNodeId.");
        }

        var serverArray = await ReadServerArrayAsync(cancellationToken)
            .ConfigureAwait(false);
        if (nodeId.ServerIndex >= serverArray.Count)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The ExpandedNodeId ServerIndex is outside the source ServerArray.");
        }

        var serverApplicationUri = serverArray[checked((int)nodeId.ServerIndex)];
        if (string.IsNullOrEmpty(serverApplicationUri))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The ExpandedNodeId ServerIndex does not identify a nonempty Application URI.");
        }

        string namespaceUri;
        if (!string.IsNullOrEmpty(nodeId.NamespaceUri))
        {
            namespaceUri = nodeId.NamespaceUri;
        }
        else
        {
            var namespaceArray = await ReadStringArrayAsync(new NodeId(2255u, 0), "NamespaceArray",
                cancellationToken).ConfigureAwait(false);
            if (nodeId.NamespaceIndex >= namespaceArray.Count)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The ExpandedNodeId NamespaceIndex is outside the source NamespaceArray.");
            }

            namespaceUri = namespaceArray[nodeId.NamespaceIndex];
            if (string.IsNullOrEmpty(namespaceUri))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The ExpandedNodeId NamespaceIndex does not identify a nonempty namespace URI.");
            }
        }

        return OpcUaExternalNodeId.FromExpandedNodeId(nodeId, serverApplicationUri, namespaceUri);
    }

    /// <summary>Reads the qualified Resource and Version identifiers from an exact local document
    /// Version by following inverse Organizes and HasComponent in the same Session.</summary>
    public async ValueTask<(RegistryId ResourceId, RegistryId VersionId)> ReadVersionIdentityAsync(
        NodeId version, OpcUaResourceTypeBinding binding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (version.IsNull || binding.IsMetadataOnly)
        {
            throw new ArgumentException("An exact document Version and document Resource mapping are required.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var source = session.SessionId;
        var namespaces = namespaceUris is not null && namespaceSession == source ? namespaceUris :
            await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        RequireFileSession(source);
        var companion = namespaces.GetIndex("http://opcfoundation.org/UA/xRegistry/");
        if (companion is <= 0 or > ushort.MaxValue)
        {
            throw Invalid("The Server does not declare the xRegistry namespace.");
        }
        var name = await ReadAttributeAsync(version, Attributes.BrowseName, source, cancellationToken).ConfigureAwait(false);
        if (!name.TryGetValue(out QualifiedName versionName) || versionName.NamespaceIndex != companion ||
            versionName.Name is not { } versionId || !RegistryId.IsValid(versionId))
        {
            throw Invalid("The Version has no valid xRegistry-qualified identifier.");
        }
        var versions = await ParentAsync(version, ReferenceTypeIds.Organizes).ConfigureAwait(false);
        if (versions.BrowseName != new QualifiedName("Versions", (ushort)companion))
        {
            throw Invalid("The Version must be organized by the qualified Versions component.");
        }
        var container = Local(versions.NodeId);
        var resource = await ParentAsync(container, ReferenceTypeIds.HasComponent).ConfigureAwait(false);
        if (Local(resource.NodeId) == version || resource.BrowseName.NamespaceIndex != companion ||
            resource.BrowseName.Name is not { } resourceId || !RegistryId.IsValid(resourceId))
        {
            throw Invalid("The logical Resource must be distinct and have an xRegistry-qualified identifier.");
        }
        var definitions = await BrowseOnce(version, BrowseDirection.Forward, ReferenceTypeIds.HasTypeDefinition,
            cancellationToken, source).ConfigureAwait(false);
        if (definitions.Count != 1 || !definitions[0].IsForward ||
            definitions[0].ReferenceTypeId != ReferenceTypeIds.HasTypeDefinition ||
            definitions[0].NodeClass != NodeClass.ObjectType ||
            definitions[0].NodeId.ServerIndex != 0 || Local(definitions[0].NodeId) != Local(resource.TypeDefinition))
        {
            throw Invalid("The Version and logical Resource must share one local ResourceType.");
        }
        await CheckTypeAsync(Local(versions.TypeDefinition), binding.ResourceVersionsType).ConfigureAwait(false);
        await CheckTypeAsync(Local(resource.TypeDefinition), binding.ResourceType).ConfigureAwait(false);
        return (RegistryId.Parse(resourceId), RegistryId.Parse(versionId));

        async ValueTask<ReferenceDescription> ParentAsync(NodeId node, NodeId reference)
        {
            var parents = await BrowseOnce(node, BrowseDirection.Inverse, reference, cancellationToken, source)
                .ConfigureAwait(false);
            if (parents.Count != 1 || parents[0].IsForward || parents[0].ReferenceTypeId != reference ||
                parents[0].NodeClass != NodeClass.Object || parents[0].NodeId.ServerIndex != 0 ||
                parents[0].TypeDefinition.IsNull || parents[0].TypeDefinition.ServerIndex != 0 ||
                Local(parents[0].NodeId) == node)
            {
                throw Invalid("Expected one distinct local Object on the inverse Version ownership path.");
            }
            return parents[0];
        }

        async ValueTask CheckTypeAsync(NodeId actual, NodeId expected)
        {
            if (!await IsTypeOrSubtypeAsync(actual, expected, NodeClass.ObjectType, cancellationToken,
                    expectedSession: source).ConfigureAwait(false) ||
                !await IsConcreteObjectTypeAsync(actual, cancellationToken).ConfigureAwait(false))
            {
                throw Invalid("The Version ownership path has an unexpected or abstract ObjectType.");
            }
            RequireFileSession(source);
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsRegistryNodeAsync(NodeId node, CancellationToken cancellationToken)
    {
        var initialSession = session.SessionId;
        var nodeClass = await ReadAttributeAsync(node, Attributes.NodeClass, initialSession, cancellationToken)
            .ConfigureAwait(false);
        if (!nodeClass.TryGetValue(out int actualClass) || actualClass != (int)NodeClass.Object)
        {
            throw Invalid("The OPC UA Registry root must be an Object.");
        }
        var definitions = await BrowseOnce(node, BrowseDirection.Forward, ReferenceTypeIds.HasTypeDefinition,
            cancellationToken, initialSession).ConfigureAwait(false);
        if (definitions.Count != 1 || definitions[0].NodeClass != NodeClass.ObjectType ||
            definitions[0].NodeId.ServerIndex != 0)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The OPC UA Registry root must have one local ObjectType TypeDefinition.");
        }
        var type = Local(definitions[0].NodeId);
        var abstractAttribute = await ReadAttributeAsync(type, Attributes.IsAbstract, initialSession, cancellationToken)
            .ConfigureAwait(false);
        if (!abstractAttribute.TryGetValue(out bool isAbstract) || isAbstract ||
            !await IsTypeOrSubtypeAsync(type, registryType, NodeClass.ObjectType, cancellationToken,
                expectedSession: initialSession).ConfigureAwait(false))
        {
            throw Invalid("The OPC UA Registry root must have a concrete RegistryType or subtype.");
        }
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<bool> IsConcreteObjectTypeAsync(NodeId type, CancellationToken cancellationToken)
    {
        var initialSession = session.SessionId;
        var nodeClass = await ReadAttributeAsync(type, Attributes.NodeClass, initialSession, cancellationToken)
            .ConfigureAwait(false);
        if (!nodeClass.TryGetValue(out int actualClass) || actualClass != (int)NodeClass.ObjectType)
        {
            return false;
        }
        var attribute = await ReadAttributeAsync(type, Attributes.IsAbstract, initialSession, cancellationToken)
            .ConfigureAwait(false);
        return attribute.TryGetValue(out bool isAbstract) && !isAbstract;
    }

    private async ValueTask<Variant> ReadAttributeAsync(NodeId target, uint attribute, NodeId initialSession,
        CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = target, AttributeId = attribute }], cancellationToken)).ConfigureAwait(false);
        RequireFileSession(initialSession);
        return Single(response.Results, static value => value.StatusCode, response.DiagnosticInfos, response.ResponseHeader)
            .WrappedValue;
    }

    /// <inheritdoc />
    public ValueTask<bool> IsTypeOrSubtypeAsync(NodeId actualType, NodeId declaredType,
        CancellationToken cancellationToken) =>
        IsTypeOrSubtypeAsync(actualType, declaredType, NodeClass.ObjectType, cancellationToken);

    /// <inheritdoc />
    public ValueTask<bool> IsReferenceTypeOrSubtypeAsync(NodeId actualType, NodeId declaredType,
        CancellationToken cancellationToken) =>
        IsTypeOrSubtypeAsync(actualType, declaredType, NodeClass.ReferenceType, cancellationToken);

    private async ValueTask<bool> IsTypeOrSubtypeAsync(NodeId actualType, NodeId declaredType,
        NodeClass nodeClass, CancellationToken cancellationToken, QualifiedName? requiredType = null,
        NodeId? expectedSession = null)
    {
        var current = actualType;
        var visited = new HashSet<NodeId>();
        if (requiredType is not null)
        {
            if (current == declaredType) { return false; }
            var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = current, AttributeId = Attributes.BrowseName }], cancellationToken)).ConfigureAwait(false);
            if (expectedSession is { } id) { RequireFileSession(id); }
            var result = Single(response.Results, static value => value.StatusCode, response.DiagnosticInfos, response.ResponseHeader);
            if (!result.WrappedValue.TryGetValue(out QualifiedName name))
            {
                throw Invalid("The OPC UA type has no qualified BrowseName.");
            }
            if (name == requiredType) { requiredType = null; }
        }
        for (var depth = 0; depth < MaxSubtypeDepth && !current.IsNull; depth++)
        {
            if (current == declaredType)
            {
                return requiredType is null;
            }
            if (!visited.Add(current))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The OPC UA {nodeClass} hierarchy contains a cycle.");
            }
            var parents = await BrowseOnce(current, BrowseDirection.Inverse, ReferenceTypeIds.HasSubtype,
                cancellationToken, expectedSession).ConfigureAwait(false);
            if (parents.Count == 0)
            {
                if (nodeClass == NodeClass.ReferenceType && current != ReferenceTypeIds.References)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "The OPC UA ReferenceType hierarchy is missing a supertype.");
                }
                return false;
            }
            if (parents.Count != 1)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"An OPC UA {nodeClass} has competing supertypes.");
            }
            if (parents[0].NodeClass != nodeClass)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The OPC UA {nodeClass} hierarchy contains a supertype of a different NodeClass.");
            }
            if (expectedSession is not null && parents[0].NodeId.ServerIndex != 0)
            {
                throw Invalid("The OPC UA type hierarchy must be local to the verified Session.");
            }
            current = Local(parents[0].NodeId);
            if (requiredType is not null && parents[0].BrowseName == requiredType && current != declaredType)
            {
                requiredType = null;
            }
        }
        if (!current.IsNull)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                $"The OPC UA {nodeClass} hierarchy exceeds the subtype-depth budget.");
        }
        return false;
    }

    /// <inheritdoc />
    public async ValueTask<OpcUaBrowsePage> BrowseAsync(NodeId node, CancellationToken cancellationToken)
    {
        var identity = session.SessionId;
        var response = await InvokeAsync(() => session.BrowseAsync(new RequestHeader(), new ViewDescription(), maxReferencesPerNode,
            [Describe(node, BrowseDirection.Forward, ReferenceTypeIds.HierarchicalReferences)],
            cancellationToken)).ConfigureAwait(false);
        RequireBrowseSession(identity, response.Results, response.DiagnosticInfos, response.ResponseHeader);
        return await ToPageAsync(response.Results, response.DiagnosticInfos, response.ResponseHeader)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<OpcUaBrowsePage> BrowseNextAsync(byte[] continuationPoint, bool release,
        CancellationToken cancellationToken)
    {
        var identity = session.SessionId;
        var response = await InvokeAsync(() => session.BrowseNextAsync(new RequestHeader(), release,
            [new ByteString(continuationPoint)], cancellationToken)).ConfigureAwait(false);
        RequireBrowseSession(identity, response.Results, response.DiagnosticInfos, response.ResponseHeader);
        if (release)
        {
            _ = Single(response.Results, static result => result.StatusCode,
                response.DiagnosticInfos, response.ResponseHeader);
            return new OpcUaBrowsePage([]);
        }
        return await ToPageAsync(response.Results, response.DiagnosticInfos, response.ResponseHeader,
            continuationPoint).ConfigureAwait(false);
    }

    private void RequireBrowseSession(NodeId identity, ArrayOf<BrowseResult> results,
        ArrayOf<DiagnosticInfo> diagnostics, ResponseHeader? header)
    {
        if (session.SessionId == identity) { return; }
        namespaceUris = null;
        try
        {
            _ = Single(results, static result => result.StatusCode, diagnostics, header);
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The OPC UA Session changed during Browse.");
        }
        catch (FederationException failure) when (results.ToArray()?.Any(static result => result.ContinuationPoint.Length != 0) == true)
        {
            RetainUnavailableContinuation(failure);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<uint> OpenAsync(NodeId file, byte mode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var writable = (mode & 2) != 0;
        if ((mode & 0xF0) != 0 || (mode & 3) == 0 || (mode & 4) != 0 && !writable)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The FileType Open mode must select Read or Write, clear reserved bits and use EraseExisting only with Write.");
        }
        if (writable)
        {
            RequireMutationSecurity(cancellationToken);
        }
        var sourceSession = session.SessionId;
        var output = await CallFileMethodAsync(file, BrowseNames.Open, [new Variant(mode)],
            writable, cancellationToken)
            .ConfigureAwait(false);
        if (output.Count == 0 || !output[0].TryGetValue(out uint handle))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, "FileType Open returned no handle.");
        }
        if (!writable)
        {
            readHandles[(sourceSession, file, handle)] = 0;
        }
        else
        {
            readHandles.TryRemove((sourceSession, file, handle), out _);
        }
        if (output.Count != 1)
        {
            var failure = new FederationException(FederationErrorCode.InvalidPackage,
                "FileType Open returned an unexpected output count.");
            if (writable) { throw failure; }
            try
            {
                RequireFileSession(sourceSession);
                await CloseAsync(file, handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception closeFailure)
            {
                failure.Data["OpcUa.FileCloseFailure"] = closeFailure;
            }
            throw failure;
        }
        return handle;
    }

    /// <inheritdoc />
    public async ValueTask<byte[]> ReadAsync(NodeId file, uint handle, int length, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        var output = await CallFileMethodAsync(file, BrowseNames.Read, [new Variant(handle), new Variant(length)],
            mutation: false, cancellationToken).ConfigureAwait(false);
        if (output.Count != 1 || !output[0].TryGetValue(out ByteString data))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, "FileType Read returned no data.");
        }
        if (data.Length > length)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The FileType Read returned more bytes than requested.");
        }
        return data.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask SetPositionAsync(NodeId file, uint handle, ulong position,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!readHandles.ContainsKey((session.SessionId, file, handle)))
        {
            RequireMutationSecurity(cancellationToken);
        }
        var output = await CallFileMethodAsync(file, BrowseNames.SetPosition, [new Variant(handle), new Variant(position)],
            !readHandles.ContainsKey((session.SessionId, file, handle)), cancellationToken).ConfigureAwait(false);
        RequireNoFileOutputs(output, BrowseNames.SetPosition);
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(NodeId file, uint handle, byte[] data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        RequireMutationSecurity(cancellationToken);
        var output = await CallFileMethodAsync(file, BrowseNames.Write,
            [new Variant(handle), new Variant(new ByteString(data))], mutation: true, cancellationToken)
            .ConfigureAwait(false);
        RequireNoFileOutputs(output, BrowseNames.Write);
    }

    /// <inheritdoc />
    public async ValueTask WriteValueAsync(NodeId variable, Variant value, CancellationToken cancellationToken)
    {
        RequireMutationSecurity(cancellationToken);
        var response = await InvokeAsync(() => session.WriteAsync(new RequestHeader(),
            [new WriteValue
            {
                NodeId = variable,
                AttributeId = Attributes.Value,
                Value = new DataValue(value),
            }], cancellationToken)).ConfigureAwait(false);
        _ = Single(response.Results, static status => status,
            response.DiagnosticInfos, response.ResponseHeader);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<Variant>> CallMethodAsync(NodeId target, string methodBrowseName,
        IReadOnlyList<Variant> inputArguments, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(methodBrowseName);
        ArgumentNullException.ThrowIfNull(inputArguments);
        RequireMutationSecurity(cancellationToken);
        var sourceSession = session.SessionId;
        if (namespaceUris is null || namespaceSession != sourceSession)
        {
            _ = await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        RequireFileSession(sourceSession);
        var output = await CallNamedMethodAsync(target, methodBrowseName, inputArguments.ToArray(),
            mutation: true, cancellationToken, expectedSession: sourceSession).ConfigureAwait(false);
        RequireFileSession(sourceSession);
        return output;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryExportNamespaceAsync(NodeId file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var identity = session.SessionId;
        var references = await BrowseOnce(file, BrowseDirection.Forward, ReferenceTypeIds.HasComponent,
            cancellationToken, identity).ConfigureAwait(false);
        var methods = references.Where(static reference => reference.NodeClass == NodeClass.Method &&
            reference.BrowseName.NamespaceIndex == 0 && reference.BrowseName.Name == BrowseNames.ExportNamespace).ToArray();
        if (methods.Length == 0) { return false; }
        if (methods.Length != 1 || methods[0].NodeId.ServerIndex != 0)
        {
            throw new FederationException(methods.Length != 1 ? FederationErrorCode.Ambiguous : FederationErrorCode.InvalidPackage,
                "ExportNamespace must identify one local Method.");
        }
        RequireMutationSecurity(cancellationToken);
        if (namespaceUris is null || namespaceSession != identity)
        {
            _ = await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        RequireFileSession(identity);
        RequireMutationSecurity(cancellationToken);
        var output = await CallAsync(file, Local(methods[0].NodeId), [], cancellationToken).ConfigureAwait(false);
        RequireFileSession(identity);
        RequireNoFileOutputs(output, BrowseNames.ExportNamespace);
        return true;
    }

    private async ValueTask<IReadOnlyList<Variant>> CallFileMethodAsync(NodeId file, string methodBrowseName,
        Variant[] input, bool mutation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceSession = session.SessionId;
        if (mutation)
        {
            RequireMutationSecurity(cancellationToken);
        }
        if (namespaceUris is null || namespaceSession != sourceSession)
        {
            _ = await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        RequireFileSession(sourceSession);
        var output = await CallNamedMethodAsync(file, methodBrowseName, input, mutation, cancellationToken,
            methodNamespace: 0, expectedSession: sourceSession)
            .ConfigureAwait(false);
        RequireFileSession(sourceSession);
        return output;
    }

    private async ValueTask<IReadOnlyList<Variant>> CallNamedMethodAsync(NodeId target, string methodBrowseName,
        Variant[] input, bool mutation, CancellationToken cancellationToken, ushort? methodNamespace = null,
        NodeId? expectedSession = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var methods = await BrowseOnce(target, BrowseDirection.Forward, ReferenceTypeIds.HierarchicalReferences,
            cancellationToken, expectedSession).ConfigureAwait(false);
        if (expectedSession is { } sourceSession)
        {
            RequireFileSession(sourceSession);
        }
        var matches = methods.Where(reference => reference.NodeClass == NodeClass.Method &&
            (methodNamespace is null || reference.BrowseName.NamespaceIndex == methodNamespace) &&
            string.Equals(reference.BrowseName.Name, methodBrowseName, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1)
        {
            throw new FederationException(matches.Length == 0 ? FederationErrorCode.NotFound :
                FederationErrorCode.Ambiguous, $"The OPC UA Object does not have one {methodBrowseName} Method.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (mutation)
        {
            RequireMutationSecurity(cancellationToken);
        }
        if (matches[0].NodeId.ServerIndex != 0)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected Method is outside the connected Server AddressSpace.");
        }
        if (expectedSession is { } callSession)
        {
            RequireFileSession(callSession);
        }
        return await CallAsync(target, Local(matches[0].NodeId), input, cancellationToken)
            .ConfigureAwait(false);
    }

    private void RequireFileSession(NodeId expectedSession, bool hasContinuation = false)
    {
        if (session.SessionId != expectedSession)
        {
            namespaceUris = null;
            var failure = new FederationException(FederationErrorCode.Unavailable,
                "The OPC UA Session changed during FileTransfer; reopen the file in the selected Session.");
            if (hasContinuation)
            {
                RetainUnavailableContinuation(failure);
            }
            throw failure;
        }
    }

    internal static void RetainUnavailableContinuation(Exception failure) =>
        failure.Data["OpcUa.ContinuationReleaseFailure"] = new FederationException(
            FederationErrorCode.Unavailable,
            "The OPC UA continuation cannot be released in a replacement Session.");

    /// <inheritdoc />
    public async ValueTask<ulong?> ReadFileSizeAsync(NodeId file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceSession = session.SessionId;
        if (namespaceUris is null || namespaceSession != sourceSession)
        {
            _ = await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        RequireFileSession(sourceSession);
        var property = await FindFilePropertyAsync(file, BrowseNames.Size, optional: false,
            sourceSession, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireFileSession(sourceSession);
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = property!.Value, AttributeId = Attributes.Value }],
            cancellationToken)).ConfigureAwait(false);
        RequireFileSession(sourceSession);
        cancellationToken.ThrowIfCancellationRequested();
        var result = Single(response.Results,
            static result => result.StatusCode == StatusCodes.BadNotSupported ? StatusCodes.Good : result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        if (result.StatusCode == StatusCodes.BadNotSupported)
        {
            return null;
        }
        return result.WrappedValue.TryGetValue(out ulong size)
            ? size
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                "FileType Size is not a UInt64.");
    }

    /// <inheritdoc />
    public async ValueTask<uint?> ReadFileMaxByteStringLengthAsync(NodeId file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceSession = session.SessionId;
        if (namespaceUris is null || namespaceSession != sourceSession)
        {
            _ = await ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        RequireFileSession(sourceSession);
        var property = await FindFilePropertyAsync(file, BrowseNames.MaxByteStringLength, optional: true,
            sourceSession, cancellationToken).ConfigureAwait(false);
        property ??= await FindFilePropertyAsync(ObjectIds.Server_ServerCapabilities,
            BrowseNames.MaxByteStringLength, optional: true, sourceSession, cancellationToken).ConfigureAwait(false);
        if (property is null)
        {
            return null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        RequireFileSession(sourceSession);
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = property.Value, AttributeId = Attributes.Value }],
            cancellationToken)).ConfigureAwait(false);
        RequireFileSession(sourceSession);
        cancellationToken.ThrowIfCancellationRequested();
        var result = Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        return result.WrappedValue.TryGetValue(out uint maximum)
            ? maximum
            : throw new FederationException(FederationErrorCode.InvalidPackage,
                "MaxByteStringLength is not a UInt32.");
    }

    private async ValueTask<NodeId?> FindFilePropertyAsync(NodeId owner, string name, bool optional,
        NodeId sourceSession, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RequireFileSession(sourceSession);
        var properties = await BrowseOnce(owner, BrowseDirection.Forward, ReferenceTypeIds.HasProperty,
            cancellationToken, sourceSession).ConfigureAwait(false);
        RequireFileSession(sourceSession);
        cancellationToken.ThrowIfCancellationRequested();
        var matches = properties.Where(property =>
            property.BrowseName.NamespaceIndex == 0 && property.BrowseName.Name == name).ToArray();
        if (matches.Length == 0 && optional)
        {
            return null;
        }
        if (matches.Length != 1)
        {
            throw new FederationException(matches.Length == 0
                ? FederationErrorCode.NotFound : FederationErrorCode.Ambiguous,
                $"The selected Object must expose exactly one namespace-zero {name} Property.");
        }
        var property = matches[0];
        if (property.NodeClass != NodeClass.Variable || property.NodeId.ServerIndex != 0)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"{name} must be a local Variable.");
        }
        return Local(property.NodeId);
    }

    /// <inheritdoc />
    public async ValueTask<string> ReadStringAsync(NodeId variable, CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = variable, AttributeId = Attributes.Value }], cancellationToken))
            .ConfigureAwait(false);
        var result = Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        return result.WrappedValue.TryGetValue(out string? text) && text is not null
            ? text
            : throw new FederationException(FederationErrorCode.InvalidPackage, "The Variable is not a String.");
    }

    /// <inheritdoc />
    public async ValueTask<ExpandedNodeId> ReadExpandedNodeIdAsync(NodeId variable,
        CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = variable, AttributeId = Attributes.Value }], cancellationToken))
            .ConfigureAwait(false);
        var result = Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        return result.WrappedValue.TryGetValue(out ExpandedNodeId reference) &&
            !reference.IsNull
                ? reference
                : throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The Variable is not a non-null ExpandedNodeId.");
    }

    private async ValueTask<IReadOnlyList<string>> ReadStringArrayAsync(NodeId node, string name,
        CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = node, AttributeId = Attributes.Value }],
            cancellationToken)).ConfigureAwait(false);
        var result = Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        IEnumerable<string>? values = result.WrappedValue.AsBoxedObject() switch
        {
            string[] array => (IEnumerable<string>)array,
            ArrayOf<string> array => array.ToArray(),
            ImmutableArray<string> immutable => (IEnumerable<string>)immutable,
            _ => null,
        };
        if (values is null)
        {
            var actualType = result.WrappedValue.AsBoxedObject()?.GetType().FullName ?? "null";
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"The Server {name} is not a String array (received {actualType}).");
        }

        return values.ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<ExtensionObject?> ReadCapabilitiesSnapshotAsync(NodeId variable, NodeId dataType,
        CancellationToken cancellationToken)
    {
        var identity = session.SessionId;
        var declared = await ReadAttributeAsync(variable, Attributes.DataType, identity, cancellationToken)
            .ConfigureAwait(false);
        if (declared.AsBoxedObject() is not NodeId actual || actual != dataType)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "CapabilitiesSnapshot does not declare the selected DataType.");
        }
        Variant result;
        try
        {
            result = await ReadAttributeAsync(variable, Attributes.Value, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (FederationException error) when (error.InnerException is ServiceResultException status &&
            (status.StatusCode == StatusCodes.BadEncodingLimitsExceeded || status.StatusCode == StatusCodes.BadNotSupported ||
             status.StatusCode == StatusCodes.BadNoData || status.StatusCode == StatusCodes.BadWaitingForInitialData ||
             status.StatusCode == StatusCodes.BadNotReadable))
        {
            return null;
        }
        if (result.AsBoxedObject() is not ExtensionObject value)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "CapabilitiesSnapshot requires a scalar ExtensionObject.");
        }
        var types = await BrowseOnce(Local(value.TypeId), BrowseDirection.Inverse, ReferenceTypeIds.HasEncoding,
            cancellationToken).ConfigureAwait(false);
        RequireFileSession(identity);
        if (types.Count != 1 || types[0].NodeClass != NodeClass.DataType || Local(types[0].NodeId) != dataType ||
            types[0].BrowseName != new QualifiedName("CapabilitiesSnapshotDataType", dataType.NamespaceIndex))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The snapshot encoding does not identify the selected CapabilitiesSnapshotDataType.");
        }
        return value;
    }

    /// <inheritdoc />
    public async ValueTask<OpcUaRegistryOriginValue> ReadRegistryOriginAsync(NodeId variable,
        NodeId expectedDataType, CancellationToken cancellationToken)
    {
        if (variable.IsNull || expectedDataType.IsNull)
        {
            throw new ArgumentException("The origin Variable and expected DataType must be non-null.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var typeResponse = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = variable, AttributeId = Attributes.DataType }], cancellationToken))
            .ConfigureAwait(false);
        var declaredType = Single(typeResponse.Results, static result => result.StatusCode,
            typeResponse.DiagnosticInfos, typeResponse.ResponseHeader);
        if (declaredType.WrappedValue.AsBoxedObject() is not NodeId dataType || dataType != expectedDataType)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The OriginRegistry Variable does not declare the expected RegistryOriginDataType.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = variable, AttributeId = Attributes.Value }], cancellationToken))
            .ConfigureAwait(false);
        var result = Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.WrappedValue.AsBoxedObject() is not ExtensionObject value)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "OriginRegistry is not a scalar ExtensionObject.");
        }
        var dataTypes = await BrowseOnce(Local(value.TypeId), BrowseDirection.Inverse,
            ReferenceTypeIds.HasEncoding, cancellationToken).ConfigureAwait(false);
        if (dataTypes.Count != 1 || dataTypes[0].NodeClass != NodeClass.DataType ||
            Local(dataTypes[0].NodeId) != expectedDataType)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "OriginRegistry does not use the expected RegistryOriginDataType.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var context = ServiceMessageContext.CreateEmpty(s_telemetry.Value);
        try
        {
            if (!value.TryGetAsBinary(out var bytes, context))
            {
                if (!value.TryGetValue<IEncodeable>(out var encodeable, context))
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The OriginRegistry encoding cannot be decoded without losing its typed fields.");
                }
                if (Local(encodeable.TypeId) != expectedDataType)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "The decoded OriginRegistry body does not identify the expected RegistryOriginDataType.");
                }
                using var encoder = new BinaryEncoder(context);
                encodeable.Encode(encoder);
                bytes = ByteString.From(encoder.CloseAndReturnBuffer() ??
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "The decoded OriginRegistry body produced no binary fields."));
            }
            if (bytes.Length > 64 * 1024)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The OriginRegistry structure exceeds the byte budget.");
            }
            using var decoder = new BinaryDecoder(bytes.ToArray(), context);
            var origin = new OpcUaRegistryOriginValue(decoder.ReadString("OriginUri"),
                decoder.ReadString("ServerUri"), decoder.ReadExpandedNodeId("RegistryNodeId"));
            if (decoder.Position != bytes.Length)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "OriginRegistry has fields beyond its three declared scalar fields.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            return origin;
        }
        catch (ServiceResultException failure)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "OriginRegistry does not encode its three declared scalar fields.",
                failure.StatusCode.ToString(), failure);
        }
    }

    /// <inheritdoc />
    public async ValueTask<OpcUaJsonValue> ReadJsonValueAsync(NodeId variable, CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
            [new ReadValueId { NodeId = variable, AttributeId = Attributes.Value }], cancellationToken))
            .ConfigureAwait(false);
        var result = Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
        var value = result.WrappedValue.AsBoxedObject();
        if (value is ExtensionObject extensionObject)
        {
            return await JsonExtensionObjectAsync(extensionObject, cancellationToken).ConfigureAwait(false);
        }
        return value switch
        {
            string text => JsonScalar(BuiltInType.String, writer => writer.WriteStringValue(text)),
            bool boolean => JsonScalar(BuiltInType.Boolean, writer => writer.WriteBooleanValue(boolean)),
            sbyte number => JsonScalar(BuiltInType.SByte, writer => writer.WriteNumberValue(number)),
            byte number => JsonScalar(BuiltInType.Byte, writer => writer.WriteNumberValue(number)),
            short number => JsonScalar(BuiltInType.Int16, writer => writer.WriteNumberValue(number)),
            ushort number => JsonScalar(BuiltInType.UInt16, writer => writer.WriteNumberValue(number)),
            int number => JsonScalar(BuiltInType.Int32, writer => writer.WriteNumberValue(number)),
            uint number => JsonScalar(BuiltInType.UInt32, writer => writer.WriteNumberValue(number)),
            long number => JsonScalar(BuiltInType.Int64, writer => writer.WriteNumberValue(number)),
            ulong number => JsonScalar(BuiltInType.UInt64, writer => writer.WriteNumberValue(number)),
            float number when float.IsFinite(number) => JsonScalar(BuiltInType.Float, writer => writer.WriteNumberValue(number)),
            double number when double.IsFinite(number) => JsonScalar(BuiltInType.Double, writer => writer.WriteNumberValue(number)),
            DateTimeUtc timestamp => JsonScalar(BuiltInType.DateTime, writer => writer.WriteStringValue(
                DateTime.SpecifyKind(timestamp.ToDateTime(), DateTimeKind.Utc)
                    .ToString("O", CultureInfo.InvariantCulture))),
            DateTime timestamp => JsonScalar(BuiltInType.DateTime, writer => writer.WriteStringValue(
                (timestamp.Kind == DateTimeKind.Local ? timestamp.ToUniversalTime() :
                    DateTime.SpecifyKind(timestamp, DateTimeKind.Utc)).ToString("O", CultureInfo.InvariantCulture))),
            _ => throw new FederationException(FederationErrorCode.UnsupportedOperation,
                $"The OPC UA Variable's DataType has no supported JSON mapping (received {value?.GetType().FullName ?? "null"}).")
        };
    }

    private async ValueTask<OpcUaJsonValue> JsonExtensionObjectAsync(ExtensionObject value,
        CancellationToken cancellationToken)
    {
        var context = ServiceMessageContext.CreateEmpty(s_telemetry.Value);
        string? json = null;
        string? dataTypeName = null;
        if (value.TryGetValue<IEncodeable>(out var encodeable, context))
        {
            using var encoder = new JsonEncoder(context, JsonEncoderOptions.Compact);
            encodeable.Encode(encoder);
            json = encoder.CloseAndReturnText();
        }
        else if (!value.TryGetAsJson(out json, context))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OPC UA ExtensionObject cannot be decoded as JSON.");
        }
        if (json is null)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The OPC UA ExtensionObject decoder returned no JSON value.");
        }

        if (dataTypeName is null)
        {
            var encoding = Local(value.TypeId);
            var dataTypes = await BrowseOnce(encoding, BrowseDirection.Inverse, ReferenceTypeIds.HasEncoding,
                cancellationToken).ConfigureAwait(false);
            if (dataTypes.Count != 1 || string.IsNullOrEmpty(dataTypes[0].BrowseName.Name))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The OPC UA ExtensionObject encoding does not identify one DataType.");
            }
            dataTypeName = dataTypes[0].BrowseName.Name;
        }

        using var document = JsonDocument.Parse(json);
        return new(document.RootElement.Clone(), BuiltInType.ExtensionObject, dataTypeName);
    }

    private static OpcUaJsonValue JsonScalar(BuiltInType builtInType, Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return new(document.RootElement.Clone(), builtInType);
    }
    /// <inheritdoc />
    public async ValueTask CloseAsync(NodeId file, uint handle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (session.SessionId, file, handle);
        if (!readHandles.ContainsKey(key))
        {
            RequireMutationSecurity(cancellationToken);
        }
        var output = await CallFileMethodAsync(file, BrowseNames.Close, [new Variant(handle)],
            !readHandles.ContainsKey(key), cancellationToken).ConfigureAwait(false);
        readHandles.TryRemove(key, out _);
        RequireNoFileOutputs(output, BrowseNames.Close);
    }

    private static void RequireNoFileOutputs(IReadOnlyList<Variant> output, string methodBrowseName)
    {
        if (output.Count != 0)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"FileType {methodBrowseName} returned unexpected output arguments.");
        }
    }

    private void RequireMutationSecurity(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (session.Endpoint?.SecurityMode != MessageSecurityMode.SignAndEncrypt)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Registry mutations require a SignAndEncrypt SecureChannel.");
        }
    }

    private async ValueTask<IReadOnlyList<ReferenceDescription>> BrowseOnce(NodeId node, BrowseDirection direction,
        NodeId referenceType, CancellationToken cancellationToken, NodeId? expectedSession = null)
    {
        var references = new List<ReferenceDescription>();
        var response = await InvokeAsync(() => session.BrowseAsync(new RequestHeader(), new ViewDescription(),
            maxReferencesPerNode, [Describe(node, direction, referenceType)], cancellationToken)).ConfigureAwait(false);
        if (expectedSession is { } initialSession)
        {
            RequireFileSession(initialSession,
                response.Results.ToArray()?.Any(static result => result.ContinuationPoint.Length != 0) == true);
        }
        var page = await CheckedBrowseAsync(response.Results, response.DiagnosticInfos,
            response.ResponseHeader).ConfigureAwait(false);
        var pages = 1;
        while (true)
        {
            var continuation = page.ContinuationPoint.Length == 0 ? null : page.ContinuationPoint.ToArray();
            try
            {
                references.AddRange(page.References.ToArray() ?? []);
                if (references.Count > MaxReferencesPerBrowse)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "The OPC UA type hierarchy exceeds the reference budget.");
                }
                if (continuation is null)
                {
                    return references;
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (pages >= maxBrowsePages)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "The OPC UA Browse result exceeds the page budget.");
                }
                if (expectedSession is { } browseSession)
                {
                    RequireFileSession(browseSession);
                }
                var next = await InvokeAsync(() => session.BrowseNextAsync(new RequestHeader(), false,
                    [new ByteString(continuation)], cancellationToken)).ConfigureAwait(false);
                if (expectedSession is { } sourceSession)
                {
                    RequireFileSession(sourceSession);
                }
                page = await CheckedBrowseAsync(next.Results, next.DiagnosticInfos,
                    next.ResponseHeader, continuation).ConfigureAwait(false);
                pages++;
            }
            catch (Exception exception) when (continuation is not null)
            {
                if (expectedSession is not { } cleanupSession || session.SessionId == cleanupSession)
                {
                    await ReleaseAsync(continuation, exception).ConfigureAwait(false);
                }
                else
                {
                    RetainUnavailableContinuation(exception);
                }
                throw;
            }
        }
    }

    private async ValueTask<IReadOnlyList<Variant>> CallAsync(NodeId target, NodeId method, Variant[] input,
        CancellationToken cancellationToken) =>
        (await CallWithStatusAsync(target, method, input, cancellationToken).ConfigureAwait(false)).OutputArguments.ToArray() ?? [];

    private async ValueTask<CallMethodResult> CallWithStatusAsync(NodeId target, NodeId method, Variant[] input,
        CancellationToken cancellationToken)
    {
        var response = await InvokeAsync(() => session.CallAsync(new RequestHeader(),
            [new CallMethodRequest { ObjectId = target, MethodId = method, InputArguments = input }],
            cancellationToken)).ConfigureAwait(false);
        return Single(response.Results, static result => result.StatusCode,
            response.DiagnosticInfos, response.ResponseHeader);
    }

    private static BrowseDescription Describe(NodeId node, BrowseDirection direction, NodeId referenceType) => new()
    {
        NodeId = node,
        BrowseDirection = direction,
        ReferenceTypeId = referenceType,
        IncludeSubtypes = true,
        NodeClassMask = 0,
        ResultMask = (uint)BrowseResultMask.All,
    };

    private OpcUaBrowsePage ToPage(BrowseResult result)
    {
        var references = (result.References.ToArray() ?? [])
            .Select(r => new OpcUaReference(Local(r.NodeId), r.BrowseName, r.NodeClass,
                r.TypeDefinition.IsNull ? null : Local(r.TypeDefinition),
                r.ReferenceTypeId.IsNull ? null : r.ReferenceTypeId))
            .ToArray();
        return new OpcUaBrowsePage(references,
            result.ContinuationPoint.Length == 0 ? null : result.ContinuationPoint.ToArray());
    }

    private async ValueTask<OpcUaBrowsePage> ToPageAsync(ArrayOf<BrowseResult> results,
        ArrayOf<DiagnosticInfo> diagnostics, ResponseHeader? responseHeader, byte[]? previousContinuation = null)
    {
        var result = await CheckedBrowseAsync(results, diagnostics, responseHeader, previousContinuation)
            .ConfigureAwait(false);

        var outstanding = result.ContinuationPoint.Length == 0 ? null : result.ContinuationPoint.ToArray();
        try
        {
            return ToPage(result);
        }
        catch (Exception exception)
        {
            if (outstanding is not null)
            {
                await ReleaseAsync(outstanding, exception).ConfigureAwait(false);
            }
            if (previousContinuation is not null)
            {
                exception.Data["OpcUa.ContinuationConsumed"] = true;
            }
            throw;
        }
    }

    internal static T Single<T>(ArrayOf<T> results, Func<T, StatusCode> getStatus,
        ArrayOf<DiagnosticInfo> diagnostics, ResponseHeader? responseHeader)
    {
        if (responseHeader is not null && !StatusCode.IsGood(responseHeader.ServiceResult))
        {
            var failure = StatusFailure(responseHeader.ServiceResult, diagnostics, responseHeader);
            failure.Data["OpcUa.Results"] = results;
            throw failure;
        }
        if (results.Count != 1)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The server returned an unexpected result count.");
        }
        var result = results[0];
        var status = getStatus(result);
        if (StatusCode.IsGood(status) && result is CallMethodResult method)
        {
            foreach (var argument in method.InputArgumentResults)
            {
                if (!StatusCode.IsGood(argument))
                {
                    status = argument;
                    break;
                }
            }
        }
        if (!StatusCode.IsGood(status))
        {
            var failure = StatusFailure(status, diagnostics, responseHeader);
            if (result is CallMethodResult call)
            {
                failure.Data["OpcUa.MethodStatusCode"] = call.StatusCode;
                failure.Data["OpcUa.InputArgumentResults"] = call.InputArgumentResults;
                failure.Data["OpcUa.InputArgumentDiagnosticInfos"] = call.InputArgumentDiagnosticInfos;
            }
            throw failure;
        }
        return result;
    }

    internal static FederationException StatusFailure(StatusCode status,
        ArrayOf<DiagnosticInfo> diagnostics = default, ResponseHeader? responseHeader = null,
        ServiceResultException? innerException = null)
    {
        var code = status.CodeBits switch
        {
            var value when value == StatusCodes.BadNotSupported.CodeBits ||
                value == StatusCodes.BadMethodInvalid.CodeBits => FederationErrorCode.UnsupportedOperation,
            var value when value == StatusCodes.BadNodeIdUnknown.CodeBits ||
                value == StatusCodes.BadNotFound.CodeBits => FederationErrorCode.NotFound,
            var value when value == StatusCodes.BadUserAccessDenied.CodeBits ||
                value == StatusCodes.BadSecurityModeInsufficient.CodeBits ||
                value == StatusCodes.BadSecurityChecksFailed.CodeBits => FederationErrorCode.PolicyDenied,
            var value when value == StatusCodes.BadInvalidArgument.CodeBits => FederationErrorCode.InvalidPackage,
            var value when value == StatusCodes.BadContinuationPointInvalid.CodeBits =>
                FederationErrorCode.InconsistentSnapshot,
            var value when value == StatusCodes.BadNoContinuationPoints.CodeBits ||
                value == StatusCodes.BadTooManyOperations.CodeBits ||
                value == StatusCodes.BadEncodingLimitsExceeded.CodeBits => FederationErrorCode.LimitExceeded,
            _ => FederationErrorCode.Unavailable
        };
        var failure = new FederationException(code, "The OPC UA operation did not return a Good status.",
            diagnostic: status.ToString(), innerException: innerException ?? new ServiceResultException(status));
        failure.Data["OpcUa.DiagnosticInfos"] = diagnostics;
        if (responseHeader is not null)
        {
            failure.Data["OpcUa.ResponseHeader"] = responseHeader;
        }
        return failure;
    }

    internal static async ValueTask<T> InvokeAsync<T>(Func<ValueTask<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (ServiceResultException failure)
        {
            throw StatusFailure(failure.StatusCode, innerException: failure);
        }
    }

    private async ValueTask<BrowseResult> CheckedBrowseAsync(ArrayOf<BrowseResult> results,
        ArrayOf<DiagnosticInfo> diagnostics, ResponseHeader? responseHeader, byte[]? previousContinuation = null)
    {
        try
        {
            return Single(results, static result => result.StatusCode, diagnostics, responseHeader);
        }
        catch (FederationException failure) when (results.Count == 1)
        {
            var continuation = results[0].ContinuationPoint.ToArray();
            if (continuation is { Length: > 0 } &&
                (previousContinuation is null || !continuation.SequenceEqual(previousContinuation)))
            {
                await ReleaseAsync(continuation, failure).ConfigureAwait(false);
            }
            throw;
        }
    }

    private NodeId Local(ExpandedNodeId id)
    {
        var namespaces = namespaceUris ?? throw new FederationException(FederationErrorCode.InvalidPackage,
            "The Server NamespaceArray must be read before Browse results are interpreted.");
        var node = ExpandedNodeId.ToNodeId(id, namespaces, updateNamespaceTable: false);
        return node is { IsNull: false } && node.NamespaceIndex < namespaces.Count
            ? node
            : throw new FederationException(FederationErrorCode.NotFound,
                "A Browse result refers to a namespace or server that cannot be mapped in this Session.");
    }

    private async ValueTask ReleaseAsync(byte[] continuation, Exception failure)
    {
        try
        {
            var response = await InvokeAsync(() => session.BrowseNextAsync(new RequestHeader(), true,
                [new ByteString(continuation)], CancellationToken.None)).ConfigureAwait(false);
            _ = Single(response.Results, static result => result.StatusCode,
                response.DiagnosticInfos, response.ResponseHeader);
        }
        catch (Exception releaseFailure)
        {
            failure.Data["OpcUa.ContinuationReleaseFailure"] =
                failure.Data["OpcUa.ContinuationReleaseFailure"] is Exception previousFailure
                    ? new AggregateException("Multiple OPC UA continuation releases failed.",
                        previousFailure, releaseFailure)
                    : releaseFailure;
        }
    }
}
