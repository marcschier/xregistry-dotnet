// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua;
using XRegistry;
using XRegistry.Federation;

namespace XRegistry.Bindings.OpcUa;

/// <summary>One forward reference returned by Browse.</summary>
public sealed record OpcUaReference(NodeId Target, QualifiedName BrowseName,
    NodeClass NodeClass = NodeClass.Unspecified, NodeId? TypeDefinition = null, NodeId? ReferenceType = null);

/// <summary>A JSON value and its OPC UA type identity, retained for exact attribute type checks.</summary>
public sealed record OpcUaJsonValue(JsonElement Value, BuiltInType BuiltInType, string? DataTypeName = null);

/// <summary>One enabled capability. A missing field is distinct from an explicit JSON null.</summary>
public sealed record OpcUaCapabilityObservation(bool FromSnapshot, JsonElement? Value);

/// <summary>One Browse or BrowseNext page; a continuation point means more results remain.</summary>
public sealed record OpcUaBrowsePage(IReadOnlyList<OpcUaReference> References, byte[]? ContinuationPoint = null);

/// <summary>Namespace XML bytes and whether this read refreshed the exposed file first.</summary>
public sealed record OpcUaNamespaceFile(ReadOnlyMemory<byte> Bytes, bool Refreshed);

/// <summary>The session operations used by Registry reads and document replacement.</summary>
public interface IOpcUaRegistrySession
{
    /// <summary>The current Session identity. Adapters that can replace their Session must expose this value.</summary>
    NodeId? SessionIdentity => null;

    /// <summary>Reads the connected server's ServerArray.</summary>
    ValueTask<IReadOnlyList<string>> ReadServerArrayAsync(CancellationToken cancellationToken);
    /// <summary>Reads the connected server's NamespaceArray.</summary>
    ValueTask<NamespaceTable> ReadNamespaceArrayAsync(CancellationToken cancellationToken);
    /// <summary>Returns true when the node exists and its TypeDefinition is the RegistryType or a subtype.</summary>
    ValueTask<bool> IsRegistryNodeAsync(NodeId node, CancellationToken cancellationToken);
    /// <summary>Checks that the actual TypeDefinition is a nonabstract ObjectType.</summary>
    ValueTask<bool> IsConcreteObjectTypeAsync(NodeId type, CancellationToken cancellationToken);
    /// <summary>Checks an OPC UA ObjectType against a declared type or its supertypes.</summary>
    ValueTask<bool> IsTypeOrSubtypeAsync(NodeId actualType, NodeId declaredType, CancellationToken cancellationToken);
    /// <summary>Checks an OPC UA ReferenceType against a declared type or its supertypes.</summary>
    ValueTask<bool> IsReferenceTypeOrSubtypeAsync(
        NodeId actualType, NodeId declaredType, CancellationToken cancellationToken);
    /// <summary>Starts a forward hierarchical Browse of the node's components.</summary>
    ValueTask<OpcUaBrowsePage> BrowseAsync(NodeId node, CancellationToken cancellationToken);
    /// <summary>Continues, or when <paramref name="release"/> is true only releases, a continuation point.</summary>
    ValueTask<OpcUaBrowsePage> BrowseNextAsync(byte[] continuationPoint, bool release, CancellationToken cancellationToken);
    /// <summary>Reads FileType Size as UInt64; null means the server reports Bad_NotSupported.</summary>
    ValueTask<ulong?> ReadFileSizeAsync(NodeId file, CancellationToken cancellationToken);
    /// <summary>Reads the FileType buffer limit, or the ServerCapabilities limit when absent; null means neither is declared.</summary>
    ValueTask<uint?> ReadFileMaxByteStringLengthAsync(NodeId file, CancellationToken cancellationToken);
    /// <summary>Calls FileType Open and returns the file handle.</summary>
    ValueTask<uint> OpenAsync(NodeId file, byte mode, CancellationToken cancellationToken);
    /// <summary>Calls FileType Read; an empty result is end of file and a short read is not.</summary>
    ValueTask<byte[]> ReadAsync(NodeId file, uint handle, int length, CancellationToken cancellationToken);
    /// <summary>Sets the current FileType handle position.</summary>
    ValueTask SetPositionAsync(NodeId file, uint handle, ulong position, CancellationToken cancellationToken);
    /// <summary>Writes one FileType chunk to an open handle.</summary>
    ValueTask WriteAsync(NodeId file, uint handle, byte[] data, CancellationToken cancellationToken);
    /// <summary>Writes a Variable's Value attribute.</summary>
    ValueTask WriteValueAsync(NodeId variable, Variant value, CancellationToken cancellationToken);
    /// <summary>Calls a Method selected by its BrowseName on an Object.</summary>
    ValueTask<IReadOnlyList<Variant>> CallMethodAsync(NodeId target, string methodBrowseName,
        IReadOnlyList<Variant> inputArguments, CancellationToken cancellationToken);
    /// <summary>Calls the optional namespace-zero ExportNamespace Method. Returns false only if absent.</summary>
    ValueTask<bool> TryExportNamespaceAsync(NodeId file, CancellationToken cancellationToken) =>
        throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "This Session cannot discover the namespace export Method.");
    /// <summary>Reads the Value attribute of a String Variable.</summary>
    ValueTask<string> ReadStringAsync(NodeId variable, CancellationToken cancellationToken);
    /// <summary>Reads a Variable Value and converts supported OPC UA scalar values to JSON.</summary>
    ValueTask<OpcUaJsonValue> ReadJsonValueAsync(NodeId variable, CancellationToken cancellationToken);
    /// <summary>Reads one scalar CapabilitiesSnapshotDataType, verifying its declaration and encoding.
    /// Returns null when the Session has no typed reader or the value is unavailable.</summary>
    ValueTask<ExtensionObject?> ReadCapabilitiesSnapshotAsync(NodeId variable, NodeId dataType,
        CancellationToken cancellationToken) => ValueTask.FromResult<ExtensionObject?>(null);
    /// <summary>Reads a Variable Value as an OPC UA ExpandedNodeId.</summary>
    ValueTask<ExpandedNodeId> ReadExpandedNodeIdAsync(NodeId variable, CancellationToken cancellationToken);
    /// <summary>Reads the exact declared RegistryOriginDataType without a JSON conversion.</summary>
    ValueTask<OpcUaRegistryOriginValue> ReadRegistryOriginAsync(NodeId variable, NodeId expectedDataType,
        CancellationToken cancellationToken);
    /// <summary>Maps an ExpandedNodeId through this Session's ServerArray and NamespaceArray.</summary>
    ValueTask<OpcUaExternalNodeId> MapExternalNodeIdAsync(ExpandedNodeId nodeId,
        CancellationToken cancellationToken);
    /// <summary>Calls FileType Close.</summary>
    ValueTask CloseAsync(NodeId file, uint handle, CancellationToken cancellationToken);
}

/// <summary>Protocol rules for reading a Registry over an OPC UA Session, independent of the stack transport.</summary>
public sealed class OpcUaRegistryReader
{
    private const byte ReadMode = 1;
    private const string ContinuationConsumedKey = "OpcUa.ContinuationConsumed";
    private static readonly NodeId s_fileType = ObjectTypeIds.FileType;
    private readonly IOpcUaRegistrySession session;
    private readonly int maxBytes;
    private readonly int chunkSize;
    private readonly int maxReferences;
    private readonly int maxBrowsePages;
    private readonly Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping;
    private readonly Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping;
    private readonly Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping;
    private readonly string? modelSourceProperty;
    private readonly Func<NodeId, string, NodeId?>? collectionReference;
    private readonly Func<NodeId, RegistryJson?>? resolvedModelSource;
    private RegistryModel? registryModel;
    private bool specVersionValidated;
    private string? acceptedSpecVersion;

    /// <summary>
    /// Creates a reader with finite file-size, reference-count and Browse-page budgets.
    /// The wildcard mapping selects domain Variable candidates after conditional Model resolution.
    /// The binding-name mapping selects domain Variables that reuse a binding Property BrowseName;
    /// a false result leaves the Variable in its binding role.
    /// An optional ModelSource Property mapping names a domain String Property carrying JSON object text.
    /// The collection reference mapping can declare one additional forward hierarchical ReferenceType
    /// for an owner and exact collection key. Entries always require Organizes.
    /// The optional resolved source must independently establish the selected root's current import
    /// relationships. Its compiled effective model must agree with the complete Model file.
    /// </summary>
    public OpcUaRegistryReader(IOpcUaRegistrySession session, int maxBytes = 64 * 1024 * 1024,
        int chunkSize = 64 * 1024, int maxReferences = 1_000_000, int maxBrowsePages = 10_000,
        Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping = null,
        Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping = null,
        Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping = null,
        string? modelSourceProperty = null, Func<NodeId, string, NodeId?>? collectionReference = null,
        Func<NodeId, RegistryJson?>? resolvedModelSource = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxReferences);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBrowsePages);
        if (modelSourceProperty is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(modelSourceProperty);
        }
        this.session = session;
        this.maxBytes = maxBytes;
        this.chunkSize = chunkSize;
        this.maxReferences = maxReferences;
        this.maxBrowsePages = maxBrowsePages;
        this.resourceUrlMapping = resourceUrlMapping;
        this.wildcardPropertyMapping = wildcardPropertyMapping;
        this.bindingNameDomainMapping = bindingNameDomainMapping;
        this.modelSourceProperty = modelSourceProperty;
        this.collectionReference = collectionReference;
        this.resolvedModelSource = resolvedModelSource;
    }

    /// <summary>Maps the advertised root and confirms it is a Registry; never selects another Registry.</summary>
    public async ValueTask<NodeId> VerifyRootAsync(OpcUaFederationTarget target, NamespaceTable namespaces,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ValidateServerNamespaceIdentity(
            await session.ReadServerArrayAsync(cancellationToken).ConfigureAwait(false), namespaces);
        var root = target.ResolveRegistryRoot(namespaces);
        return await VerifyRegistryRootAsync(root, cancellationToken).ConfigureAwait(false);
    }

    internal static void ValidateServerNamespaceIdentity(
        IReadOnlyList<string> serverArray, NamespaceTable namespaceArray)
    {
        ArgumentNullException.ThrowIfNull(serverArray);
        ArgumentNullException.ThrowIfNull(namespaceArray);

        var namespaceServerUri = namespaceArray.Count > 1 ? namespaceArray.GetString(1u) : null;
        if (serverArray.Count == 0 || string.IsNullOrEmpty(serverArray[0]) ||
            string.IsNullOrEmpty(namespaceServerUri) ||
            !string.Equals(serverArray[0], namespaceServerUri, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The Session ServerArray[0] must match NamespaceArray[1].");
        }
    }

    /// <summary>Confirms that a Session-local node is a RegistryType instance.</summary>
    public async ValueTask<NodeId> VerifyRegistryRootAsync(NodeId root,
        CancellationToken cancellationToken = default)
    {
        if (root.IsNull || !await session.IsRegistryNodeAsync(root, cancellationToken).ConfigureAwait(false))
        {
            throw new FederationException(FederationErrorCode.NotFound,
                "The advertised root is absent or is not a RegistryType instance.");
        }
        return root;
    }

    /// <summary>Reads the server's NamespaceArray and verifies the advertised root against it.</summary>
    public async ValueTask<NodeId> VerifyRootAsync(OpcUaFederationTarget target,
        CancellationToken cancellationToken = default)
    {
        var namespaces = await session.ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        return await VerifyRootAsync(target, namespaces, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Browses all pages; an early stop or failure releases the continuation point.</summary>
    public async ValueTask<IReadOnlyList<OpcUaReference>> BrowseAllAsync(NodeId node,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        return await BrowseAllCoreAsync(node, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> BrowseAllCoreAsync(NodeId node,
        CancellationToken cancellationToken, BrowseBudget? sharedBudget = null)
    {
        var budget = sharedBudget ?? new BrowseBudget(maxReferences, maxBrowsePages);
        var all = new List<OpcUaReference>();
        budget.ConsumePage();
        var identity = session.SessionIdentity;
        var page = await session.BrowseAsync(node, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var continuation = page.ContinuationPoint is { Length: > 0 } c ? c : null;
            try
            {
                RequireBrowseSession();
                cancellationToken.ThrowIfCancellationRequested();
                budget.ConsumeReferences(page.References.Count);
                all.AddRange(page.References);
                RequireBrowseSession();
                if (continuation is null)
                {
                    return all;
                }
                cancellationToken.ThrowIfCancellationRequested();
                budget.ConsumePage();
                var next = continuation;
                var nextPage = await session.BrowseNextAsync(next, false, cancellationToken).ConfigureAwait(false);
                continuation = null;
                page = nextPage;
            }
            catch (Exception exception) when (continuation is not null)
            {
                if (exception.Data[ContinuationConsumedKey] is not true)
                {
                    if (session.SessionIdentity == identity)
                    {
                        await ReleaseAsync(continuation, exception).ConfigureAwait(false);
                    }
                    else
                    {
                        OpcUaSessionAdapter.RetainUnavailableContinuation(exception);
                    }
                }
                throw;
            }
        }

        void RequireBrowseSession()
        {
            if (session.SessionIdentity != identity)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The OPC UA Session changed during Browse.");
            }
        }
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> BrowseMappedReferencesAsync(
        NodeId node, CancellationToken cancellationToken)
    {
        var references = await BrowseAllCoreAsync(node, cancellationToken).ConfigureAwait(false);
        return await FilterPropertyVariablesAsync(references, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> BrowseMappedReferencesAsync(
        NodeId node, IReadOnlyDictionary<string, RegistryAttributeDefinition>? declarations,
        ModelPropertyOwner owner, string identifierName, IReadOnlyCollection<string>? selectedNames = null,
        bool excludeFileTypeProperties = false, bool mayProjectResourceUrl = false,
        IReadOnlyCollection<string>? additionalPropertyNames = null, CancellationToken cancellationToken = default)
    {
        var browsed = await BrowseAllCoreAsync(node, cancellationToken).ConfigureAwait(false);
        var selection = await SelectMappedReferencesAsync(browsed, declarations, owner, identifierName, selectedNames,
            excludeFileTypeProperties, mayProjectResourceUrl, additionalPropertyNames,
            cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return selection.Mapped;
    }

    private async ValueTask<MappedReferenceSelection> BrowseEntityReferencesAsync(
        NodeId node, IReadOnlyDictionary<string, RegistryAttributeDefinition>? declarations,
        ModelPropertyOwner owner, string identifierName, bool excludeFileTypeProperties = false,
        bool mayProjectResourceUrl = false, IReadOnlyCollection<string>? additionalPropertyNames = null,
        CancellationToken cancellationToken = default)
    {
        var browsed = await BrowseAllCoreAsync(node, cancellationToken).ConfigureAwait(false);
        return await SelectMappedReferencesAsync(browsed, declarations, owner, identifierName,
            excludeFileTypeProperties: excludeFileTypeProperties, mayProjectResourceUrl: mayProjectResourceUrl,
            additionalPropertyNames: additionalPropertyNames, includeConditionalCandidates: false,
            entityNode: node, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<MappedReferenceSelection> SelectMappedReferencesAsync(
            IReadOnlyList<OpcUaReference> browsed,
            IReadOnlyDictionary<string, RegistryAttributeDefinition>? declarations,
            ModelPropertyOwner owner, string identifierName, IReadOnlyCollection<string>? selectedNames = null,
            bool excludeFileTypeProperties = false, bool mayProjectResourceUrl = false,
            IReadOnlyCollection<string>? additionalPropertyNames = null, bool includeConditionalCandidates = true,
            NodeId? entityNode = null, CancellationToken cancellationToken = default)
    {
        var references = excludeFileTypeProperties
            ? browsed.Where(static reference => !IsFileTypeProperty(reference)).ToArray()
            : browsed;
        var bindingDomainSelections = new Dictionary<OpcUaReference, bool>();
        var fixedNames = new HashSet<string>(StringComparer.Ordinal);
        if (owner != ModelPropertyOwner.Registry)
        {
            fixedNames.Add(identifierName);
            if (owner == ModelPropertyOwner.Version) { fixedNames.Add("versionid"); }
        }
        foreach (var reference in references)
        {
            if (FixedAttributeName(reference, owner, identifierName, mayProjectResourceUrl) is { } name &&
                !(IsBindingProperty(reference, owner) && entityNode is { } domainEntity &&
                  reference.BrowseName.Name is { } browseName && ModelAttributeName(browseName, owner) is { } modelName &&
                  SelectBindingNameDomainProperty(domainEntity, owner, reference, modelName,
                      bindingDomainSelections, cancellationToken)))
            {
                fixedNames.Add(name);
            }
        }

        var modelNames = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<IReadOnlyDictionary<string, RegistryAttributeDefinition>>();
        if (declarations is not null)
        {
            pending.Push(declarations);
        }
        while (pending.TryPop(out var definitions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var definition in definitions)
            {
                modelNames.Add(definition.Key);
                if (includeConditionalCandidates)
                {
                    foreach (var branch in definition.Value.IfValues.Values)
                    {
                        pending.Push(branch);
                    }
                }
            }
        }

        var candidates = references.Where(reference =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference.NodeClass != NodeClass.Variable)
            {
                var objectName = FixedAttributeName(reference, owner, identifierName, mayProjectResourceUrl);
                return selectedNames is null ||
                    objectName is not null && selectedNames.Contains(objectName, StringComparer.Ordinal);
            }
            var browseName = reference.BrowseName.Name;
            if (browseName is null)
            {
                return false;
            }
            var fixedName = FixedAttributeName(reference, owner, identifierName, mayProjectResourceUrl);
            var modelName = ModelAttributeName(browseName, owner);
            var bindingProperty = IsBindingProperty(reference, owner);
            if (selectedNames is not null)
            {
                return fixedName is not null && selectedNames.Contains(fixedName, StringComparer.Ordinal) ||
                    !bindingProperty && modelName is not null && selectedNames.Contains(modelName, StringComparer.Ordinal) &&
                        (fixedNames.Contains(modelName) || modelNames.Contains(modelName) || modelNames.Contains("*"));
            }
            var additional = additionalPropertyNames?.Contains(browseName, StringComparer.Ordinal) == true;
            if (additional && bindingProperty && entityNode is { } domainEntity && modelName is not null &&
                SelectBindingNameDomainProperty(domainEntity, owner, reference, modelName, bindingDomainSelections,
                    cancellationToken))
            {
                additional = false;
                fixedName = null;
            }
            return fixedName is not null ||
                additional ||
                !bindingProperty && modelName is not null && (fixedNames.Contains(modelName) ||
                    modelNames.Contains(modelName));
        }).ToArray();
        var classification = new PropertyReferenceClassification();
        var mapped = await FilterPropertyVariablesAsync(candidates, cancellationToken, classification)
            .ConfigureAwait(false);
        return new(browsed, mapped, candidates, classification, identifierName, excludeFileTypeProperties,
            additionalPropertyNames, bindingDomainSelections);
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> FilterPropertyVariablesAsync(
        IReadOnlyList<OpcUaReference> references, CancellationToken cancellationToken,
        PropertyReferenceClassification? classification = null)
    {
        classification ??= new();
        var referenceTypes = classification.PropertyTypes;
        var componentTypes = classification.ComponentTypes;
        var mapped = new List<OpcUaReference>(references.Count);
        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference.NodeClass != NodeClass.Variable)
            {
                mapped.Add(reference);
                continue;
            }

            if (reference.ReferenceType is not { IsNull: false } referenceType)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The browsed Variable '{reference.BrowseName}' is missing its ReferenceType.");
            }
            if (!referenceTypes.TryGetValue(referenceType, out var isProperty))
            {
                isProperty = await session.IsReferenceTypeOrSubtypeAsync(
                    referenceType, ReferenceTypeIds.HasProperty, cancellationToken).ConfigureAwait(false);
                referenceTypes.Add(referenceType, isProperty);
            }
            if (!isProperty)
            {
                if (reference.TypeDefinition == VariableTypeIds.PropertyType)
                {
                    if (!componentTypes.TryGetValue(referenceType, out var isComponent))
                    {
                        isComponent = await session.IsReferenceTypeOrSubtypeAsync(
                            referenceType, ReferenceTypeIds.HasComponent, cancellationToken).ConfigureAwait(false);
                        componentTypes.Add(referenceType, isComponent);
                    }
                    if (isComponent)
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            $"The PropertyType Variable '{reference.BrowseName}' is the target of a HasComponent Reference.");
                    }
                }
                continue;
            }
            if (reference.TypeDefinition != VariableTypeIds.PropertyType)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The browsed Property '{reference.BrowseName}' does not have the OPC UA PropertyType TypeDefinition.");
            }
            mapped.Add(reference);
        }
        return mapped;
    }

    private sealed record MappedReferenceSelection(
        IReadOnlyList<OpcUaReference> Browsed,
        IReadOnlyList<OpcUaReference> Mapped,
        IReadOnlyList<OpcUaReference> Candidates,
        PropertyReferenceClassification Classification,
        string IdentifierName,
        bool ExcludeFileTypeProperties,
        IReadOnlyCollection<string>? AdditionalPropertyNames,
        Dictionary<OpcUaReference, bool> BindingDomainSelections);

    private sealed class PropertyReferenceClassification
    {
        internal Dictionary<NodeId, bool> PropertyTypes { get; } = new()
        {
            [ReferenceTypeIds.HasProperty] = true,
            [ReferenceTypeIds.HasComponent] = false,
            [ReferenceTypeIds.Organizes] = false
        };

        internal Dictionary<NodeId, bool> ComponentTypes { get; } = new()
        {
            [ReferenceTypeIds.HasComponent] = true,
            [ReferenceTypeIds.Organizes] = false
        };
    }

    /// <summary>Reads a FileType Object completely with Open, repeated Read, and an always-attempted Close.</summary>
    public ValueTask<byte[]> ReadFileAsync(NodeId file, CancellationToken cancellationToken = default) =>
        ReadFileAsync(file, null, cancellationToken);

    internal ValueTask<byte[]> ReadFileWithinBudgetAsync(NodeId file, int maximumBytes,
        CancellationToken cancellationToken) =>
        ReadFileAsync(file, null, cancellationToken, Math.Min(maxBytes, maximumBytes));

    internal void RequireFileSession(NodeId? expected)
    {
        if (session.SessionIdentity != expected)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The OPC UA Session changed during a FileType transfer.");
        }
    }

    private async ValueTask<byte[]> ReadFileAsync(NodeId file, Func<ValueTask>? whileOpen,
        CancellationToken cancellationToken, int? maximumBytes = null)
    {
        EnsureSpecVersionValidated();
        cancellationToken.ThrowIfCancellationRequested();
        var limit = maximumBytes ?? maxBytes;
        var identity = session.SessionIdentity;
        var size = await session.ReadFileSizeAsync(file, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (size > (ulong)limit)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The reported file Size exceeds the byte budget.");
        }
        var readChunkSize = await FileChunkSizeAsync(file, cancellationToken).ConfigureAwait(false);
        RequireFileSession(identity);
        var handle = await session.OpenAsync(file, ReadMode, cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        Exception? failure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireFileSession(identity);
            if (whileOpen is not null)
            {
                await whileOpen().ConfigureAwait(false);
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireFileSession(identity);
                var length = Math.Min(readChunkSize, Math.Max(1, limit - (int)buffer.Length));
                var chunk = await session.ReadAsync(file, handle, length, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                RequireFileSession(identity);
                if (chunk.Length == 0)
                {
                    if (size is { } expected && (ulong)buffer.Length != expected)
                    {
                        throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                            "FileType EOF does not match the reported Size.");
                    }
                    break;
                }
                if (buffer.Length + chunk.Length > limit)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "The file exceeds the byte budget.");
                }
                if (chunk.Length > length)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "The FileType Read returned more bytes than requested.");
                }
                if (size is { } known && (ulong)(buffer.Length + chunk.Length) > known)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The FileType returned more bytes than its reported Size.");
                }
                buffer.Write(chunk);
            }
            var afterSize = await session.ReadFileSizeAsync(file, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (size is not null && afterSize != size ||
                afterSize is { } finalSize && finalSize != (ulong)buffer.Length)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "FileType Size changed or could not be confirmed during the read.");
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        try
        {
            RequireFileSession(identity);
            await session.CloseAsync(file, handle, CancellationToken.None).ConfigureAwait(false);
            RequireFileSession(identity);
        }
        catch (Exception closeFailure) when (failure is not null)
        {
            failure.Data["OpcUa.FileCloseFailure"] = closeFailure;
        }
        catch (FederationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The file could not be closed after a complete read.", innerException: ex);
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return buffer.ToArray();
    }

    /// <summary>Reads <c>SpecVersion</c> and requires the caller to accept it before any entity is interpreted.</summary>
    public async ValueTask<string> ReadSpecVersionAsync(NodeId root, Func<string, bool> isSupported,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isSupported);
        specVersionValidated = false;
        acceptedSpecVersion = null;
        var version = await session.ReadStringAsync(await PropertyAsync(root, "SpecVersion", cancellationToken)
            .ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        if (!isSupported(version))
        {
            throw new FederationException(FederationErrorCode.UnsupportedVersion,
                "The Registry reports an unsupported SpecVersion.");
        }
        specVersionValidated = true;
        acceptedSpecVersion = version;
        return version;
    }

    /// <summary>Reads the Registry's required Core Properties and optional common text Properties.</summary>
    public async ValueTask<JsonElement> ReadRegistryPropertiesAsync(NodeId root,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var selection = await BrowseEntityReferencesAsync(root, registryModel?.Attributes,
            ModelPropertyOwner.Registry, "registryid", cancellationToken: cancellationToken).ConfigureAwait(false);
        var references = selection.Mapped;
        ValidateMappedPropertyNames(references, registryModel?.Attributes, ModelPropertyOwner.Registry,
            "registryid", "Registry");
        var components = references.Where(reference =>
                reference.NodeClass == NodeClass.Variable && reference.BrowseName.Name is not null)
            .GroupBy(reference => reference.BrowseName.Name!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var values = new Dictionary<string, OpcUaJsonValue>(StringComparer.Ordinal);
        foreach (var name in new[] { "RegistryId", "SpecVersion", "Xid", "Epoch", "CreatedAt", "ModifiedAt" })
        {
            if (!components.TryGetValue(name, out var matches))
            {
                throw new FederationException(FederationErrorCode.NotFound,
                    $"The Registry has no {name} Property.");
            }
            values.Add(name, await session.ReadJsonValueAsync(Unique(matches, name).Target, cancellationToken)
                .ConfigureAwait(false));
        }

        if (values["SpecVersion"].BuiltInType != BuiltInType.String ||
            values["SpecVersion"].Value.ValueKind != JsonValueKind.String)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The Registry SpecVersion Property is not a String.");
        }

        if (values["SpecVersion"].Value.GetString() != acceptedSpecVersion)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Registry SpecVersion changed after it was accepted by this Session.");
        }

        if (values["RegistryId"].BuiltInType != BuiltInType.String ||
            values["RegistryId"].Value.ValueKind != JsonValueKind.String ||
            string.IsNullOrEmpty(values["RegistryId"].Value.GetString()) ||
            values["SpecVersion"].BuiltInType != BuiltInType.String ||
            values["SpecVersion"].Value.ValueKind != JsonValueKind.String ||
            values["Xid"].BuiltInType != BuiltInType.String ||
            values["Xid"].Value.ValueKind != JsonValueKind.String || values["Xid"].Value.GetString() != "/" ||
            values["Epoch"].BuiltInType != BuiltInType.UInt32 ||
            values["Epoch"].Value.ValueKind != JsonValueKind.Number ||
            !values["Epoch"].Value.TryGetUInt32(out _) ||
            values["CreatedAt"].BuiltInType != BuiltInType.DateTime ||
            values["CreatedAt"].Value.ValueKind != JsonValueKind.String ||
            !IsRfc3339Timestamp(values["CreatedAt"].Value.GetString()!) ||
            values["ModifiedAt"].BuiltInType != BuiltInType.DateTime ||
            values["ModifiedAt"].Value.ValueKind != JsonValueKind.String ||
            !IsRfc3339Timestamp(values["ModifiedAt"].Value.GetString()!))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The Registry's required Properties have invalid values or contradict the selected root or SpecVersion.");
        }

        var entity = new JsonObject();
        foreach (var pair in values)
        {
            entity[CoreName(pair.Key)] = JsonNode.Parse(pair.Value.Value.GetRawText());
        }
        foreach (var name in new[] { "Name", "Description", "Documentation", "RegistryUri" })
        {
            if (!components.TryGetValue(name, out var matches))
            {
                continue;
            }
            var value = await session.ReadJsonValueAsync(Unique(matches, name).Target, cancellationToken)
                .ConfigureAwait(false);
            if (value.BuiltInType != BuiltInType.String || value.Value.ValueKind != JsonValueKind.String)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Registry's optional {name} Property is not a String.");
            }
            if (name == "RegistryUri")
            {
                _ = FederationSyntax.RegistryIdentity(value.Value.GetString());
            }
            entity[CoreName(name)] = JsonNode.Parse(value.Value.GetRawText());
        }
        if (registryModel is { } model)
        {
            await AddModelledPropertiesAsync(root, selection, entity, model.Attributes, ModelPropertyOwner.Registry,
                "Registry", cancellationToken).ConfigureAwait(false);
        }
        return RegistryJson.Parse(entity.ToJsonString()).RootElement;
    }

    /// <summary>Reads one Group from the mapped GroupCollectionType folder.</summary>
    public async ValueTask<JsonElement> ReadGroupPropertiesAsync(NodeId registryRoot, string groupCollection,
        string groupId, NodeId groupType, NodeId groupCollectionType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        _ = RequireGroupDefinition(groupCollection);
        _ = new FederationReadRequest(FederationOperation.Collection, "/" + groupCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, GroupXid(groupCollection, groupId));
        var groups = await FindGroupsAsync(registryRoot, groupCollection, groupType, groupCollectionType,
            cancellationToken).ConfigureAwait(false);
        var group = Unique(groups.Where(candidate =>
                string.Equals(candidate.BrowseName.Name, groupId, StringComparison.Ordinal)).ToArray(), groupId);
        return await ReadGroupEntityAsync(group, groupCollection, groupId,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resolves one Group from the mapped GroupCollectionType folder.</summary>
    public async ValueTask<NodeId> ResolveGroupNodeAsync(NodeId registryRoot, string groupCollection,
        string groupId, NodeId groupType, NodeId groupCollectionType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        _ = RequireGroupDefinition(groupCollection);
        _ = new FederationReadRequest(FederationOperation.Collection, "/" + groupCollection);
        var xid = GroupXid(groupCollection, groupId);
        _ = new FederationReadRequest(FederationOperation.Entity, xid);
        var groups = await FindGroupsAsync(registryRoot, groupCollection, groupType, groupCollectionType,
            cancellationToken).ConfigureAwait(false);
        var group = Unique(groups.Where(candidate =>
                string.Equals(candidate.BrowseName.Name, groupId, StringComparison.Ordinal)).ToArray(), groupId);
        _ = await ReadGroupEntityAsync(group, groupCollection, groupId,
            cancellationToken).ConfigureAwait(false);
        return group.Target;
    }

    /// <summary>Reads Groups from the mapped GroupCollectionType folder.</summary>
    public async ValueTask<JsonElement> ReadGroupCollectionAsync(NodeId registryRoot, string groupCollection,
        NodeId groupType, NodeId groupCollectionType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        _ = RequireGroupDefinition(groupCollection);
        _ = new FederationReadRequest(FederationOperation.Collection, "/" + groupCollection);
        var groups = await FindGroupsAsync(registryRoot, groupCollection, groupType, groupCollectionType,
            cancellationToken).ConfigureAwait(false);
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var collection = new JsonArray();
        foreach (var group in groups)
        {
            var groupId = group.BrowseName.Name;
            if (string.IsNullOrEmpty(groupId) || !identifiers.Add(groupId))
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    "The Group collection contains an empty or duplicate GroupId.");
            }
            _ = new FederationReadRequest(FederationOperation.Entity, GroupXid(groupCollection, groupId));
            var entity = await ReadGroupEntityAsync(group, groupCollection, groupId, cancellationToken)
                .ConfigureAwait(false);
            collection.Add(JsonNode.Parse(entity.GetRawText()));
        }
        return RegistryJson.Parse(collection.ToJsonString()).RootElement;
    }

    /// <summary>Reads one ResourceType file's fixed metadata without reading its document bytes.</summary>
    public async ValueTask<JsonElement> ReadResourcePropertiesAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId = null,
        NodeId? resourceVersionsType = null, CancellationToken cancellationToken = default)
    {
        var projection = await ReadResourceProjectionAsync(groupNode, groupXid, resourceCollection, resourceId,
            resourceType, versionId, resourceVersionsType, cancellationToken).ConfigureAwait(false);
        return projection.Metadata;
    }

    /// <summary>Reads Resource metadata and retains a mapped ResourceUrl outside Core metadata.</summary>
    public async ValueTask<OpcUaResourceProjection> ReadResourceProjectionAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId = null,
        NodeId? resourceVersionsType = null, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType, resourceVersionsType,
            versionId, cancellationToken).ConfigureAwait(false);
        return await ReadResourceProjectionAsync(resource.Selected, resource.Logical.Target, groupXid,
            resourceCollection, resourceId, versionId, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<(JsonElement Metadata, NodeId Node)> ReadVersionPropertiesForCollectionAsync(
        NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string versionId,
        NodeId resourceVersionsType, bool isDefault, CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType, resourceVersionsType,
            versionId, cancellationToken).ConfigureAwait(false);
        var projection = await ReadResourceProjectionCaptureAsync(resource.Selected, resource.Logical.Target, groupXid,
            resourceCollection, resourceId, versionId, cancellationToken, isDefault).ConfigureAwait(false);
        return (projection.Projection.Metadata, resource.Selected.Target);
    }

    /// <summary>Resolves and validates a metadata-only Resource by its Registry path.</summary>
    public async ValueTask<NodeId> ResolveMetadataResourceNodeAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId metadataResourceType,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        EnsureMetadataOnlyDefinition(RequireResourceDefinition(groupXid, resourceCollection));
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindTypedChildAsync(groupNode, resourceId, metadataResourceType, cancellationToken)
            .ConfigureAwait(false);
        _ = await ReadMetadataResourceSnapshotAsync(resource, groupXid, resourceCollection, resourceId, null,
            cancellationToken).ConfigureAwait(false);
        return resource.Target;
    }

    /// <summary>Reads Resource Meta properties from the logical Resource, independently of its default Version.</summary>
    public async ValueTask<JsonElement> ReadResourceMetaPropertiesAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var definition = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindTypedChildAsync(groupNode, resourceId, resourceType, cancellationToken)
            .ConfigureAwait(false);
        var resourceXid = GroupXidFromParent(groupXid, resourceCollection, resourceId, null);
        var selection = await BrowseEntityReferencesAsync(resource.Target, definition.MetaAttributes,
            ModelPropertyOwner.ResourceMeta, definition.Singular + "id", cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var references = selection.Mapped;
        ValidateMappedPropertyNames(references, definition.MetaAttributes, ModelPropertyOwner.ResourceMeta,
            definition.Singular + "id", "Resource Meta");
        var properties = await ReadPropertyValuesAsync(references,
            ["Xid", "MetaEpoch", "MetaCreatedAt", "MetaModifiedAt", "MetaName", "MetaDescription",
                "MetaDocumentation", "MetaXref", "MetaDefaultVersionSticky", "MetaReadonly",
                "MetaCompatibility", "MetaDeprecated", "VersionId"],
            cancellationToken).ConfigureAwait(false);
        if (properties.TryGetValue("Xid", out var xid) &&
            (xid.BuiltInType != BuiltInType.String || xid.Value.ValueKind != JsonValueKind.String ||
             xid.Value.GetString() != resourceXid))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The logical Resource Xid Property contradicts the selected AddressSpace path.");
        }
        var entity = new JsonObject
        {
            [definition.Singular + "id"] = resourceId,
            ["xid"] = resourceXid + "/meta"
        };

        if (properties.TryGetValue("MetaEpoch", out var epoch))
        {
            if (epoch.BuiltInType != BuiltInType.UInt32 ||
                epoch.Value.ValueKind != JsonValueKind.Number || !epoch.Value.TryGetUInt32(out _))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The Resource Meta Epoch is not a UInt32.");
            }
            entity["epoch"] = JsonNode.Parse(epoch.Value.GetRawText());
        }

        foreach (var name in new[] { "MetaCreatedAt", "MetaModifiedAt" })
        {
            if (!properties.TryGetValue(name, out var value))
            {
                continue;
            }
            if (value.BuiltInType != BuiltInType.DateTime ||
                value.Value.ValueKind != JsonValueKind.String ||
                !IsRfc3339Timestamp(value.Value.GetString()!))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Resource Meta {name} Property is not a zoned DateTime.");
            }
            entity[CoreName(name["Meta".Length..])] = JsonNode.Parse(value.Value.GetRawText());
        }

        foreach (var name in new[] { "MetaName", "MetaDescription", "MetaDocumentation", "MetaXref", "MetaCompatibility" })
        {
            if (!properties.TryGetValue(name, out var value))
            {
                continue;
            }
            if (value.BuiltInType != BuiltInType.String || value.Value.ValueKind != JsonValueKind.String)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Resource Meta {name} Property is not a String.");
            }
            entity[CoreName(name["Meta".Length..])] = JsonNode.Parse(value.Value.GetRawText());
        }

        foreach (var name in new[] { "MetaDefaultVersionSticky", "MetaReadonly" })
        {
            if (!properties.TryGetValue(name, out var value))
            {
                continue;
            }
            if (value.BuiltInType != BuiltInType.Boolean || value.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Resource Meta {name} Property is not a Boolean.");
            }
            entity[CoreName(name["Meta".Length..])] = JsonNode.Parse(value.Value.GetRawText());
        }

        if (properties.TryGetValue("MetaDeprecated", out var deprecated))
        {
            entity["deprecated"] = ReadDeprecationValue(deprecated, cancellationToken);
        }

        if (properties.TryGetValue("MetaXref", out var xref))
        {
            _ = ValidateXref(registryModel!, definition, xref.Value.GetString()!);
        }
        if (properties.TryGetValue("VersionId", out var defaultVersion))
        {
            if (defaultVersion.BuiltInType != BuiltInType.String ||
                defaultVersion.Value.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(defaultVersion.Value.GetString()))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The logical Resource VersionId is not a nonempty String.");
            }
            entity["defaultversionid"] = JsonNode.Parse(defaultVersion.Value.GetRawText());
        }

        await AddModelledPropertiesAsync(resource.Target, selection, entity,
            definition.MetaAttributes, ModelPropertyOwner.ResourceMeta,
            "Resource Meta", cancellationToken).ConfigureAwait(false);

        return RegistryJson.Parse(entity.ToJsonString()).RootElement;
    }

    internal static string[] ValidateXref(RegistryModel model, RegistryResourceDefinition source, string xref)
    {
        const string message = "MetaXref must name a same-typed Resource in the selected Registry.";
        string[] parts;
        try
        {
            parts = new FederationReadRequest(FederationOperation.Entity, xref).Parts;
        }
        catch (FederationException exception) when (exception.Code == FederationErrorCode.InvalidPackage)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, message, "malformed_xref", exception);
        }
        if (parts.Length != 4 || !model.Groups.TryGetValue(parts[0], out var group) ||
            !group.Resources.TryGetValue(parts[2], out var target) || !ReferenceEquals(source, target))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage, message, "malformed_xref");
        }
        return parts;
    }

    private static JsonObject ReadDeprecationValue(OpcUaJsonValue value, CancellationToken cancellationToken)
    {
        if (value.BuiltInType != BuiltInType.ExtensionObject ||
            value.DataTypeName != "DeprecationDataType" || value.Value.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The Resource Meta MetaDeprecated Property is not a DeprecationDataType.");
        }

        var result = new JsonObject();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.Value.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = property.Name switch
            {
                "Effective" => "effective",
                "Removal" => "removal",
                "Alternative" => "alternative",
                "Documentation" => "documentation",
                _ => throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Resource Meta MetaDeprecated Property contains an unknown '{property.Name}' field.")
            };
            if (!seen.Add(name))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Resource Meta MetaDeprecated Property contains duplicate '{property.Name}' fields.");
            }

            var field = property.Value;
            if (property.Name is "Effective" or "Removal")
            {
                if (field.ValueKind != JsonValueKind.String || !IsRfc3339Timestamp(field.GetString()!))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        $"The Resource Meta MetaDeprecated {property.Name} field is not a zoned DateTime.");
                }
            }
            else if (field.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(field.GetString()) ||
                field.GetString()!.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
                !Uri.TryCreate(field.GetString(), UriKind.RelativeOrAbsolute, out _))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Resource Meta MetaDeprecated {property.Name} field is not a UriString.");
            }

            result[name] = JsonNode.Parse(field.GetRawText());
        }

        if (result["effective"] is JsonValue effective && result["removal"] is JsonValue removal)
        {
            try
            {
                RegistryMetadataValidator.ValidateSystemDeprecationRange(
                    effective.GetValue<string>(), removal.GetValue<string>(), cancellationToken: cancellationToken);
            }
            catch (RegistryException exception)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The Resource Meta MetaDeprecated range is invalid.", exception.Diagnostic.Code, exception);
            }
        }
        return result;
    }

    /// <summary>Resolves and validates the logical Resource or exact Version selected by the request.</summary>
    public ValueTask<NodeId> ResolveResourceNodeAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId = null,
        NodeId? resourceVersionsType = null, CancellationToken cancellationToken = default) =>
        ResolveResourceNodeAsync(groupNode, groupXid, resourceCollection, resourceId, resourceType,
            versionId, resourceVersionsType, requireFileType: false, cancellationToken);

    internal async ValueTask<NodeId> ResolveResourceNodeAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId,
        NodeId? resourceVersionsType, bool requireFileType, CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType,
            resourceVersionsType, versionId, cancellationToken).ConfigureAwait(false);
        if (requireFileType && (resource.Logical.TypeDefinition is not { } actualType ||
            !await session.IsTypeOrSubtypeAsync(actualType, s_fileType, cancellationToken).ConfigureAwait(false)))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The external Resource must be a FileType Object or a subtype.");
        }
        _ = await ReadResourceEntityAsync(resource.Selected, resource.Logical.Target, groupXid, resourceCollection,
            resourceId, versionId, cancellationToken).ConfigureAwait(false);
        return resource.Selected.Target;
    }

    /// <summary>Reads the document bytes of a model-declared document-bearing ResourceType.</summary>
    public async ValueTask<byte[]> ReadResourceDocumentAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId = null,
        NodeId? resourceVersionsType = null, CancellationToken cancellationToken = default)
    {
        ValidateResourceDocumentRequest(groupXid, resourceCollection, resourceId, versionId);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType, resourceVersionsType,
            versionId, cancellationToken).ConfigureAwait(false);
        var before = await ReadResourceProjectionAsync(resource.Selected, resource.Logical.Target, groupXid,
            resourceCollection, resourceId, versionId, cancellationToken).ConfigureAwait(false);
        JsonElement? meta = versionId is null
            ? await ReadResourceMetaPropertiesAsync(groupNode, groupXid, resourceCollection, resourceId,
                resourceType, cancellationToken).ConfigureAwait(false)
            : null;
        cancellationToken.ThrowIfCancellationRequested();
        var document = await ReadFileAsync(resource.Selected.Target, cancellationToken).ConfigureAwait(false);
        var after = await ReadResourceProjectionAsync(resource.Selected, resource.Logical.Target, groupXid,
            resourceCollection, resourceId, versionId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ResourceProjectionsEqual(before, after))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The selected Resource or Version changed while reading its document.");
        }
        if (meta is { } beforeMeta)
        {
            var afterMeta = await ReadResourceMetaPropertiesAsync(groupNode, groupXid, resourceCollection,
                resourceId, resourceType, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!JsonNode.DeepEquals(JsonNode.Parse(beforeMeta.GetRawText()), JsonNode.Parse(afterMeta.GetRawText())))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "Resource Meta changed while selecting and reading the default Version document.");
            }
        }
        return document;
    }

    internal IOpcUaRegistrySession Session => session;
    internal int MaxBytes => maxBytes;
    internal async ValueTask<int> FileChunkSizeAsync(NodeId file, CancellationToken cancellationToken)
    {
        var limit = await session.ReadFileMaxByteStringLengthAsync(file, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (limit == 0)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The advertised FileType buffer limit does not permit a positive-length transfer.");
        }
        return limit is { } maximum ? (int)Math.Min((uint)chunkSize, maximum) : chunkSize;
    }
    internal void EnsureSpecVersionValidatedForWrite() => EnsureSpecVersionValidated();

    internal async ValueTask<NodeId> ResolveResourceDocumentAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId,
        NodeId? resourceVersionsType, CancellationToken cancellationToken)
    {
        ValidateResourceDocumentRequest(groupXid, resourceCollection, resourceId, versionId);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType, resourceVersionsType,
            versionId, cancellationToken).ConfigureAwait(false);
        _ = await ReadResourceEntityAsync(resource.Selected, resource.Logical.Target, groupXid, resourceCollection,
            resourceId, versionId, cancellationToken).ConfigureAwait(false);
        return resource.Selected.Target;
    }

    internal void ValidateResourceDocumentRequest(string groupXid, string resourceCollection,
        string resourceId, string? versionId)
    {
        EnsureSpecVersionValidated();
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        if (!RequireResourceDefinition(groupXid, resourceCollection).HasDocument)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The resource model declares hasdocument=false.");
        }
        _ = new FederationReadRequest(FederationOperation.Entity,
            GroupXidFromParent(groupXid, resourceCollection, resourceId, versionId));
    }

    /// <summary>Reads logical Resources identified by the qualified BrowseNames in their collection.</summary>
    public async ValueTask<JsonElement> ReadResourceCollectionAsync(NodeId groupNode, string groupXid,
        string resourceCollection, NodeId resourceType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        _ = new FederationReadRequest(FederationOperation.Collection,
            groupXid.TrimEnd('/') + "/" + resourceCollection);
        var resources = await FindTypedChildrenAsync(groupNode, resourceType, cancellationToken).ConfigureAwait(false);
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var collection = new JsonArray();
        foreach (var resource in resources)
        {
            var resourceId = resource.BrowseName.Name;
            if (string.IsNullOrEmpty(resourceId))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A ResourceType child has an empty BrowseName.");
            }
            if (!identifiers.Add(resourceId))
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    $"The resource collection contains duplicate ResourceId '{resourceId}'.");
            }
            var entity = await ReadResourceEntityAsync(resource, resource.Target, groupXid, resourceCollection,
                resourceId, null, cancellationToken).ConfigureAwait(false);
            collection.Add(JsonNode.Parse(entity.GetRawText()));
        }
        return RegistryJson.Parse(collection.ToJsonString()).RootElement;
    }

    /// <summary>Reads metadata-only Resources through their read-only Metadata FileType view.</summary>
    public async ValueTask<JsonElement> ReadMetadataResourceCollectionAsync(NodeId groupNode, string groupXid,
        string resourceCollection, NodeId metadataResourceType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var definition = RequireResourceDefinition(groupXid, resourceCollection);
        EnsureMetadataOnlyDefinition(definition);
        _ = new FederationReadRequest(FederationOperation.Collection,
            groupXid.TrimEnd('/') + "/" + resourceCollection);

        var resources = await FindTypedChildrenAsync(groupNode, metadataResourceType, cancellationToken)
            .ConfigureAwait(false);
        var resourceIds = new HashSet<string>(StringComparer.Ordinal);
        var collection = new JsonArray();
        foreach (var resource in resources)
        {
            var resourceId = resource.BrowseName.Name;
            if (string.IsNullOrEmpty(resourceId))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A MetadataResourceType child has an empty BrowseName.");
            }
            if (!resourceIds.Add(resourceId))
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    $"The metadata resource collection contains duplicate ResourceId '{resourceId}'.");
            }
            var references = await BrowseMappedReferencesAsync(resource.Target, definition.Attributes,
                ModelPropertyOwner.LogicalResource, definition.Singular + "id",
                selectedNames: [definition.Singular + "id"], cancellationToken: cancellationToken).ConfigureAwait(false);
            ValidateMappedPropertyNames(references, definition.Attributes, ModelPropertyOwner.LogicalResource,
                definition.Singular + "id", "Metadata Resource", definition.Singular + "id");
            var properties = await ReadPropertyValuesAsync(references, ["ResourceId"], cancellationToken)
                .ConfigureAwait(false);
            if (!properties.TryGetValue("ResourceId", out var identifier) ||
                identifier.BuiltInType != BuiltInType.String ||
                identifier.Value.ValueKind != JsonValueKind.String ||
                !string.Equals(identifier.Value.GetString(), resourceId, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A MetadataResourceType ResourceId does not match its BrowseName.");
            }
            collection.Add((JsonNode?)new JsonObject { [definition.Singular + "id"] = resourceId });
        }
        return RegistryJson.Parse(collection.ToJsonString()).RootElement;
    }

    /// <summary>Reads one metadata-only Resource or its sole Version without inventing a Versions folder.</summary>
    public async ValueTask<JsonElement> ReadMetadataResourceAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId metadataResourceType, string? versionId = null,
        CancellationToken cancellationToken = default) =>
        (await ReadMetadataResourceSnapshotAsync(groupNode, groupXid, resourceCollection, resourceId,
            metadataResourceType, versionId, cancellationToken).ConfigureAwait(false)).Metadata;

    internal async ValueTask<(JsonElement Metadata, string? ObservedVersionId)> ReadMetadataResourceSnapshotAsync(
        NodeId groupNode, string groupXid, string resourceCollection, string resourceId, NodeId metadataResourceType,
        string? versionId, CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        EnsureMetadataOnlyDefinition(RequireResourceDefinition(groupXid, resourceCollection));
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindTypedChildAsync(groupNode, resourceId, metadataResourceType, cancellationToken)
            .ConfigureAwait(false);
        return await ReadMetadataResourceSnapshotAsync(resource, groupXid, resourceCollection, resourceId, versionId,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(JsonElement Metadata, string? ObservedVersionId)> ReadMetadataResourceSnapshotAsync(
        OpcUaReference resource, string groupXid, string resourceCollection, string resourceId, string? versionId,
        CancellationToken cancellationToken)
    {
        var definition = RequireResourceDefinition(groupXid, resourceCollection);
        var resourceXid = GroupXidFromParent(groupXid, resourceCollection, resourceId, null);
        var selectedXid = GroupXidFromParent(groupXid, resourceCollection, resourceId, versionId);
        var file = await FindFileComponentAsync(resource.Target, "Metadata", s_fileType, cancellationToken)
            .ConfigureAwait(false);
        JsonElement projected = default;
        string? observedVersionId = null;
        byte[] bytes = await ReadFileAsync(file, async () =>
        {
            var references = await BrowseMappedReferencesAsync(resource.Target, null,
                ModelPropertyOwner.LogicalResource, definition.Singular + "id",
                selectedNames: [definition.Singular + "id", "versionid", "xid", "epoch", "createdat", "modifiedat",
                    "name", "description", "documentation"], cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            ValidateMappedPropertyNames(references, null, ModelPropertyOwner.LogicalResource,
                definition.Singular + "id", "Metadata Resource");
            var properties = await ReadPropertyValuesAsync(references,
                ["ResourceId", "VersionId", "Xid", "Epoch", "CreatedAt", "ModifiedAt", "Name",
                    "Description", "Documentation"],
                cancellationToken).ConfigureAwait(false);
            if (properties.TryGetValue("VersionId", out var version))
            {
                if (version.BuiltInType != BuiltInType.String ||
                    version.Value.ValueKind != JsonValueKind.String ||
                    string.IsNullOrEmpty(version.Value.GetString()))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "The metadata Resource VersionId is not a nonempty String.");
                }
                if (versionId is not null &&
                    !string.Equals(version.Value.GetString(), versionId, StringComparison.Ordinal))
                {
                    throw new FederationException(FederationErrorCode.NotFound,
                        "The requested metadata VersionId does not match the observed sole Version.");
                }
                observedVersionId = version.Value.GetString();
            }
            else if (versionId is not null)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The metadata Resource has no observed VersionId to select.");
            }
            if (!TryReadUaString(properties, "ResourceId", out var observedId) || observedId != resourceId)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The MetadataResourceType ResourceId does not match its BrowseName.");
            }
            projected = BuildEntityProperties(properties, definition.Singular + "id", resourceId,
                resourceXid,
                ["Name", "Description", "Documentation"]);
        }, cancellationToken).ConfigureAwait(false);
        var entity = JsonNode.Parse(projected.GetRawText())!.AsObject();
        if (observedVersionId is not null)
        {
            entity["versionid"] = observedVersionId;
            entity["isdefault"] = true;
        }

        JsonElement metadata;
        try
        {
            metadata = RegistryJson.Parse(bytes, new RegistryJsonLimits { MaxBytes = maxBytes }).RootElement;
        }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage;
            throw new FederationException(code, "The Metadata FileType does not contain valid bounded JSON.",
                exception.Diagnostic.Code, exception);
        }
        if (metadata.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The Metadata FileType JSON root must be an object.");
        }

        foreach (var property in metadata.EnumerateObject())
        {
            var value = JsonNode.Parse(property.Value.GetRawText());
            if (entity.TryGetPropertyValue(property.Name, out var existing) &&
                !JsonNode.DeepEquals(existing, value))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Metadata FileType contradicts the '{property.Name}' Property projection.");
            }
            entity[property.Name] = value;
        }
        if (entity["meta"] is JsonObject meta)
        {
            var identifierName = definition.Singular + "id";
            if (meta.TryGetPropertyValue(identifierName, out var existing) &&
                !JsonNode.DeepEquals(existing, JsonValue.Create(resourceId)))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The Metadata FileType contradicts the Meta '{identifierName}' Property projection.");
            }
            meta[identifierName] = resourceId;
            var metaXid = resourceXid + "/meta";
            if (meta.TryGetPropertyValue("xid", out var existingXid) &&
                !JsonNode.DeepEquals(existingXid, JsonValue.Create(metaXid)))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The Metadata FileType contradicts the Resource Meta Xid.");
            }
            meta["xid"] = metaXid;
        }
        // The raw Metadata file describes the Resource even when selecting its sole Version.
        entity["xid"] = selectedXid;
        return (RegistryJson.Parse(entity.ToJsonString()).RootElement, observedVersionId);
    }

    private static void EnsureMetadataOnlyDefinition(RegistryResourceDefinition definition)
    {
        if (definition.HasDocument || definition.MaxVersions != 1)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A MetadataResourceType mapping requires hasdocument=false and maxversions=1.");
        }
    }

    /// <summary>Reads sibling ResourceType files materialized as versions of one resource.</summary>
    public async ValueTask<JsonElement> ReadVersionCollectionAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, NodeId resourceVersionsType,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var definition = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resourceXid = GroupXidFromParent(groupXid, resourceCollection, resourceId, null);
        _ = new FederationReadRequest(FederationOperation.Collection, resourceXid + "/versions");
        var logicalResource = await FindTypedChildAsync(groupNode, resourceId, resourceType, cancellationToken)
            .ConfigureAwait(false);
        var logicalReferences = await BrowseAllAsync(logicalResource.Target, cancellationToken).ConfigureAwait(false);
        var versionsContainer = await FindVersionsContainerAsync(logicalReferences, resourceVersionsType,
            cancellationToken).ConfigureAwait(false);
        var resources = await FindTypedChildrenAsync(versionsContainer.Target, resourceType, cancellationToken)
            .ConfigureAwait(false);
        var capturedDefault = resources.Count != 0
            ? await ReadMappedDefaultVersionIdAsync(logicalReferences, groupXid, resourceCollection, resourceId,
                definition, cancellationToken).ConfigureAwait(false)
            : null;
        var versions = new JsonArray();
        var versionDefaults = new List<(NodeId Node, string Id, JsonObject Entity, NodeId? MappedProperty)>();
        var versionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            CheckVersionType(logicalResource, resource);
            var browseName = resource.BrowseName.Name;
            if (string.IsNullOrEmpty(browseName))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A ResourceType child has an empty BrowseName.");
            }
            if (!versionIds.Add(browseName))
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    $"The version collection contains duplicate VersionId '{browseName}'.");
            }
        }

        Dictionary<string, NodeId?>? initialDefaultProperties = null;
        string? inferredDefault = null;
        if (resources.Count != 0 && capturedDefault is null && HasDefaultCondition(definition))
        {
            initialDefaultProperties = new Dictionary<string, NodeId?>(StringComparer.Ordinal);
            var observedDefaults = new List<(string Id, bool? IsDefault)>();
            foreach (var resource in resources)
            {
                var property = await FindMappedDefaultPropertyAsync(resource.Target, definition,
                    ModelPropertyOwner.Version, cancellationToken).ConfigureAwait(false);
                bool? isDefault = null;
                if (property is not null)
                {
                    var value = await session.ReadJsonValueAsync(property.Target, cancellationToken)
                        .ConfigureAwait(false);
                    if (value.BuiltInType != BuiltInType.Boolean ||
                        value.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            "The Version's mapped IsDefault Property is not a Boolean.");
                    }
                    isDefault = value.Value.GetBoolean();
                }
                var id = resource.BrowseName.Name!;
                initialDefaultProperties.Add(id, property?.Target);
                observedDefaults.Add((id, isDefault));
            }
            inferredDefault = InferDefaultVersionId(observedDefaults);
        }

        foreach (var resource in resources)
        {
            var browseName = resource.BrowseName.Name!;
            var projection = await ReadResourceProjectionCaptureAsync(resource, logicalResource.Target, groupXid,
                resourceCollection, resourceId, browseName, cancellationToken,
                inferredDefault is null ? null : string.Equals(browseName, inferredDefault, StringComparison.Ordinal))
                .ConfigureAwait(false);
            if (initialDefaultProperties is not null &&
                !Equals(initialDefaultProperties[browseName], projection.MappedDefaultProperty))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "A mapped IsDefault Property changed while projecting the Versions collection.");
            }
            var entity = JsonNode.Parse(projection.Projection.Metadata.GetRawText())!.AsObject();
            versions.Add((JsonNode)entity);
            versionDefaults.Add((resource.Target, browseName, entity, projection.MappedDefaultProperty));
        }
        var observesDefault = resources.Count != 0 &&
            (HasDefaultCondition(definition) || versionDefaults.Any(static version => version.MappedProperty is not null));
        if (observesDefault)
        {
            var observedDefault = await ReadMappedDefaultVersionIdAsync(logicalResource.Target, groupXid,
                resourceCollection, resourceId, definition, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(capturedDefault, observedDefault, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Resource's default Version changed while projecting its Versions collection.");
            }
            var selectedDefault = capturedDefault ?? inferredDefault ?? InferDefaultVersionId(versionDefaults
                .Select(static version => (version.Id, version.Entity["isdefault"]?.GetValue<bool>())).ToArray());
            var defaultCount = 0;
            foreach (var version in versionDefaults)
            {
                var existing = version.Entity["isdefault"];
                var isDefault = string.Equals(version.Id, selectedDefault, StringComparison.Ordinal);
                if (existing is not null && existing.GetValue<bool>() != isDefault)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "A Version's IsDefault Property contradicts the selected default Version.");
                }
                version.Entity["isdefault"] = isDefault;
                if (isDefault)
                {
                    defaultCount++;
                }
                if (version.MappedProperty is not null)
                {
                    await VerifyMappedDefaultAsync(version.Node, definition, ModelPropertyOwner.Version,
                        isDefault, version.MappedProperty, cancellationToken).ConfigureAwait(false);
                }
                else if (await FindMappedDefaultPropertyAsync(version.Node, definition, ModelPropertyOwner.Version,
                    cancellationToken).ConfigureAwait(false) is not null)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "A mapped IsDefault Property appeared while projecting the Versions collection.");
                }
            }
            if (defaultCount != 1)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Versions collection does not identify exactly one default Version.");
            }
        }
        return RegistryJson.Parse(versions.ToJsonString()).RootElement;
    }

    private static string InferDefaultVersionId(IReadOnlyCollection<(string Id, bool? IsDefault)> versions)
    {
        var mappedDefaults = versions.Where(static version => version.IsDefault == true).ToArray();
        if (mappedDefaults.Length > 1)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Versions collection identifies multiple default Versions.");
        }
        if (mappedDefaults.Length == 1)
        {
            return mappedDefaults[0].Id;
        }
        var unknown = versions.Where(static version => version.IsDefault is null).ToArray();
        if (unknown.Length == 0)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Versions collection does not identify a default Version.");
        }
        if (unknown.Length > 1)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The Versions collection does not supply enough state to determine its default.");
        }
        return unknown[0].Id;
    }

    private async ValueTask<JsonElement> ReadResourceEntityAsync(OpcUaReference resource, NodeId logicalResource,
        string groupXid, string resourceCollection, string resourceId, string? versionId,
        CancellationToken cancellationToken) =>
        (await ReadResourceProjectionAsync(resource, logicalResource, groupXid, resourceCollection, resourceId,
            versionId, cancellationToken).ConfigureAwait(false)).Metadata;

    private async ValueTask<OpcUaResourceProjection> ReadResourceProjectionAsync(OpcUaReference resource,
        NodeId logicalResource, string groupXid, string resourceCollection, string resourceId, string? versionId,
        CancellationToken cancellationToken) =>
        (await ReadResourceProjectionCaptureAsync(resource, logicalResource, groupXid, resourceCollection,
            resourceId, versionId, cancellationToken).ConfigureAwait(false)).Projection;

    private async ValueTask<(OpcUaResourceProjection Projection, NodeId? MappedDefaultProperty)>
        ReadResourceProjectionCaptureAsync(OpcUaReference resource, NodeId logicalResource, string groupXid,
            string resourceCollection, string resourceId, string? versionId, CancellationToken cancellationToken,
            bool? collectionDefault = null)
    {
        var before = await CaptureResourceProjectionAsync(resource, logicalResource, groupXid, resourceCollection,
            resourceId, versionId, includeExternalReference: false, cancellationToken, collectionDefault)
            .ConfigureAwait(false);
        if (before.Projection.ResourceUrl is not null)
        {
            var after = await CaptureResourceProjectionAsync(resource, logicalResource, groupXid, resourceCollection,
                resourceId, versionId, includeExternalReference: false, cancellationToken, collectionDefault)
                .ConfigureAwait(false);
            if (!ResourceProjectionsEqual(before.Projection, after.Projection) ||
                !Equals(before.ExternalReference, after.ExternalReference) ||
                !Equals(before.MappedDefaultProperty, after.MappedDefaultProperty))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The selected Resource or Version changed while projecting its document source.");
            }
        }
        return (before.Projection, before.MappedDefaultProperty);
    }

    private async ValueTask<(OpcUaResourceProjection Projection, ExpandedNodeId? ExternalReference,
        NodeId? MappedDefaultProperty)>
        CaptureResourceProjectionAsync(OpcUaReference resource, NodeId logicalResource, string groupXid,
            string resourceCollection, string resourceId, string? versionId, bool includeExternalReference,
            CancellationToken cancellationToken, bool? collectionDefault = null)
    {
        var definition = RequireResourceDefinition(groupXid, resourceCollection);
        var resourceXid = GroupXidFromParent(groupXid, resourceCollection, resourceId, versionId);
        var owner = versionId is null ? ModelPropertyOwner.LogicalResource : ModelPropertyOwner.Version;
        var observesDefault = HasDefaultCondition(definition) || collectionDefault is not null;
        var capturedDefault = observesDefault && versionId is not null
            ? await ReadMappedDefaultVersionIdAsync(logicalResource, groupXid, resourceCollection, resourceId,
                definition, cancellationToken).ConfigureAwait(false)
            : null;
        var selection = await BrowseEntityReferencesAsync(resource.Target, definition.Attributes, owner,
            definition.Singular + "id", excludeFileTypeProperties: true, mayProjectResourceUrl: true,
            additionalPropertyNames: includeExternalReference
                ? ["ResourceUrl", "ExternalReference"]
                : ["ResourceUrl"],
            cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var references = selection.Mapped;
        var mappedDefaultProperties = MappedDefaultProperties(references, owner);
        if (!observesDefault && mappedDefaultProperties.Length != 0)
        {
            observesDefault = true;
            if (versionId is not null)
            {
                capturedDefault = await ReadMappedDefaultVersionIdAsync(logicalResource, groupXid,
                    resourceCollection, resourceId, definition, cancellationToken).ConfigureAwait(false);
            }
        }
        var entityName = versionId is null ? "Resource" : "Version";
        ValidateMappedPropertyNames(references, definition.Attributes, owner, definition.Singular + "id", entityName);
        List<string> propertyNames = ["Xid", "Epoch", "CreatedAt", "ModifiedAt", "Name", "Description", "Documentation",
            "Format", "ContentType", "ResourceUrl"];
        if (versionId is null)
        {
            propertyNames.Add("VersionId");
        }
        var properties = await ReadPropertyValuesAsync(references, propertyNames, cancellationToken).ConfigureAwait(false);
        var entity = BuildEntityProperties(properties, definition.Singular + "id", resourceId, resourceXid,
            ["Name", "Description", "Documentation", "VersionId", "Format", "ContentType"]);
        var entityObject = JsonNode.Parse(entity.GetRawText())!.AsObject();
        if (versionId is not null)
        {
            entityObject["versionid"] = resource.BrowseName.Name;
        }
        var observedVersion = entityObject["versionid"]?.GetValue<string>();
        if (observedVersion is { Length: 0 })
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The logical Resource VersionId is not a nonempty String.");
        }
        if (observesDefault && versionId is null)
        {
            capturedDefault = observedVersion;
        }
        if (observesDefault && capturedDefault is not null)
        {
            var isDefault = versionId is null || string.Equals(capturedDefault, versionId, StringComparison.Ordinal);
            if (collectionDefault is not null && collectionDefault != isDefault)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Version's collection default contradicts the logical Resource's VersionId.");
            }
            entityObject["isdefault"] = isDefault;
        }
        else if (collectionDefault is { } isDefault)
        {
            entityObject["isdefault"] = isDefault;
        }

        OpcUaResourceUrlProjection? resourceUrl = null;
        if (properties.TryGetValue("ResourceUrl", out var value))
        {
            if (value.BuiltInType != BuiltInType.String || value.Value.ValueKind != JsonValueKind.String)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The ResourceType ResourceUrl Property is not a String.");
            }
            var text = value.Value.GetString()!;
            var context = new OpcUaResourceUrlContext(groupXid, resourceCollection, resourceId,
                observedVersion, versionId is null, text);
            var mapping = resourceUrlMapping?.Invoke(context) ??
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "No caller mapping interprets the selected ResourceUrl.");
            ValidateResourceUrlMapping(mapping, text, context.VersionId);
            resourceUrl = new(text, mapping);
        }

        ExpandedNodeId? externalReference = null;
        if (includeExternalReference || resourceUrl is not null)
        {
            static bool IsExternalReference(OpcUaReference reference) =>
                reference.NodeClass == NodeClass.Variable &&
                string.Equals(reference.BrowseName.Name, "ExternalReference", StringComparison.Ordinal);
            var externalProperties = selection.Candidates.Any(IsExternalReference)
                ? references.Where(IsExternalReference).ToArray()
                : await FilterPropertyVariablesAsync(selection.Browsed.Where(reference =>
                    IsExternalReference(reference) &&
                    !SelectBindingNameDomainProperty(resource.Target, owner, reference, "externalreference",
                        selection.BindingDomainSelections, cancellationToken)).ToArray(),
                    cancellationToken, selection.Classification).ConfigureAwait(false);
            if (externalProperties.Count != 0)
            {
                externalReference = await session.ReadExpandedNodeIdAsync(
                    Unique(externalProperties, "ExternalReference").Target, cancellationToken).ConfigureAwait(false);
            }
        }
        if (resourceUrl is not null && externalReference is not null &&
            resourceUrl.Mapping.ConflictResolution == OpcUaResourceUrlConflictResolution.Reject)
        {
            throw new FederationException(FederationErrorCode.Ambiguous,
                "The selected Version has both ResourceUrl and ExternalReference without a selection policy.");
        }
        if (resourceUrl?.Mapping.Kind == OpcUaResourceUrlKind.DomainDocument &&
            (externalReference is null ||
             resourceUrl.Mapping.ConflictResolution == OpcUaResourceUrlConflictResolution.UseResourceUrl))
        {
            ValidateMappedPropertyNames(references, definition.Attributes, owner, definition.Singular + "id",
                entityName, resourceUrlAsDocument: true);
            if (definition.Singular == "resource")
            {
                // A domain ResourceUrl also maps to resourceurl for this singular name.
                var domainReferences = selection.Browsed.Where(reference =>
                    reference.NodeClass == NodeClass.Variable && reference.BrowseName.Name == "ResourceUrl" &&
                    SelectBindingNameDomainProperty(resource.Target, owner, reference, "resourceurl",
                        selection.BindingDomainSelections, cancellationToken)).ToArray();
                var domainProperties = await FilterPropertyVariablesAsync(domainReferences, cancellationToken,
                    selection.Classification).ConfigureAwait(false);
                var bindingTarget = Unique(references.Where(reference =>
                    reference.NodeClass == NodeClass.Variable && reference.BrowseName.Name == "ResourceUrl")
                    .ToArray(), "ResourceUrl").Target;
                if (domainProperties.Any(reference => !Equals(reference.Target, bindingTarget)))
                {
                    throw new FederationException(FederationErrorCode.Ambiguous,
                        $"The {entityName} has multiple Properties for model attribute 'resourceurl'.");
                }
            }
            entityObject[definition.Singular + "url"] = resourceUrl.Value;
        }

        await AddModelledPropertiesAsync(resource.Target, selection, entityObject, definition.Attributes, owner, entityName,
            cancellationToken).ConfigureAwait(false);
        if (mappedDefaultProperties.Length != 0)
        {
            await VerifyMappedDefaultAsync(resource.Target, definition, owner,
                entityObject["isdefault"]!.GetValue<bool>(), mappedDefaultProperties[0].Target, cancellationToken)
                .ConfigureAwait(false);
        }
        if (observesDefault)
        {
            var observedDefault = await ReadMappedDefaultVersionIdAsync(logicalResource, groupXid,
                resourceCollection, resourceId, definition, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(capturedDefault, observedDefault, StringComparison.Ordinal))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Resource's default Version changed while projecting conditional attributes.");
            }
        }
        return (new(RegistryJson.Parse(entityObject.ToJsonString()).RootElement, resourceUrl), externalReference,
            mappedDefaultProperties.FirstOrDefault()?.Target);
    }

    private static bool HasDefaultCondition(RegistryResourceDefinition definition) =>
        definition.Attributes.TryGetValue("isdefault", out var attribute) && attribute.IfValues.Count != 0;

    private static OpcUaReference[] MappedDefaultProperties(
        IReadOnlyList<OpcUaReference> references, ModelPropertyOwner owner) =>
        references.Where(reference => reference.NodeClass == NodeClass.Variable &&
            reference.BrowseName.Name is { } name && ModelAttributeName(name, owner) == "isdefault").ToArray();

    private async ValueTask VerifyMappedDefaultAsync(NodeId resource, RegistryResourceDefinition definition,
        ModelPropertyOwner owner, bool expected, NodeId? expectedProperty, CancellationToken cancellationToken)
    {
        var property = await FindMappedDefaultPropertyAsync(resource, definition, owner, cancellationToken)
            .ConfigureAwait(false);
        if (property is null || expectedProperty is not null && !Equals(property.Target, expectedProperty))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The mapped IsDefault Property changed while projecting the Version.");
        }
        var observed = await session.ReadJsonValueAsync(property.Target, cancellationToken).ConfigureAwait(false);
        if (observed.BuiltInType != BuiltInType.Boolean ||
            observed.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            observed.Value.GetBoolean() != expected)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The mapped IsDefault value changed while projecting the Version.");
        }
    }

    private async ValueTask<OpcUaReference?> FindMappedDefaultPropertyAsync(NodeId resource,
        RegistryResourceDefinition definition, ModelPropertyOwner owner, CancellationToken cancellationToken)
    {
        var references = await BrowseMappedReferencesAsync(resource, definition.Attributes, owner,
            definition.Singular + "id", selectedNames: ["isdefault"], excludeFileTypeProperties: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        ValidateMappedPropertyNames(references, definition.Attributes, owner, definition.Singular + "id",
            "Version", "isdefault");
        return MappedDefaultProperties(references, owner).FirstOrDefault();
    }

    private async ValueTask<string?> ReadMappedDefaultVersionIdAsync(NodeId logicalResource, string groupXid,
        string resourceCollection, string resourceId, RegistryResourceDefinition definition,
        CancellationToken cancellationToken)
    {
        var browsed = await BrowseAllCoreAsync(logicalResource, cancellationToken).ConfigureAwait(false);
        return await ReadMappedDefaultVersionIdAsync(browsed, groupXid, resourceCollection, resourceId, definition,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<string?> ReadMappedDefaultVersionIdAsync(IReadOnlyList<OpcUaReference> browsed,
        string groupXid, string resourceCollection, string resourceId, RegistryResourceDefinition definition,
        CancellationToken cancellationToken)
    {
        var identifierName = definition.Singular + "id";
        var version = await SelectMappedReferencesAsync(browsed, null, ModelPropertyOwner.LogicalResource,
            identifierName, ["versionid"], cancellationToken: cancellationToken).ConfigureAwait(false);
        ValidateMappedPropertyNames(version.Mapped, null, ModelPropertyOwner.LogicalResource,
            identifierName, "Logical Resource", "versionid");
        var versionProperties = await ReadPropertyValuesAsync(version.Mapped, ["VersionId"], cancellationToken)
            .ConfigureAwait(false);
        if (!versionProperties.TryGetValue("VersionId", out var defaultVersion))
        {
            return null;
        }
        if (defaultVersion.BuiltInType != BuiltInType.String ||
            defaultVersion.Value.ValueKind != JsonValueKind.String ||
            string.IsNullOrEmpty(defaultVersion.Value.GetString()))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The logical Resource VersionId is not a nonempty String.");
        }

        var identity = await SelectMappedReferencesAsync(browsed, null, ModelPropertyOwner.LogicalResource,
            identifierName, [identifierName, "xid"], cancellationToken: cancellationToken).ConfigureAwait(false);
        ValidateMappedPropertyNames(identity.Mapped, null, ModelPropertyOwner.LogicalResource,
            identifierName, "Logical Resource");
        var identityProperties = await ReadPropertyValuesAsync(identity.Mapped, ["Xid"],
            cancellationToken).ConfigureAwait(false);
        var resourceXid = GroupXidFromParent(groupXid, resourceCollection, resourceId, null);
        if (identityProperties.TryGetValue("Xid", out var xid) &&
            (xid.BuiltInType != BuiltInType.String || xid.Value.ValueKind != JsonValueKind.String ||
             xid.Value.GetString() != resourceXid))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The logical Resource Xid Property contradicts the selected AddressSpace path.");
        }
        return defaultVersion.Value.GetString();
    }

    private static void ValidateResourceUrlMapping(OpcUaResourceUrlMapping mapping, string value, string? versionId)
    {
        if (mapping.Kind is not (OpcUaResourceUrlKind.DomainDocument or OpcUaResourceUrlKind.ProviderLocator) ||
            mapping.ConflictResolution is not (OpcUaResourceUrlConflictResolution.Reject or
                OpcUaResourceUrlConflictResolution.UseResourceUrl or
                OpcUaResourceUrlConflictResolution.UseExternalReference) ||
            mapping.Kind == OpcUaResourceUrlKind.ProviderLocator &&
                (mapping.ConflictResolution == OpcUaResourceUrlConflictResolution.UseResourceUrl ||
                 mapping.RelativeBase is not null))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The caller's ResourceUrl mapping cannot select the declared document source.");
        }
        if (mapping.Kind != OpcUaResourceUrlKind.DomainDocument)
        {
            return;
        }
        if (versionId is null)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A domain-document ResourceUrl must identify a selected Version.");
        }
        if (!UriSyntax.IsReference(value, out var absolute, out var hasNonEmptyUserInfo))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The domain-document ResourceUrl is not a URI reference.");
        }
        if (hasNonEmptyUserInfo)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Embedded credentials are prohibited in document locators and their bases.");
        }
        if (mapping.RelativeBase is { } declaredBase &&
            (!declaredBase.IsAbsoluteUri || !declaredBase.IsWellFormedOriginalString()))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The declared ResourceUrl base must be an absolute URI.");
        }
        if (!absolute && mapping.RelativeBase is not { IsAbsoluteUri: true })
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A relative domain-document ResourceUrl requires a declared absolute base.");
        }
        if (mapping.RelativeBase is { IsAbsoluteUri: true } absoluteBase && absoluteBase.UserInfo.Length != 0)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "Embedded credentials are prohibited in document locators and their bases.");
        }

    }

    internal static bool ResourceProjectionsEqual(OpcUaResourceProjection before, OpcUaResourceProjection after) =>
        Equals(before.ResourceUrl, after.ResourceUrl) &&
        JsonNode.DeepEquals(JsonNode.Parse(before.Metadata.GetRawText()), JsonNode.Parse(after.Metadata.GetRawText()));

    /// <summary>Reads the logical Resource's typed origin claim, never a default Version's origin.</summary>
    public async ValueTask<OpcUaRegistryOriginValue> ReadOriginRegistryAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, NodeId originDataType,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        if (originDataType.IsNull)
        {
            throw new ArgumentException("The expected RegistryOriginDataType is required.", nameof(originDataType));
        }
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType, null, null,
            cancellationToken).ConfigureAwait(false);
        _ = await ReadResourceEntityAsync(resource.Selected, resource.Logical.Target, groupXid, resourceCollection,
            resourceId, null, cancellationToken).ConfigureAwait(false);
        var bindingSelections = new Dictionary<OpcUaReference, bool>();
        var references = (await BrowseAllAsync(resource.Selected.Target, cancellationToken).ConfigureAwait(false))
            .Where(reference => reference.NodeClass == NodeClass.Variable &&
                string.Equals(reference.BrowseName.Name, "OriginRegistry", StringComparison.Ordinal) &&
                !SelectBindingNameDomainProperty(resource.Selected.Target, ModelPropertyOwner.LogicalResource,
                    reference, "originregistry", bindingSelections, cancellationToken)).ToArray();
        var properties = (await FilterPropertyVariablesAsync(references, cancellationToken).ConfigureAwait(false))
            .ToArray();
        if (properties.Length != 1 || properties[0].NodeClass != NodeClass.Variable)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The logical Resource must expose one OriginRegistry Variable.");
        }
        var origin = await session.ReadRegistryOriginAsync(properties[0].Target, originDataType, cancellationToken)
            .ConfigureAwait(false);
        _ = origin.ValidateForm();
        return origin;
    }

    /// <summary>Reads the selected Resource or Version federation target without converting it to an xRegistry URL.</summary>
    public async ValueTask<ExpandedNodeId?> ReadExternalReferenceAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId = null,
        NodeId? resourceVersionsType = null, CancellationToken cancellationToken = default)
    {
        var snapshot = await ReadResourceWithExternalReferenceAsync(groupNode, groupXid, resourceCollection,
            resourceId, resourceType, versionId, resourceVersionsType, cancellationToken).ConfigureAwait(false);
        return snapshot.ExternalReference;
    }

    internal async ValueTask<(OpcUaResourceProjection Projection, ExpandedNodeId? ExternalReference)>
        ReadResourceWithExternalReferenceAsync(NodeId groupNode, string groupXid,
            string resourceCollection, string resourceId, NodeId resourceType, string? versionId,
            NodeId? resourceVersionsType, CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindSelectedResourceAsync(groupNode, resourceId, resourceType, resourceVersionsType,
            versionId, cancellationToken).ConfigureAwait(false);
        var projection = await CaptureResourceProjectionAsync(resource.Selected, resource.Logical.Target, groupXid,
            resourceCollection, resourceId, versionId, includeExternalReference: true, cancellationToken)
            .ConfigureAwait(false);
        return (projection.Projection, projection.ExternalReference);
    }

    /// <summary>Reads a federation target with its table indexes resolved to exact URI identity.</summary>
    public async ValueTask<OpcUaExternalNodeId?> ReadExternalNodeIdAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, string? versionId = null,
        NodeId? resourceVersionsType = null, CancellationToken cancellationToken = default)
    {
        var reference = await ReadExternalReferenceAsync(groupNode, groupXid, resourceCollection, resourceId,
            resourceType, versionId, resourceVersionsType, cancellationToken).ConfigureAwait(false);
        if (reference is not { } nodeId)
        {
            return null;
        }

        return await session.MapExternalNodeIdAsync(nodeId, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(OpcUaReference Logical, OpcUaReference Selected)> FindSelectedResourceAsync(
        NodeId groupNode, string resourceId,
        NodeId resourceType, NodeId? resourceVersionsType, string? versionId,
        CancellationToken cancellationToken)
    {
        var logicalResource = await FindTypedChildAsync(groupNode, resourceId, resourceType, cancellationToken)
            .ConfigureAwait(false);
        if (versionId is null)
        {
            return (logicalResource, logicalResource);
        }
        var versionsType = resourceVersionsType is { IsNull: false } type
            ? type
            : throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The ResourceVersionsType NodeId is required to resolve an exact Version.");
        var versions = await FindVersionsContainerAsync(logicalResource.Target, versionsType, cancellationToken)
            .ConfigureAwait(false);
        var selected = await FindTypedChildAsync(versions.Target, versionId, resourceType, cancellationToken)
            .ConfigureAwait(false);
        CheckVersionType(logicalResource, selected);
        return (logicalResource, selected);
    }

    private static void CheckVersionType(OpcUaReference logicalResource, OpcUaReference version)
    {
        if (logicalResource.TypeDefinition != version.TypeDefinition ||
            logicalResource.BrowseName.NamespaceIndex != version.BrowseName.NamespaceIndex)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The exact Version and its logical Resource must share a concrete ResourceType and identifier namespace.");
        }
    }

    private async ValueTask<OpcUaReference> FindVersionsContainerAsync(NodeId logicalResource,
        NodeId resourceVersionsType, CancellationToken cancellationToken)
    {
        var references = await BrowseAllAsync(logicalResource, cancellationToken).ConfigureAwait(false);
        return await FindVersionsContainerAsync(references, resourceVersionsType, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<OpcUaReference> FindVersionsContainerAsync(IReadOnlyList<OpcUaReference> references,
        NodeId resourceVersionsType, CancellationToken cancellationToken)
    {
        var candidates = references
            .Where(reference => reference.NodeClass == NodeClass.Object &&
                reference.ReferenceType == ReferenceTypeIds.HasComponent &&
                string.Equals(reference.BrowseName.Name, "Versions", StringComparison.Ordinal))
            .ToArray();
        var versions = Unique(candidates, "Versions");
        if (versions.TypeDefinition is not { } actualType ||
            !await session.IsTypeOrSubtypeAsync(actualType, resourceVersionsType, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new FederationException(FederationErrorCode.NotFound,
                "The logical Resource has no ResourceVersionsType component named Versions.");
        }
        await RequireConcreteTypeAsync(actualType, cancellationToken).ConfigureAwait(false);
        return versions;
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> FindGroupsAsync(NodeId registryRoot,
        string groupCollection, NodeId groupType, NodeId groupCollectionType, CancellationToken cancellationToken)
    {
        if (groupCollectionType.IsNull)
        {
            throw new ArgumentException("GroupCollectionType NodeId must be non-null.",
                nameof(groupCollectionType));
        }
        var folder = await FindCollectionAsync(registryRoot, groupCollection, groupCollectionType, cancellationToken)
            .ConfigureAwait(false);
        return await SelectEntriesAsync(folder.Children, groupType, cancellationToken, groupCollectionType.NamespaceIndex)
            .ConfigureAwait(false);
    }

    /// <summary>Resolves a ResourceCollectionType folder by its exact model key rather than its BrowseName.</summary>
    public async ValueTask<NodeId> ResolveResourceCollectionNodeAsync(NodeId groupNode, string groupXid,
        string resourceCollection, NodeId resourceCollectionType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        if (resourceCollectionType.IsNull)
        {
            throw new ArgumentException("ResourceCollectionType NodeId must be non-null.", nameof(resourceCollectionType));
        }
        return (await FindCollectionAsync(groupNode, resourceCollection, resourceCollectionType, cancellationToken)
            .ConfigureAwait(false)).Node;
    }

    private async ValueTask<(NodeId Node, IReadOnlyList<OpcUaReference> Children)> FindCollectionAsync(
        NodeId owner, string collection, NodeId collectionType, CancellationToken cancellationToken)
    {
        var budget = new BrowseBudget(maxReferences, maxBrowsePages);
        var candidates = await BrowseAllCoreAsync(owner, cancellationToken, budget).ConfigureAwait(false);
        var namespaces = await session.ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        var collections = new List<OpcUaReference>();
        IReadOnlyList<OpcUaReference>? collectionChildren = null;
        var declared = collectionReference?.Invoke(owner, collection);
        if (declared is { } relation && relation != ReferenceTypeIds.Organizes &&
            (relation.IsNull || !await session.IsReferenceTypeOrSubtypeAsync(relation,
                ReferenceTypeIds.HierarchicalReferences, cancellationToken).ConfigureAwait(false)))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "A domain collection ReferenceType must be hierarchical.");
        }
        foreach (var candidate in candidates.Where(reference => reference.NodeClass == NodeClass.Object))
        {
            if (candidate.ReferenceType != ReferenceTypeIds.Organizes &&
                (declared is null || candidate.ReferenceType != declared)) { continue; }
            if (candidate.TypeDefinition is not { } actualType ||
                !await session.IsTypeOrSubtypeAsync(actualType, collectionType, cancellationToken)
                    .ConfigureAwait(false))
            {
                continue;
            }
            if (string.IsNullOrEmpty(candidate.BrowseName.Name) || candidate.BrowseName.NamespaceIndex == 0 ||
                string.IsNullOrEmpty(namespaces.GetString(candidate.BrowseName.NamespaceIndex)))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The collection folder requires a qualified BrowseName in the Session NamespaceArray.");
            }
            var children = await BrowseAllCoreAsync(candidate.Target, cancellationToken, budget)
                .ConfigureAwait(false);
            var matchingProperties = children.Where(reference => reference.NodeClass == NodeClass.Variable &&
                reference.BrowseName.Name == "CollectionName" &&
                reference.BrowseName.NamespaceIndex == collectionType.NamespaceIndex).ToArray();
            var mapped = await FilterPropertyVariablesAsync(matchingProperties, cancellationToken)
                .ConfigureAwait(false);
            var properties = await ReadPropertyValuesAsync(mapped, ["CollectionName"], cancellationToken)
                .ConfigureAwait(false);
            if (!TryReadUaString(properties, "CollectionName", out var name) || string.IsNullOrEmpty(name))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "A collection folder must have a non-empty String CollectionName.");
            }
            if (string.Equals(name, collection, StringComparison.Ordinal))
            {
                collections.Add(candidate);
                collectionChildren = children;
            }
        }
        return (Unique(collections, $"Collection '{collection}'").Target, collectionChildren!);
    }

    private async ValueTask<JsonElement> ReadGroupEntityAsync(OpcUaReference group, string groupCollection,
        string groupId, CancellationToken cancellationToken)
    {
        var definition = RequireGroupDefinition(groupCollection);
        var expectedXid = GroupXid(groupCollection, groupId);
        var selection = await BrowseEntityReferencesAsync(group.Target, definition.Attributes,
            ModelPropertyOwner.Group, definition.Singular + "id",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var references = selection.Mapped;
        ValidateMappedPropertyNames(references, definition.Attributes, ModelPropertyOwner.Group,
            definition.Singular + "id", "Group");
        var properties = await ReadPropertyValuesAsync(references,
            ["Xid", "Epoch", "CreatedAt", "ModifiedAt", "Name", "Description", "Documentation"],
            cancellationToken).ConfigureAwait(false);
        var entity = JsonNode.Parse(BuildEntityProperties(properties, definition.Singular + "id",
            groupId, expectedXid,
            ["Name", "Description", "Documentation"]).GetRawText())!.AsObject();
        await AddModelledPropertiesAsync(group.Target, selection, entity,
            definition.Attributes, ModelPropertyOwner.Group, "Group", cancellationToken)
            .ConfigureAwait(false);
        return RegistryJson.Parse(entity.ToJsonString()).RootElement;
    }

    private static string GroupXid(string groupCollection, string groupId) =>
        "/" + groupCollection + "/" + Uri.EscapeDataString(groupId);

    private static string GroupXidFromParent(string groupXid, string resourceCollection,
        string resourceId, string? versionId)
    {
        var resourceXid = groupXid.TrimEnd('/') + "/" + resourceCollection + "/" +
            Uri.EscapeDataString(resourceId);
        return versionId is null
            ? resourceXid
            : resourceXid + "/versions/" + Uri.EscapeDataString(versionId);
    }

    private static bool TryReadUaString(Dictionary<string, OpcUaJsonValue> properties,
        string property, out string value)
    {
        if (properties.TryGetValue(property, out var typed) &&
            typed.BuiltInType == BuiltInType.String &&
            typed.Value.ValueKind == JsonValueKind.String &&
            typed.Value.GetString() is { } text)
        {
            value = text;
            return true;
        }
        value = string.Empty;
        return false;
    }

    /// <summary>Reads one exact String Property or Variable component of the selected Registry.</summary>
    public async ValueTask<string> ReadStringComponentAsync(NodeId parent, string browseName,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var child = await ChildAsync(parent, browseName, NodeClass.Variable, cancellationToken).ConfigureAwait(false);
        return await session.ReadStringAsync(child, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<string> ReadStringPropertyAsync(NodeId parent, string browseName,
        CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        var child = await PropertyAsync(parent, browseName, cancellationToken).ConfigureAwait(false);
        return await session.ReadStringAsync(child, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one exact Variable component as its JSON scalar value.</summary>
    public async ValueTask<JsonElement> ReadJsonValueComponentAsync(NodeId parent, string browseName,
        CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var child = await ChildAsync(parent, browseName, NodeClass.Variable, cancellationToken).ConfigureAwait(false);
        return (await session.ReadJsonValueAsync(child, cancellationToken).ConfigureAwait(false)).Value;
    }

    /// <summary>Reads the String Property Variables in an entity's model-typed Labels object.</summary>
    public async ValueTask<JsonElement> ReadAttributesAsync(NodeId entity, NodeId attributesType,
        CancellationToken cancellationToken = default) =>
        await ReadOptionalLabelsAsync(entity, attributesType, cancellationToken).ConfigureAwait(false)
        ?? RegistryJson.Parse("{}").RootElement;

    internal ValueTask<JsonElement?> ReadOptionalLabelsAsync(NodeId entity, NodeId attributesType,
        CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        return ReadAttributeContainerAsync(entity, "Labels", attributesType, cancellationToken);
    }

    /// <summary>Reads string-valued Resource Meta label Properties from its model-typed <c>MetaLabels</c> Object.</summary>
    public async ValueTask<JsonElement> ReadResourceMetaAttributesAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, NodeId attributesType,
        CancellationToken cancellationToken = default) =>
        await ReadOptionalMetaLabelsAsync(groupNode, groupXid, resourceCollection, resourceId, resourceType,
            attributesType, cancellationToken).ConfigureAwait(false) ?? RegistryJson.Parse("{}").RootElement;

    internal async ValueTask<JsonElement?> ReadOptionalMetaLabelsAsync(NodeId groupNode, string groupXid,
        string resourceCollection, string resourceId, NodeId resourceType, NodeId attributesType,
        CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        _ = RequireResourceDefinition(groupXid, resourceCollection);
        _ = new FederationReadRequest(FederationOperation.Entity, groupXid);
        var resource = await FindTypedChildAsync(groupNode, resourceId, resourceType, cancellationToken)
            .ConfigureAwait(false);
        return await ReadAttributeContainerAsync(resource.Target, "MetaLabels", attributesType, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<JsonElement?> ReadAttributeContainerAsync(NodeId entity, string containerName,
        NodeId attributesType, CancellationToken cancellationToken)
    {
        var owner = containerName == "MetaLabels" ? ModelPropertyOwner.ResourceMeta : ModelPropertyOwner.Version;
        var references = await BrowseMappedReferencesAsync(entity, null, owner, string.Empty, selectedNames: ["labels"],
            cancellationToken: cancellationToken).ConfigureAwait(false);
        ValidateMappedPropertyNames(references, null, owner, string.Empty, containerName, "labels");
        var candidates = references.Where(reference => reference.NodeClass == NodeClass.Object &&
            string.Equals(reference.BrowseName.Name, containerName, StringComparison.Ordinal)).ToArray();
        var labels = new List<OpcUaReference>();
        foreach (var reference in candidates)
        {
            if (reference.TypeDefinition is { } actualType &&
                await session.IsTypeOrSubtypeAsync(actualType, attributesType, cancellationToken).ConfigureAwait(false))
            {
                labels.Add(reference);
            }
        }

        if (labels.Count == 0)
        {
            if (candidates.Length != 0)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The {containerName} component is not an AttributesType Object.");
            }
            return null;
        }
        var container = Unique(labels, containerName);
        var attributes = await BrowseMappedReferencesAsync(container.Target, cancellationToken).ConfigureAwait(false);
        var variables = attributes.Where(reference => reference.NodeClass == NodeClass.Variable).ToArray();
        var properties = new Dictionary<string, List<OpcUaReference>>(StringComparer.Ordinal);
        foreach (var variable in variables)
        {
            var name = variable.BrowseName.Name!;
            if (variable.BrowseName.NamespaceIndex != 1 || !OpcUaLabelKey.IsValid(name))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"A {containerName} Property has an invalid BrowseName.");
            }
            if (!properties.TryGetValue(name, out var matches))
            {
                matches = [];
                properties.Add(name, matches);
            }
            matches.Add(variable);
        }
        var result = new JsonObject();
        foreach (var pair in properties)
        {
            var value = await session.ReadStringAsync(Unique(pair.Value, pair.Key).Target, cancellationToken)
                .ConfigureAwait(false);
            result[pair.Key] = JsonValue.Create(value);
        }
        return RegistryJson.Parse(result.ToJsonString()).RootElement;
    }

    /// <summary>Resolves one named Object component and verifies its FileType.</summary>
    public async ValueTask<NodeId> FindFileComponentAsync(NodeId parent, string browseName,
        NodeId fileType, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        var references = await BrowseAllAsync(parent, cancellationToken).ConfigureAwait(false);
        var matches = new List<OpcUaReference>();
        foreach (var reference in references.Where(reference => reference.BrowseName.Name == browseName))
        {
            if (reference.NodeClass == NodeClass.Object && reference.TypeDefinition is { } actualType &&
                await session.IsTypeOrSubtypeAsync(actualType, fileType, cancellationToken).ConfigureAwait(false))
            {
                matches.Add(reference);
            }
        }
        return Unique(matches, browseName).Target;
    }

    /// <summary>Reads the NamespaceFile of a caller-selected NamespaceMetadata Object.</summary>
    /// <remarks>Refresh is opt-in. An absent ExportNamespace Method leaves the existing file unchanged.
    /// A denied or failed Call is not treated as an absent Method. This is not a Registry export.</remarks>
    public async ValueTask<OpcUaNamespaceFile> ReadNamespaceFileAsync(NodeId namespaceMetadata,
        bool refresh = false, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        cancellationToken.ThrowIfCancellationRequested();
        var identity = session.SessionIdentity;
        var references = await BrowseAllAsync(namespaceMetadata, cancellationToken).ConfigureAwait(false);
        var components = new List<OpcUaReference>();
        foreach (var reference in references)
        {
            if (reference.BrowseName.NamespaceIndex == 0 && reference.BrowseName.Name == BrowseNames.NamespaceFile &&
                reference.ReferenceType is { } relation &&
                (relation == ReferenceTypeIds.HasComponent || await session.IsReferenceTypeOrSubtypeAsync(
                    relation, ReferenceTypeIds.HasComponent, cancellationToken).ConfigureAwait(false)))
            {
                components.Add(reference);
            }
        }
        RequireFileSession(identity);
        var file = Unique(components, BrowseNames.NamespaceFile);
        if (file.NodeClass != NodeClass.Object || file.TypeDefinition is not { } type ||
            !await session.IsTypeOrSubtypeAsync(type, ObjectTypeIds.AddressSpaceFileType, cancellationToken).ConfigureAwait(false))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "NamespaceFile must be an AddressSpaceFileType Object.");
        }
        RequireFileSession(identity);
        cancellationToken.ThrowIfCancellationRequested();
        var refreshed = refresh && await session.TryExportNamespaceAsync(file.Target, cancellationToken).ConfigureAwait(false);
        RequireFileSession(identity);
        return new(await ReadFileAsync(file.Target, cancellationToken).ConfigureAwait(false), refreshed);
    }

    /// <summary>Reads the authoritative <c>Capabilities</c> JSON document through its FileType Object.</summary>
    public ValueTask<System.Text.Json.JsonDocument> ReadCapabilitiesAsync(NodeId root,
        CancellationToken cancellationToken = default) => ReadJsonAsync(root, "Capabilities", cancellationToken);

    /// <summary>Reads an enabled standard field from a canonical snapshot when represented, otherwise
    /// reads the authoritative FileType. Extension fields always use the raw file.</summary>
    /// <remarks>Supply the registered companion DataType and a trusted codec for this Session.
    /// The codec must preserve field presence and native values, returning null for unsupported encodings.
    /// CapabilitiesInfo is never consulted. Separate calls are not a revision-matched pair.</remarks>
    public async ValueTask<OpcUaCapabilityObservation> ReadCapabilityAsync(NodeId root, string name,
        NodeId snapshotDataType, Func<ExtensionObject, RegistryJson?> decode,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(decode);
        EnsureSpecVersionValidated();
        cancellationToken.ThrowIfCancellationRequested();
        var identity = session.SessionIdentity;
        if (!snapshotDataType.IsNull && FederationCapabilities.IsStandardField(name))
        {
            var namespaces = await session.ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
            RequireFileSession(identity);
            var ns = namespaces.GetIndex("http://opcfoundation.org/UA/xRegistry/");
            if (ns <= 0 || snapshotDataType.NamespaceIndex != ns)
            {
                throw new ArgumentException("Use the Session's xRegistry CapabilitiesSnapshotDataType.", nameof(snapshotDataType));
            }
            var matches = (await BrowseAllCoreAsync(root, cancellationToken).ConfigureAwait(false))
                .Where(child => child.BrowseName == new QualifiedName("CapabilitiesSnapshot", (ushort)ns) &&
                    child.NodeClass == NodeClass.Variable).ToArray();
            var properties = await FilterPropertyVariablesAsync(matches, cancellationToken).ConfigureAwait(false);
            RequireFileSession(identity);
            if (properties.Count != 0)
            {
                var node = Unique(properties, "CapabilitiesSnapshot").Target;
                var snapshot = await session.ReadCapabilitiesSnapshotAsync(node, snapshotDataType, cancellationToken)
                    .ConfigureAwait(false);
                RequireFileSession(identity);
                cancellationToken.ThrowIfCancellationRequested();
                if (snapshot is { } encoded && decode(encoded) is { } decoded)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RequireFileSession(identity);
                    var fields = ParseMappedJsonObject(decoded.RootElement.GetRawText(), "CapabilitiesSnapshot");
                    if (fields.TryGetProperty(name, out var value))
                    {
                        var valid = name switch
                        {
                            "pagination" or "shortself" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                            "available" or "compatibilities" or "events" => value.ValueKind == JsonValueKind.Object,
                            _ => value.ValueKind == JsonValueKind.Array &&
                                value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                        };
                        if (!valid)
                        {
                            throw new FederationException(FederationErrorCode.InvalidPackage,
                                "The typed capability has the wrong value kind.");
                        }
                        return new(true, value);
                    }
                }
            }
        }
        RequireFileSession(identity);
        using var document = await ReadCapabilitiesAsync(root, cancellationToken).ConfigureAwait(false);
        RequireFileSession(identity);
        var raw = ParseMappedJsonObject(document.RootElement.GetRawText(), "Capabilities FileType");
        return new(false, raw.TryGetProperty(name, out var member) ? member : null);
    }

    /// <summary>Reads offered capabilities from an explicitly mapped domain String Property or Capabilities member.</summary>
    /// <remarks>The mapping names a JSON object. The enabled Capabilities document is never used as a fallback.</remarks>
    public async ValueTask<JsonElement> ReadCapabilitiesOfferedAsync(NodeId root, string name,
        bool fromCapabilitiesFile = false, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        EnsureSpecVersionValidated();
        cancellationToken.ThrowIfCancellationRequested();
        if (!fromCapabilitiesFile)
        {
            return await ReadMappedJsonPropertyAsync(root, name, "offered Capabilities", cancellationToken)
                .ConfigureAwait(false);
        }

        using var document = await ReadCapabilitiesAsync(root, cancellationToken).ConfigureAwait(false);
        var capabilities = ParseMappedJsonObject(document.RootElement.GetRawText(), "Capabilities FileType");
        if (!capabilities.TryGetProperty(name, out var offered))
        {
            throw new FederationException(FederationErrorCode.NotFound,
                "The Capabilities file does not contain the mapped offered Capabilities member.");
        }
        if (offered.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The mapped offered Capabilities member must contain a JSON object.");
        }
        return offered;
    }

    /// <summary>Reads the <c>Model</c> JSON document through its FileType Object.</summary>
    public ValueTask<System.Text.Json.JsonDocument> ReadModelAsync(NodeId root,
        CancellationToken cancellationToken = default) => ReadJsonAsync(root, "Model", cancellationToken);

    /// <summary>Reads the explicitly mapped domain Property for the authored ModelSource.</summary>
    /// <remarks>An unset source is represented by <c>{}</c> in that Property. The effective Model file is not a fallback.</remarks>
    public async ValueTask<JsonElement> ReadModelSourceAsync(NodeId root, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        cancellationToken.ThrowIfCancellationRequested();
        return await ReadMappedJsonPropertyAsync(root, RequireModelSourceMapping(), "ModelSource", cancellationToken)
            .ConfigureAwait(false);
    }

    internal string RequireModelSourceMapping() => modelSourceProperty ??
        throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The OPC UA Registry has no configured ModelSource Property mapping.");

    internal ValueTask<NodeId> ResolveModelSourcePropertyAsync(NodeId root, string browseName,
        CancellationToken cancellationToken) => PropertyAsync(root, browseName, cancellationToken);

    internal void ValidateModelSourceReplacement(string modelSource) =>
        _ = ParseMappedJsonObject(modelSource, "ModelSource");

    private async ValueTask<JsonElement> ReadMappedJsonPropertyAsync(NodeId root, string browseName, string documentName,
        CancellationToken cancellationToken)
    {
        var property = await PropertyAsync(root, browseName, cancellationToken).ConfigureAwait(false);
        var text = await session.ReadStringAsync(property, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return ParseMappedJsonObject(text, documentName);
    }

    private JsonElement ParseMappedJsonObject(string text, string documentName)
    {
        JsonElement document;
        try
        {
            document = RegistryJson.Parse(text, new RegistryJsonLimits { MaxBytes = maxBytes }).RootElement;
        }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage;
            throw new FederationException(code, $"The {documentName} mapping does not contain valid bounded JSON.",
                exception.Diagnostic.Code, exception);
        }
        if (document.ValueKind != JsonValueKind.Object)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"The {documentName} mapping must contain a JSON object.");
        }
        return document;
    }

    /// <summary>Reads and compiles the Registry Model used to validate xRegistry collection names and behavior.</summary>
    public async ValueTask<RegistryModel> ReadModelDefinitionAsync(NodeId root,
        RegistryModelCompilationOptions? options = null, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        using var document = await ReadModelAsync(root, cancellationToken).ConfigureAwait(false);
        return CompileModelDefinition(root, document.RootElement, options, cancellationToken);
    }

    internal RegistryModel CompileModelDefinition(NodeId root, JsonElement document,
        RegistryModelCompilationOptions? options = null, CancellationToken cancellationToken = default)
    {
        EnsureSpecVersionValidated();
        registryModel = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = resolvedModelSource?.Invoke(root);
            if (source is not null && options is not null) { options = options with { Resolver = null }; }
            var compiled = RegistryModel.CompileWithCancellation(
                RegistryJson.FromElement(source?.RootElement ?? document, options?.JsonLimits), options, cancellationToken);
            if (source is not null)
            {
                var budget = new FederationReadBudget();
                var matches = FederationJson.EqualBounded(document, compiled.EffectiveModel.RootElement, budget, cancellationToken);
                options?.ChargeWork?.Invoke(budget.Work);
                if (!matches)
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The supplied resolved source does not describe the selected Registry Model.");
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            registryModel = compiled;
            return registryModel;
        }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage;
            throw new FederationException(code,
                "The Registry Model is invalid or could not be resolved.",
                $"{exception.Diagnostic.Code} at {exception.Diagnostic.Path}", exception);
        }
    }

    private async ValueTask<System.Text.Json.JsonDocument> ReadJsonAsync(NodeId root, string name,
        CancellationToken cancellationToken)
    {
        EnsureSpecVersionValidated();
        var file = await FindFileComponentAsync(root, name, s_fileType, cancellationToken).ConfigureAwait(false);
        var bytes = await ReadFileAsync(file, cancellationToken).ConfigureAwait(false);
        try
        {
            return System.Text.Json.JsonDocument.Parse(bytes);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                $"The {name} file is not a JSON document.", innerException: ex);
        }
    }

    private async ValueTask<NodeId> ChildAsync(NodeId root, string name, NodeClass nodeClass,
        CancellationToken cancellationToken)
    {
        var matches = (await BrowseAllCoreAsync(root, cancellationToken).ConfigureAwait(false))
            .Where(reference => reference.BrowseName.Name == name && reference.NodeClass == nodeClass).ToArray();
        return Unique(matches, name).Target;
    }

    private async ValueTask<NodeId> PropertyAsync(NodeId root, string name, CancellationToken cancellationToken)
    {
        var references = (await BrowseAllCoreAsync(root, cancellationToken).ConfigureAwait(false))
            .Where(reference => reference.NodeClass == NodeClass.Variable &&
                string.Equals(reference.BrowseName.Name, name, StringComparison.Ordinal)).ToArray();
        var matches = await FilterPropertyVariablesAsync(references, cancellationToken).ConfigureAwait(false);
        return Unique(matches, name).Target;
    }

    private async ValueTask<Dictionary<string, OpcUaJsonValue>> ReadPropertyValuesAsync(
        IReadOnlyList<OpcUaReference> references, IReadOnlyCollection<string> propertyNames,
        CancellationToken cancellationToken)
    {
        var groups = references.Where(reference =>
                reference.NodeClass == NodeClass.Variable && reference.BrowseName.Name is { } name &&
                propertyNames.Contains(name, StringComparer.Ordinal))
            .GroupBy(reference => reference.BrowseName.Name!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var values = new Dictionary<string, OpcUaJsonValue>(StringComparer.Ordinal);
        foreach (var pair in groups)
        {
            values.Add(pair.Key, await session.ReadJsonValueAsync(
                Unique(pair.Value, pair.Key).Target, cancellationToken).ConfigureAwait(false));
        }
        return values;
    }

    private async ValueTask AddModelledPropertiesAsync(NodeId entityNode, MappedReferenceSelection selection,
        JsonObject entity,
        IReadOnlyDictionary<string, RegistryAttributeDefinition> declarations, ModelPropertyOwner owner,
        string entityName, CancellationToken cancellationToken)
    {
        var definitions = declarations
            .Where(static entry => !entry.Value.IsSystemDefined || entry.Value.IfValues.Count != 0)
            .ToDictionary(static entry => entry.Key, static entry => entry.Value, StringComparer.Ordinal);
        if (owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version &&
            declarations.TryGetValue("isdefault", out var isDefault) &&
            MappedDefaultProperties(selection.Mapped, owner).Length != 0)
        {
            definitions.TryAdd("isdefault", isDefault);
        }
        var mayReadAncestry = owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version &&
            declarations.ContainsKey("ancestorid");
        if (mayReadAncestry && selection.Mapped.Any(reference =>
                reference.NodeClass == NodeClass.Variable && reference.BrowseName.Name is { } name &&
                ModelAttributeName(name, owner) == "ancestorid"))
        {
            definitions.TryAdd("ancestorid", declarations["ancestorid"]);
        }
        if (definitions.Count == 0)
        {
            return;
        }

        string? AttributeName(OpcUaReference reference)
        {
            if (reference.NodeClass != NodeClass.Variable || string.IsNullOrEmpty(reference.BrowseName.Name) ||
                selection.ExcludeFileTypeProperties && IsFileTypeProperty(reference))
            {
                return null;
            }
            return ModelAttributeName(reference.BrowseName.Name, owner);
        }

        var classified = selection.Candidates.ToHashSet();
        var mapped = selection.Mapped.Select(reference => (Reference: reference, Name: AttributeName(reference)))
            .Where(static entry => entry.Name is not null)
            .ToLookup(static entry => entry.Name!, static entry => entry.Reference, StringComparer.Ordinal);
        var deferred = selection.Browsed.Where(reference => !classified.Contains(reference))
            .Select(reference => (Reference: reference, Name: AttributeName(reference)))
            .Where(static entry => entry.Name is not null)
            .ToLookup(static entry => entry.Name!, static entry => entry.Reference, StringComparer.Ordinal);
        var values = new JsonObject();
        var limits = new RegistryJsonLimits();
        var work = 0;

        bool IsSelectedDomainReference(OpcUaReference reference, string name) =>
            !IsBindingProperty(reference, owner) ||
            SelectBindingNameDomainProperty(entityNode, owner, reference, name, selection.BindingDomainSelections,
                cancellationToken);

        void CheckDepth(int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > limits.MaxDepth)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    $"The {entityName} conditional attribute depth exceeds the validation budget.");
            }
        }

        async ValueTask<JsonElement> RuntimeValue(RegistryAttributeDefinition definition, int depth)
        {
            CheckDepth(depth);
            if (++work > limits.MaxNodes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    $"The {entityName} conditional attributes exceed the validation budget.");
            }
            if (definition.Name == "*")
            {
                return default;
            }
            JsonNode? existing = null;
            var hasSystemValue = definition.IsSystemDefined &&
                entity.TryGetPropertyValue(definition.Name, out existing) && existing is not null;
            if (hasSystemValue && definition.Name != "isdefault")
            {
                values[definition.Name] = existing!.DeepClone();
                return RegistryJson.Parse(existing.ToJsonString()).RootElement;
            }

            var matches = mapped[definition.Name]
                .Where(reference => IsSelectedDomainReference(reference, definition.Name)).ToList();
            var uncheckedReferences = deferred[definition.Name]
                .Where(reference => IsSelectedDomainReference(reference, definition.Name)).ToArray();
            if (uncheckedReferences.Length != 0)
            {
                matches.AddRange(await FilterPropertyVariablesAsync(uncheckedReferences, cancellationToken,
                    selection.Classification).ConfigureAwait(false));
            }
            if (matches.Count == 0)
            {
                if (hasSystemValue)
                {
                    values[definition.Name] = existing!.DeepClone();
                    return RegistryJson.Parse(existing.ToJsonString()).RootElement;
                }
                if (definition.IsSystemDefined && definition.Name == "isdefault")
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The selected mapping does not establish whether the Version is the default.");
                }
                return definition.DefaultValue;
            }
            var property = matches[0];
            var conflict = matches.FirstOrDefault(reference => !Equals(reference.Target, property.Target));
            if (conflict is not null)
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    $"The {entityName} has multiple Properties for model attribute '{definition.Name}': " +
                    $"'{property.BrowseName.Name}' and '{conflict.BrowseName.Name}'.");
            }
            var value = await session.ReadJsonValueAsync(property.Target, cancellationToken).ConfigureAwait(false);
            if (definition.IsSystemDefined && definition.Type == RegistryValueType.Boolean &&
                (value.BuiltInType != BuiltInType.Boolean ||
                 value.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The {entityName} Property '{property.BrowseName.Name}' is not a Boolean.");
            }
            if (value.BuiltInType == BuiltInType.ExtensionObject && string.IsNullOrEmpty(value.DataTypeName))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The {entityName} Property '{property.BrowseName.Name}' has no resolved OPC UA DataType.");
            }
            var bounded = RegistryJson.FromElement(value.Value, limits).RootElement;
            if (owner == ModelPropertyOwner.LogicalResource && definition.Name == "isdefault" &&
                bounded.ValueKind == JsonValueKind.False)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The logical Resource's delegated Version cannot be non-default.");
            }
            if (hasSystemValue && definition.Name == "isdefault" &&
                bounded.GetBoolean() != existing!.GetValue<bool>())
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Version's IsDefault Property contradicts the selected default Version.");
            }
            values.Add(definition.Name, NormalizeModelValue(bounded, definition, cancellationToken));
            return bounded.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
                ? definition.DefaultValue
                : bounded;
        }

        RegistryMetadataValidationResult validated;
        try
        {
            var active = await RegistryConditionalAttributes.ResolveAsync(definitions, RuntimeValue, "",
                (_, depth) => CheckDepth(depth), cancellationToken).ConfigureAwait(false);
            if (active.TryGetValue("*", out var wildcard))
            {
                var selected = new Dictionary<string, OpcUaReference>(StringComparer.Ordinal);
                foreach (var reference in selection.Browsed)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = AttributeName(reference);
                    var bindingProperty = IsBindingProperty(reference, owner);
                    if (name is null ||
                        FixedAttributeName(reference, owner, selection.IdentifierName, resourceUrlAsDocument: false)
                            is not null ||
                        active.ContainsKey(name) || entity.ContainsKey(name) ||
                        declarations.TryGetValue(name, out var declared) && declared.IsSystemDefined ||
                        !bindingProperty && selection.AdditionalPropertyNames?.Contains(
                            reference.BrowseName.Name!, StringComparer.Ordinal) == true)
                    {
                        continue;
                    }

                    if (bindingProperty && !IsSelectedDomainReference(reference, name))
                    {
                        continue;
                    }
                    var context = PropertyMappingContext(entityNode, owner, reference, name);
                    var useProperty = wildcardPropertyMapping?.Invoke(context);
                    if (useProperty is false || useProperty is null && !RegistryNames.IsAttribute(name))
                    {
                        continue;
                    }
                    var properties = await FilterPropertyVariablesAsync(
                        [reference], cancellationToken, selection.Classification).ConfigureAwait(false);
                    if (properties.Count == 0)
                    {
                        continue;
                    }
                    if (useProperty is null)
                    {
                        throw new FederationException(FederationErrorCode.UnsupportedOperation,
                            $"The {entityName} has a wildcard Property candidate without a domain mapping.");
                    }
                    if (!RegistryNames.IsAttribute(name))
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            $"The {entityName} Property '{reference.BrowseName.Name}' maps to an invalid attribute name.");
                    }
                    if (selected.TryGetValue(name, out var previous) && !Equals(previous.Target, reference.Target))
                    {
                        throw new FederationException(FederationErrorCode.Ambiguous,
                            $"The {entityName} has multiple Properties for model attribute '{name}': " +
                            $"'{previous.BrowseName.Name}' and '{reference.BrowseName.Name}'.");
                    }
                    selected[name] = reference;
                }

                foreach (var pair in selected)
                {
                    if (++work > limits.MaxNodes)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded,
                            $"The {entityName} wildcard attributes exceed the validation budget.");
                    }
                    var value = await session.ReadJsonValueAsync(pair.Value.Target, cancellationToken)
                        .ConfigureAwait(false);
                    if (value.BuiltInType == BuiltInType.ExtensionObject && string.IsNullOrEmpty(value.DataTypeName))
                    {
                        throw new FederationException(FederationErrorCode.InvalidPackage,
                            $"The {entityName} Property '{pair.Value.BrowseName.Name}' has no resolved OPC UA DataType.");
                    }
                    var bounded = RegistryJson.FromElement(value.Value, limits).RootElement;
                    values.Add(pair.Key, NormalizeModelValue(bounded, wildcard, cancellationToken));
                }
            }
            validated = RegistryMetadataValidator.Validate(
                RegistryJson.Parse(values.ToJsonString(), limits),
                definitions,
                new RegistryMetadataValidationOptions
                {
                    Mode = RegistryMetadataMode.CompleteEntity,
                    Model = registryModel,
                    Limits = limits
                },
                cancellationToken);
        }
        catch (RegistryException exception)
        {
            var code = exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal)
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage;
            throw new FederationException(code,
                $"The {entityName} contains a Property that does not conform to the xRegistry Model.",
                $"{exception.Diagnostic.Code} at {exception.Diagnostic.Path}", exception);
        }

        foreach (var property in validated.Metadata.RootElement.EnumerateObject())
        {
            entity[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
    }

    private static void ValidateMappedPropertyNames(IReadOnlyList<OpcUaReference> references,
        IReadOnlyDictionary<string, RegistryAttributeDefinition>? declarations, ModelPropertyOwner owner,
        string identifierName, string entityName, string? selectedName = null, bool resourceUrlAsDocument = false)
    {
        var fixedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            if (FixedAttributeName(reference, owner, identifierName, resourceUrlAsDocument) is { } fixedName)
            {
                fixedNames.Add(fixedName);
            }
        }

        var mapped = new Dictionary<string, OpcUaReference>(StringComparer.Ordinal);
        foreach (var reference in references)
        {
            var name = FixedAttributeName(reference, owner, identifierName, resourceUrlAsDocument);
            if (name is null && reference.NodeClass == NodeClass.Variable &&
                reference.BrowseName.Name is { Length: > 0 } browseName &&
                !IsBindingProperty(reference, owner) &&
                !(browseName == "ResourceUrl" &&
                  owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version))
            {
                var candidate = ModelAttributeName(browseName, owner);
                if (owner != ModelPropertyOwner.Registry &&
                    (candidate == identifierName || owner == ModelPropertyOwner.Version && candidate == "versionid"))
                {
                    throw new FederationException(FederationErrorCode.Ambiguous,
                        $"The {entityName} Property '{browseName}' conflicts with a BrowseName identifier.");
                }
                if (candidate is not null &&
                    (fixedNames.Contains(candidate) || declarations?.ContainsKey(candidate) == true))
                {
                    name = candidate;
                }
            }
            if (name is null || selectedName is not null && name != selectedName)
            {
                continue;
            }
            if (mapped.TryGetValue(name, out var prior) && !Equals(prior.Target, reference.Target))
            {
                throw new FederationException(FederationErrorCode.Ambiguous,
                    $"The {entityName} has multiple Properties for model attribute '{name}': " +
                    $"'{prior.BrowseName.Name}' and '{reference.BrowseName.Name}'.");
            }
            mapped[name] = reference;
        }
    }

    private static string? FixedAttributeName(
        OpcUaReference reference, ModelPropertyOwner owner, string identifierName, bool resourceUrlAsDocument)
    {
        var name = reference.BrowseName.Name;
        if (reference.NodeClass == NodeClass.Object)
        {
            return (owner, name) switch
            {
                (ModelPropertyOwner.ResourceMeta, "MetaLabels") => "labels",
                (not ModelPropertyOwner.ResourceMeta, "Labels") => "labels",
                (ModelPropertyOwner.Registry, "Model") => "model",
                (ModelPropertyOwner.Registry, "Capabilities") => "capabilities",
                _ => null
            };
        }
        if (reference.NodeClass != NodeClass.Variable)
        {
            return null;
        }
        if (owner == ModelPropertyOwner.ResourceMeta)
        {
            return name switch
            {
                "ResourceId" => identifierName,
                "Xid" => "xid",
                "VersionId" => "defaultversionid",
                "MetaEpoch" => "epoch",
                "MetaCreatedAt" => "createdat",
                "MetaModifiedAt" => "modifiedat",
                "MetaName" => "name",
                "MetaDescription" => "description",
                "MetaDocumentation" => "documentation",
                "MetaXref" => "xref",
                "MetaDefaultVersionSticky" => "defaultversionsticky",
                "MetaReadonly" => "readonly",
                "MetaCompatibility" => "compatibility",
                "MetaDeprecated" => "deprecated",
                _ => null
            };
        }

        return name switch
        {
            "RegistryId" when owner == ModelPropertyOwner.Registry => identifierName,
            "RegistryUri" when owner == ModelPropertyOwner.Registry => "registryuri",
            "SpecVersion" when owner == ModelPropertyOwner.Registry => "specversion",
            "GroupId" when owner == ModelPropertyOwner.Group => identifierName,
            "ResourceId" when owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version =>
                identifierName,
            "VersionId" when owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version =>
                "versionid",
            "ResourceUrl" when resourceUrlAsDocument &&
                owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version =>
                identifierName[..^2] + "url",
            "Format" or "ContentType"
                when owner is ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version => LowerAscii(name),
            "Xid" or "Epoch" or "CreatedAt" or "ModifiedAt" or "Name" or "Description" or "Documentation" =>
                LowerAscii(name),
            _ => null
        };
    }

    private static string? ModelAttributeName(string browseName, ModelPropertyOwner owner)
    {
        var hasMetaPrefix = browseName.StartsWith("Meta", StringComparison.Ordinal);
        if (owner == ModelPropertyOwner.ResourceMeta)
        {
            if (!hasMetaPrefix)
            {
                return null;
            }
            browseName = browseName["Meta".Length..];
        }
        else if (owner == ModelPropertyOwner.LogicalResource && hasMetaPrefix)
        {
            return null;
        }
        return LowerAscii(browseName);
    }

    private bool SelectBindingNameDomainProperty(NodeId entityNode, ModelPropertyOwner owner,
        OpcUaReference reference, string name, Dictionary<OpcUaReference, bool> selections,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!selections.TryGetValue(reference, out var selected))
        {
            selected = bindingNameDomainMapping?.Invoke(PropertyMappingContext(entityNode, owner, reference, name))
                == true;
            cancellationToken.ThrowIfCancellationRequested();
            selections.Add(reference, selected);
        }
        return selected;
    }

    private static OpcUaPropertyMappingContext PropertyMappingContext(
        NodeId entityNode, ModelPropertyOwner owner, OpcUaReference reference, string name) =>
        new(entityNode, owner switch
        {
            ModelPropertyOwner.Registry => OpcUaAttributeOwnerKind.Registry,
            ModelPropertyOwner.Group => OpcUaAttributeOwnerKind.Group,
            ModelPropertyOwner.LogicalResource => OpcUaAttributeOwnerKind.Resource,
            ModelPropertyOwner.Version => OpcUaAttributeOwnerKind.Version,
            ModelPropertyOwner.ResourceMeta => OpcUaAttributeOwnerKind.ResourceMeta,
            _ => throw new InvalidOperationException("Unknown model Property owner.")
        }, reference, name);

    private static bool IsBindingProperty(OpcUaReference reference, ModelPropertyOwner owner) =>
        (owner, reference.BrowseName.Name) switch
        {
            (ModelPropertyOwner.Registry, "CapabilitiesSnapshot" or "CapabilitiesInfo" or "EventSourceUrl") => true,
            (ModelPropertyOwner.Group, "CollectionName" or "OriginRegistry" or "ExternalReference" or "GroupUrl") =>
                true,
            (ModelPropertyOwner.LogicalResource or ModelPropertyOwner.Version,
                "OriginRegistry" or "ExternalReference" or "ResourceUrl") =>
                true,
            _ => false
        };

    private static bool IsFileTypeProperty(OpcUaReference reference) =>
        reference.NodeClass == NodeClass.Variable && reference.BrowseName.NamespaceIndex == 0 &&
        reference.BrowseName.Name is "Size" or "Writable" or "UserWritable" or "OpenCount" or "MimeType" or
            "MaxByteStringLength" or "LastModifiedTime";

    private enum ModelPropertyOwner
    {
        Registry,
        Group,
        Version,
        LogicalResource,
        ResourceMeta
    }

    private static string LowerAscii(string value)
    {
        var characters = value.ToCharArray();
        for (var index = 0; index < characters.Length; index++)
        {
            if (characters[index] is >= 'A' and <= 'Z')
            {
                characters[index] = (char)(characters[index] + ('a' - 'A'));
            }
        }
        return new string(characters);
    }

    private static JsonNode? NormalizeModelValue(JsonElement value, RegistryAttributeDefinition definition,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition.Type == RegistryValueType.Object && value.ValueKind == JsonValueKind.Object)
        {
            var result = new JsonObject();
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = LowerAscii(property.Name);
                if (!fields.TryAdd(name, property.Value))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        $"A structured Property contains duplicate model field '{name}'.");
                }
            }
            var active = RegistryConditionalAttributes.Resolve(definition.Attributes, (child, _) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return child.Name != "*" && fields.TryGetValue(child.Name, out var field) &&
                    field.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    ? field
                    : child.DefaultValue;
            }, "", (_, _) => cancellationToken.ThrowIfCancellationRequested());
            var wildcard = active.GetValueOrDefault("*");
            foreach (var field in fields)
            {
                var childDefinition = active.GetValueOrDefault(field.Key) ?? wildcard;
                result.Add(field.Key, childDefinition is null
                    ? JsonNode.Parse(field.Value.GetRawText())
                    : NormalizeModelValue(field.Value, childDefinition, cancellationToken));
            }
            return result;
        }

        if (definition.Type == RegistryValueType.Array && value.ValueKind == JsonValueKind.Array &&
            definition.Item is { } item)
        {
            var result = new JsonArray();
            foreach (var element in value.EnumerateArray())
            {
                result.Add(NormalizeModelValue(element, item, cancellationToken));
            }
            return result;
        }

        if (definition.Type == RegistryValueType.Map && value.ValueKind == JsonValueKind.Object &&
            definition.Item is { } mapItem)
        {
            var result = new JsonObject();
            foreach (var property in value.EnumerateObject())
            {
                if (result.ContainsKey(property.Name))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        $"A structured Property contains duplicate map key '{property.Name}'.");
                }
                result.Add(property.Name, NormalizeModelValue(property.Value, mapItem, cancellationToken));
            }
            return result;
        }

        return JsonNode.Parse(value.GetRawText());
    }

    private RegistryGroupDefinition RequireGroupDefinition(string groupCollection)
    {
        var model = registryModel ?? throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The Registry Model must be read and compiled before collection operations.");
        _ = new FederationReadRequest(FederationOperation.Collection, "/" + groupCollection);
        return model.Groups.TryGetValue(groupCollection, out var group)
            ? group
            : throw new FederationException(FederationErrorCode.NotFound,
                $"The Registry Model has no group collection '{groupCollection}'.");
    }

    internal RegistryResourceDefinition RequireResourceDefinition(string groupXid, string resourceCollection)
    {
        var model = registryModel ?? throw new FederationException(FederationErrorCode.UnsupportedOperation,
            "The Registry Model must be read and compiled before collection operations.");
        var parts = new FederationReadRequest(FederationOperation.Entity, groupXid).Target
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString)
            .ToArray();
        if (parts.Length != 2 || !model.Groups.TryGetValue(parts[0], out var group))
        {
            throw new FederationException(FederationErrorCode.NotFound,
                "The selected Group does not belong to a modeled collection.");
        }
        _ = new FederationReadRequest(FederationOperation.Collection, groupXid.TrimEnd('/') + "/" + resourceCollection);
        return group.Resources.TryGetValue(resourceCollection, out var resource)
            ? resource
            : throw new FederationException(FederationErrorCode.NotFound,
                $"The Registry Model has no resource collection '{resourceCollection}' in '{parts[0]}'.");
    }

    private async ValueTask<OpcUaReference> FindTypedChildAsync(NodeId parent, string browseName, NodeId expectedType,
        CancellationToken cancellationToken)
    {
        var references = await FindTypedChildrenAsync(parent, expectedType, cancellationToken).ConfigureAwait(false);
        return Unique(references.Where(reference =>
                string.Equals(reference.BrowseName.Name, browseName, StringComparison.Ordinal)).ToArray(), browseName);
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> FindTypedChildrenAsync(NodeId parent, NodeId expectedType,
        CancellationToken cancellationToken)
    {
        var references = await BrowseAllAsync(parent, cancellationToken).ConfigureAwait(false);
        return await SelectEntriesAsync(references, expectedType, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IReadOnlyList<OpcUaReference>> SelectEntriesAsync(IReadOnlyList<OpcUaReference> references,
        NodeId expectedType, CancellationToken cancellationToken, ushort? identifierNamespace = null)
    {
        var matches = new List<OpcUaReference>();
        var checkedTypes = new HashSet<NodeId>();
        var namespaces = await session.ReadNamespaceArrayAsync(cancellationToken).ConfigureAwait(false);
        if (identifierNamespace is null)
        {
            foreach (var property in references.Where(static reference => reference.NodeClass == NodeClass.Variable &&
                reference.ReferenceType == ReferenceTypeIds.HasProperty && reference.BrowseName.Name == "CollectionName"))
            {
                if (identifierNamespace is { } prior && prior != property.BrowseName.NamespaceIndex)
                {
                    throw new FederationException(FederationErrorCode.Ambiguous,
                        "The collection has conflicting CollectionName namespaces.");
                }
                identifierNamespace = property.BrowseName.NamespaceIndex;
            }
        }
        foreach (var reference in references.Where(reference => reference.NodeClass == NodeClass.Object))
        {
            if (reference.ReferenceType == ReferenceTypeIds.Organizes && reference.TypeDefinition is { } actualType &&
                await session.IsTypeOrSubtypeAsync(actualType, expectedType, cancellationToken).ConfigureAwait(false))
            {
                if (reference.BrowseName.NamespaceIndex == 0 ||
                    string.IsNullOrEmpty(namespaces.GetString(reference.BrowseName.NamespaceIndex)))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "An entry identifier requires a qualified BrowseName in the Session NamespaceArray.");
                }
                if (identifierNamespace is { } expected && reference.BrowseName.NamespaceIndex != expected)
                {
                    continue;
                }
                if (checkedTypes.Add(actualType))
                {
                    await RequireConcreteTypeAsync(actualType, cancellationToken).ConfigureAwait(false);
                }
                matches.Add(reference);
            }
        }
        return matches;
    }

    private async ValueTask RequireConcreteTypeAsync(NodeId type, CancellationToken cancellationToken)
    {
        if (!await session.IsConcreteObjectTypeAsync(type, cancellationToken).ConfigureAwait(false))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "An OPC UA Registry entry or Versions component must have a concrete ObjectType.");
        }
    }

    private static JsonElement BuildEntityProperties(Dictionary<string, OpcUaJsonValue> properties,
        string identifierName, string expectedIdentifier, string expectedXid,
        IReadOnlyCollection<string> optionalStringProperties)
    {
        var entity = new JsonObject { [identifierName] = expectedIdentifier };
        if (properties.TryGetValue("Xid", out var xid))
        {
            if (xid.BuiltInType != BuiltInType.String ||
                xid.Value.ValueKind != JsonValueKind.String || xid.Value.GetString() != expectedXid)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The entity's Xid Property contradicts the selected AddressSpace path.");
            }
        }
        entity["xid"] = JsonValue.Create(expectedXid);
        if (properties.TryGetValue("Epoch", out var epoch))
        {
            if (epoch.BuiltInType != BuiltInType.UInt32 ||
                epoch.Value.ValueKind != JsonValueKind.Number || !epoch.Value.TryGetUInt32(out _))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The entity's Epoch Property is not a UInt32.");
            }
            entity["epoch"] = JsonNode.Parse(epoch.Value.GetRawText());
        }
        foreach (var name in new[] { "CreatedAt", "ModifiedAt" })
        {
            if (properties.TryGetValue(name, out var timestamp))
            {
                if (timestamp.BuiltInType != BuiltInType.DateTime ||
                    timestamp.Value.ValueKind != JsonValueKind.String ||
                    !IsRfc3339Timestamp(timestamp.Value.GetString()!))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        $"The entity's {name} Property is not a zoned DateTime.");
                }
                entity[CoreName(name)] = JsonNode.Parse(timestamp.Value.GetRawText());
            }
        }
        foreach (var name in optionalStringProperties)
        {
            if (!properties.TryGetValue(name, out var value))
            {
                continue;
            }
            if (value.BuiltInType != BuiltInType.String || value.Value.ValueKind != JsonValueKind.String)
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    $"The entity's optional {name} Property is not a String.");
            }
            entity[CoreName(name)] = JsonNode.Parse(value.Value.GetRawText());
        }
        return RegistryJson.Parse(entity.ToJsonString()).RootElement;
    }

    private static string CoreName(string propertyName) => propertyName.ToLowerInvariant();

    private static bool IsRfc3339Timestamp(string value)
    {
        var normalized = value.Replace('t', 'T').Replace('z', 'Z');
        var hasZone = normalized.EndsWith('Z') ||
            normalized.Length >= 6 && normalized[^6] is '+' or '-' &&
            normalized[^3] == ':' && char.IsAsciiDigit(normalized[^5]) &&
            char.IsAsciiDigit(normalized[^4]) && char.IsAsciiDigit(normalized[^2]) &&
            char.IsAsciiDigit(normalized[^1]);
        return hasZone && DateTimeOffset.TryParseExact(normalized,
            ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    private static OpcUaReference Unique(IReadOnlyCollection<OpcUaReference> matches, string name) =>
        matches.Count switch
        {
            1 => matches.First(),
            0 => throw new FederationException(FederationErrorCode.NotFound, $"The Registry has no {name} component."),
            _ => throw new FederationException(FederationErrorCode.Ambiguous, $"The Registry has several {name} components."),
        };

    private sealed class BrowseBudget(int references, int pages)
    {
        private int remainingReferences = references;
        private int remainingPages = pages;

        public void ConsumePage()
        {
            if (remainingPages == 0)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The Browse result exceeds the page budget.");
            }
            remainingPages--;
        }

        public void ConsumeReferences(int count)
        {
            if (count > remainingReferences)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded,
                    "The Browse result exceeds the reference budget.");
            }
            remainingReferences -= count;
        }
    }

    private void EnsureSpecVersionValidated()
    {
        if (!specVersionValidated)
        {
            throw new FederationException(FederationErrorCode.UnsupportedVersion,
                "SpecVersion must be read and accepted before interpreting Registry contents.");
        }
    }

    private async ValueTask ReleaseAsync(byte[] continuation, Exception failure)
    {
        try
        {
            await session.BrowseNextAsync(continuation, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception releaseFailure)
        {
            failure.Data["OpcUa.ContinuationReleaseFailure"] = releaseFailure;
        }
    }
}
