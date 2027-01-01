// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using Opc.Ua;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Host-registered CapabilitiesSnapshotDataType and its binary encoding. The codec must
/// encode only represented standard fields, without supplying defaults. Return null if unavailable.</summary>
public sealed record OpcUaCapabilitiesBinding(NodeId DataType, NodeId BinaryEncoding, int MaxBodyBytes,
    Func<IReadOnlyDictionary<string, JsonElement>, ReadOnlyMemory<byte>?> Encode);

/// <summary>Committed values for the common read-only entity Properties.</summary>
public sealed record OpcUaEntityRevision(uint Epoch, DateTime CreatedAt, DateTime ModifiedAt, string? Name = null)
{
    /// <summary>Optional Core description.</summary>
    public string? Description { get; init; }
    /// <summary>Optional Core documentation URI.</summary>
    public string? Documentation { get; init; }
    /// <summary>String labels only. An empty map projects an empty container; null omits it.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }
}

/// <summary>Builds a detached, collection-qualified AddressSpace from one effective Registry model.</summary>
/// <remarks>Supply registered concrete subtypes of the corresponding companion types. The host binds
/// domain Properties, access policy and optional notifiers before registering the
/// completed subtree. Rebuild the layout for changes outside its optional Capabilities writer.</remarks>
public sealed class OpcUaRegistryLayout
{
    /// <summary>Vendor extension in raw Capabilities for immutable layouts serving external locators.</summary>
    public const string ExternalDocumentCapability = "xregistrydotnetexternaldocuments";

    private readonly bool _locatorOnly;
    private sealed record DocumentLocator(string Name, Variant Value, NodeId DataType);
    private sealed record VersionSnapshot(RegistryId Id, OpcUaEntityRevision Revision, byte[] Bytes,
        Func<ISystemContext, string?> Authorize, string? ContentType, DocumentLocator? Locator);
    private sealed record DocumentSnapshot(BaseObjectState Versions, NodeId Type, OpcUaEntityRevision Meta,
        bool ReadOnly, Func<ISystemContext, string?> Authorize, List<VersionSnapshot> Entries);
    private readonly RegistryModel _model;
    private readonly uint _registryEpoch;
    private readonly ISystemContext _context;
    private readonly List<OpcUaSnapshotFile> _files = [];
    private sealed record TypedCapabilities(StatusCode Status, Variant Value);
    private volatile TypedCapabilities? _typedCapabilities;
    private readonly ushort _domain;
    private readonly ushort _companion;
    private readonly string _prefix;
    private readonly NodeId _resourceCollectionType;
    private readonly Func<NodeId, string, NodeId?>? _collectionReference;
    private readonly NodeId _groupBaseType;
    private readonly NodeId _versionsBaseType;
    private readonly NodeId _attributesType;
    private readonly Dictionary<string, BaseObjectState> _folders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DocumentSnapshot> _documents = new(StringComparer.Ordinal);
    private readonly HashSet<string> _aliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _projectedTargets = new(StringComparer.Ordinal);

    /// <summary>Creates the Registry and a folder for every Group collection, including empty ones.</summary>
    public OpcUaRegistryLayout(ISystemContext context, RegistryModel model, NodeId rootId, RegistryId registryId,
        string specVersion, OpcUaEntityRevision revision, BaseObjectTypeState registryType,
        BaseObjectTypeState groupCollectionType, BaseObjectTypeState resourceCollectionType,
        NodeId groupBaseType, NodeId versionsBaseType, BaseObjectTypeState attributesType,
        RegistryJson enabledCapabilities, Func<ISystemContext, string?> authorizeModel,
        Func<ISystemContext, string?> authorizeCapabilities, OpcUaCapabilitiesBinding? capabilitiesBinding = null,
        OpcUaCapabilitiesWriter? capabilitiesWriter = null, Func<NodeId, string, NodeId?>? collectionReference = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _collectionReference = collectionReference;
        ArgumentNullException.ThrowIfNull(registryId);
        ArgumentException.ThrowIfNullOrEmpty(specVersion);
        ArgumentNullException.ThrowIfNull(enabledCapabilities);
        if (enabledCapabilities.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Enabled capabilities must be a JSON object.", nameof(enabledCapabilities));
        }
        if (enabledCapabilities.RootElement.TryGetProperty(ExternalDocumentCapability, out var mode))
        {
            if (mode.ValueKind != JsonValueKind.String || !mode.ValueEquals("locator-only") || capabilitiesWriter is not null)
            {
                throw new ArgumentException("The locator-only extension requires fixed Capabilities and the value locator-only.",
                    nameof(enabledCapabilities));
            }
            _locatorOnly = true;
        }
        _model = model ?? throw new ArgumentNullException(nameof(model));
        var namespaces = context.NamespaceUris ?? throw new ArgumentException("A NamespaceArray is required.", nameof(context));
        var index = namespaces.GetIndex("http://opcfoundation.org/UA/xRegistry/");
        if (index is <= 0 or > ushort.MaxValue)
        {
            throw new ArgumentException("Register the xRegistry companion namespace first.", nameof(context));
        }
        _companion = (ushort)index;
        if (groupBaseType.IsNull || versionsBaseType.IsNull || groupBaseType == versionsBaseType ||
            groupBaseType.NamespaceIndex != _companion || versionsBaseType.NamespaceIndex != _companion)
        {
            throw new ArgumentException("Supply distinct GroupType and ResourceVersionsType NodeIds in the xRegistry namespace.");
        }
        _groupBaseType = groupBaseType;
        _versionsBaseType = versionsBaseType;
        _attributesType = Concrete(attributesType);
        _domain = rootId.NamespaceIndex;
        if (_domain == 0 || string.IsNullOrEmpty(namespaces.GetString(_domain)) ||
            !rootId.TryGetValue(out string? prefix) || string.IsNullOrEmpty(prefix) || prefix.Length > 1024)
        {
            throw new ArgumentException("Use a server-owned String NodeId with a prefix of 1 to 1024 characters.", nameof(rootId));
        }
        _prefix = prefix;
        var groupFolderType = Concrete(groupCollectionType);
        _resourceCollectionType = Concrete(resourceCollectionType);
        Root = new BaseObjectState(null)
        {
            NodeId = rootId,
            BrowseName = new QualifiedName(registryId.Value, _domain),
            TypeDefinitionId = Concrete(registryType)
        };
        Root.AddReference(ReferenceTypeIds.HasTypeDefinition, false, Root.TypeDefinitionId);
        Entity(Root, "/", registryId.Value, revision);
        _registryEpoch = revision.Epoch;
        Text(Root, "RegistryId", registryId.Value);
        Text(Root, "SpecVersion", specVersion);
        Snapshot(Root, "Model", Encoding.UTF8.GetBytes(model.EffectiveModel.RootElement.GetRawText()), authorizeModel);
        var file = CreateFile(Root, "Capabilities");
        var capabilities = new OpcUaSnapshotFile(context, file,
            Encoding.UTF8.GetBytes(enabledCapabilities.RootElement.GetRawText()), authorizeCapabilities);
        _files.Add(capabilities);
        Root.AddChild(file);
        if (capabilitiesBinding is not null)
        {
            AddCapabilitiesSnapshot(enabledCapabilities, authorizeCapabilities, capabilitiesBinding);
        }
        if (capabilitiesWriter is not null)
        {
            capabilities.EnableReplacement(enabledCapabilities, capabilitiesWriter, metadata =>
            {
                if (capabilitiesBinding is null) { return static () => { }; }
                var prepared = EncodeCapabilities(metadata, capabilitiesBinding);
                return () => _typedCapabilities = prepared;
            }, () => _typedCapabilities = null);
        }
        AddFolders(Root, "", model.Groups.Keys, groupFolderType);
    }

    /// <summary>Gets the root to register after binding the host's services and domain data.</summary>
    public BaseObjectState Root { get; }

    /// <summary>Prepares the lifecycle event for a newly created Registry. Do not call when
    /// projecting existing state at startup. The host commits the batch with creation.</summary>
    public RegistryEventBatch PrepareRegistryCreation(Uri source, string transactionId, DateTimeOffset time)
    {
        var interaction = new RegistryInteractionEvents(source, transactionId, time);
        interaction.Record(RegistryEventEntity.Registry, RegistryEventAction.Created, "/", epoch: _registryEpoch);
        return LifecycleBatch(interaction);
    }

    /// <summary>Prepares deletion events from the complete pre-deletion layout, including retained
    /// Versions. The host commits the batch with removal and retains the event routes for delivery.</summary>
    /// <remarks>Metadata-only Resources require a separate domain event mapping. A budget failure
    /// rejects preparation rather than returning a partial inventory.</remarks>
    public RegistryEventBatch PrepareRegistryDeletion(Uri source, string transactionId, DateTimeOffset time,
        RegistryEventLimits? limits = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var interaction = new RegistryInteractionEvents(source, transactionId, time, limits);
        interaction.Record(RegistryEventEntity.Registry, RegistryEventAction.Deleted, "/");
        foreach (var xid in _entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entity = RegistryPath.Parse(xid).Kind switch
            {
                RegistryPathKind.Group => RegistryEventEntity.Group,
                RegistryPathKind.Resource when _documents.ContainsKey(xid) || _aliases.Contains(xid) => RegistryEventEntity.Resource,
                RegistryPathKind.Version => RegistryEventEntity.Version,
                _ => throw new NotSupportedException("Metadata-only deletion requires a domain event mapping.")
            };
            interaction.Record(entity, RegistryEventAction.Deleted, xid);
        }
        return LifecycleBatch(interaction);
    }

    private static RegistryEventBatch LifecycleBatch(RegistryInteractionEvents interaction) =>
        new(interaction.CorrelationId, RegistryJson.Create(writer =>
        {
            writer.WriteStartArray();
            foreach (var change in interaction.Seal()) { change.ToJson().RootElement.WriteTo(writer); }
            writer.WriteEndArray();
        }));

    private void AddCapabilitiesSnapshot(RegistryJson capabilities, Func<ISystemContext, string?> authorize,
        OpcUaCapabilitiesBinding binding)
    {
        if (binding.DataType.NamespaceIndex != _companion || binding.BinaryEncoding.NamespaceIndex != _companion ||
            binding.DataType == binding.BinaryEncoding || binding.MaxBodyBytes <= 0 || binding.Encode is null)
        {
            throw new ArgumentException("Supply distinct companion DataType and encoding identifiers, a positive limit and a codec.",
                nameof(binding));
        }
        _typedCapabilities = EncodeCapabilities(capabilities, binding);
        const string name = "CapabilitiesSnapshot";
        Root.AddChild(new BaseDataVariableState(Root)
        {
            NodeId = Id("#" + name),
            BrowseName = new QualifiedName(name, _companion),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = binding.DataType,
            ValueRank = ValueRanks.Scalar,
            StatusCode = StatusCodes.Good,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            OnSimpleReadValue = (ISystemContext context, NodeState _, ref Variant value) =>
            {
                value = default;
                if (string.IsNullOrEmpty(authorize(context))) { return StatusCodes.BadUserAccessDenied; }
                var snapshot = _typedCapabilities;
                if (snapshot is null) { return StatusCodes.BadNoData; }
                if (snapshot.Status != StatusCodes.Good) { return new ServiceResult(snapshot.Status); }
                value = snapshot.Value;
                return ServiceResult.Good;
            }
        });
    }

    private static TypedCapabilities EncodeCapabilities(RegistryJson capabilities, OpcUaCapabilitiesBinding binding)
    {
        var fields = capabilities.RootElement.EnumerateObject()
            .Where(property => FederationCapabilities.IsStandardField(property.Name))
            .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        if (binding.Encode(fields) is not { } bytes) { return new(StatusCodes.BadNoData, default); }
        if (bytes.Length > binding.MaxBodyBytes) { return new(StatusCodes.BadEncodingLimitsExceeded, default); }
        return new(StatusCodes.Good, Variant.From(new ExtensionObject(new ExpandedNodeId(binding.BinaryEncoding),
            ByteString.From(bytes.ToArray()))));
    }

    /// <summary>Forward Session closure to all files in this snapshot.</summary>
    public void CloseSession(NodeId sessionId)
    {
        foreach (var file in _files) { file.CloseSession(_context, sessionId); }
    }

    /// <summary>Adds a Group and every Resource collection declared for its type.</summary>
    public BaseObjectState AddGroup(string collection, RegistryId id, BaseObjectTypeState type, OpcUaEntityRevision revision)
    {
        var path = RegistryPath.ForGroup(collection, id);
        var xid = path.ToXid();
        var folder = RequireFolder("/" + collection);
        CheckDuplicate(xid);
        var group = new BaseObjectState(folder);
        Entry(group, xid, id.Value, ConcreteSubtype(type, _groupBaseType), revision);
        AddFolders(group, xid, _model.Groups[collection].Resources.Keys, _resourceCollectionType);
        folder.AddChild(group);
        _entries.Add(xid);
        return group;
    }

    /// <summary>Adds a local document Resource, its Versions component and the first default Version.</summary>
    /// <remarks>The logical file and the default exact Version share one committed byte sequence.
    /// Each authorization callback returns a stable view identifier or null to deny whole-file access.</remarks>
    public (FileState Resource, BaseObjectState Versions, FileState Version) AddDocumentResource(
        RegistryPath version, BaseObjectTypeState resourceType, BaseObjectTypeState versionsType,
        OpcUaEntityRevision revision, OpcUaEntityRevision meta, bool readOnly, ReadOnlyMemory<byte> document,
        Func<ISystemContext, string?> authorizeLogical, Func<ISystemContext, string?> authorizeVersion,
        string? contentType = null) =>
        AddDocumentResourceCore(version, resourceType, versionsType, revision, meta, readOnly, document,
            authorizeLogical, authorizeVersion, contentType, null);

    /// <summary>Publishes an external domain document locator on a logical Resource and its default Version.</summary>
    /// <remarks>Declare <see cref="ExternalDocumentCapability"/> as locator-only in the raw Capabilities.
    /// The supplied URL is metadata, not a provider identity or permission to retrieve the document.</remarks>
    public (FileState Resource, BaseObjectState Versions, FileState Version) AddExternalDocumentResource(
        RegistryPath version, BaseObjectTypeState resourceType, BaseObjectTypeState versionsType,
        OpcUaEntityRevision revision, OpcUaEntityRevision meta, bool readOnly, string resourceUrl,
        Func<ISystemContext, string?> authorizeLogical, Func<ISystemContext, string?> authorizeVersion,
        string? contentType = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceUrl);
        return AddDocumentResourceCore(version, resourceType, versionsType, revision, meta, readOnly, default,
            authorizeLogical, authorizeVersion, contentType, Locator(resourceUrl, null));
    }

    private DocumentLocator Locator(string? resourceUrl, ExpandedNodeId? externalReference)
    {
        if (!_locatorOnly) { throw new InvalidOperationException("Declare locator-only external documents in Capabilities first."); }
        if (externalReference is { } reference)
        {
            if (reference.IsNull || resourceUrl is not null)
            {
                throw new ArgumentException("Supply one non-null document locator.", nameof(externalReference));
            }
            return new("ExternalReference", new Variant(reference), DataTypeIds.ExpandedNodeId);
        }
        ArgumentException.ThrowIfNullOrEmpty(resourceUrl);
        if (!UriSyntax.IsReference(resourceUrl, out var absolute, out var credentials) || !absolute || credentials)
        {
            throw new ArgumentException("An absolute credential-free domain document URL is required.", nameof(resourceUrl));
        }
        return new("ResourceUrl", new Variant(resourceUrl), DataTypeIds.String);
    }

    private (FileState Resource, BaseObjectState Versions, FileState Version) AddDocumentResourceCore(
        RegistryPath version, BaseObjectTypeState resourceType, BaseObjectTypeState versionsType,
        OpcUaEntityRevision revision, OpcUaEntityRevision meta, bool readOnly, ReadOnlyMemory<byte> document,
        Func<ISystemContext, string?> authorizeLogical, Func<ISystemContext, string?> authorizeVersion,
        string? contentType, DocumentLocator? locator)
    {
        ArgumentNullException.ThrowIfNull(authorizeLogical);
        ArgumentNullException.ThrowIfNull(authorizeVersion);
        var (folder, definition, owner) = ResourceParent(version);
        CheckDuplicate(owner);
        RequireUnprojected(owner);
        if (!definition.HasDocument) { throw new ArgumentException("The Resource has no domain document.", nameof(version)); }
        var type = Concrete(resourceType);
        var resource = new FileState(folder);
        Entry(resource, owner, version.ResourceId!.Value, type, revision);
        Text(resource, "VersionId", version.VersionId!.Value);
        RevisionProperties(resource, owner, meta, "Meta");
        Property(resource, "MetaReadonly", new Variant(readOnly), DataTypeIds.Boolean);
        var versions = Child(resource, owner + "/versions", new QualifiedName("Versions", _companion),
            ConcreteSubtype(versionsType, _versionsBaseType), ReferenceTypeIds.HasComponent);
        var bytes = document.ToArray();
        var first = new VersionSnapshot(version.VersionId, Capture(revision), bytes, authorizeVersion, contentType, locator);
        var exact = AddVersion(versions, owner, type, first);
        BindDocument(resource, bytes, authorizeLogical, contentType, locator);
        folder.AddChild(resource);
        _entries.Add(owner);
        _documents.Add(owner, new(versions, type, Capture(meta), readOnly, authorizeLogical, [first]));
        return (resource, versions, exact);
    }

    private static OpcUaEntityRevision Capture(OpcUaEntityRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);
        return revision.Labels is null ? revision :
            revision with { Labels = new Dictionary<string, string>(revision.Labels, StringComparer.Ordinal) };
    }

    private void RequireUnprojected(string owner)
    {
        if (_projectedTargets.Contains(owner))
        {
            throw new InvalidOperationException("Complete the target and all retained Versions before adding its aliases.");
        }
    }

    /// <summary>Projects a one-hop local document alias in an already authorized snapshot.</summary>
    /// <remarks>Complete local targets first. Set exposeTarget only when this view can disclose the
    /// target's metadata. Rebuild the layout on visibility changes. File access requires both grants.</remarks>
    public FileState AddDocumentAlias(RegistryPath source, RegistryPath target, BaseObjectTypeState resourceType,
        bool exposeTarget, Func<ISystemContext, string?> authorize)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(authorize);
        if (source.Kind != RegistryPathKind.Resource || target.Kind != RegistryPathKind.Resource ||
            source.HasView || target.HasView ||
            !_model.Groups.TryGetValue(source.GroupType!, out var sourceGroup) ||
            !sourceGroup.Resources.TryGetValue(source.ResourceType!, out var definition) || !definition.HasDocument ||
            !_model.Groups.TryGetValue(target.GroupType!, out var targetGroup) ||
            !targetGroup.Resources.TryGetValue(target.ResourceType!, out var targetDefinition) ||
            !ReferenceEquals(definition, targetDefinition))
        {
            throw new ArgumentException("A local alias requires two document Resources of the same model type.");
        }
        var owner = RegistryPath.ForResource(source.GroupType!, source.GroupId!, source.ResourceType!, source.ResourceId!).ToXid();
        var destination = RegistryPath.ForResource(target.GroupType!, target.GroupId!, target.ResourceType!, target.ResourceId!).ToXid();
        CheckDuplicate(owner);
        var folder = RequireFolder(RegistryPath.ForGroup(source.GroupType!, source.GroupId!).ToXid() + "/" + source.ResourceType);
        var type = Concrete(resourceType);
        var alias = new FileState(folder);
        var id = source.ResourceId!.Value;
        if (exposeTarget && _documents.TryGetValue(destination, out var document))
        {
            var first = document.Entries[0];
            Entry(alias, owner, id, type, first.Revision);
            Text(alias, "VersionId", first.Id.Value);
            RevisionProperties(alias, owner, document.Meta, "Meta");
            Property(alias, "MetaReadonly", new Variant(document.ReadOnly), DataTypeIds.Boolean);
            var versions = Child(alias, owner + "/versions", new QualifiedName("Versions", _companion),
                document.Versions.TypeDefinitionId, ReferenceTypeIds.HasComponent);
            foreach (var version in document.Entries)
            {
                AddVersion(versions, owner, type, version with { Authorize = Both(version.Authorize) });
            }
            BindDocument(alias, first.Bytes, Both(document.Authorize), first.ContentType, first.Locator);
        }
        else
        {
            EntryIdentity(alias, owner, id, type);
            alias.DisplayName = new LocalizedText(id);
            Text(alias, "Xid", owner);
        }
        Text(alias, "MetaXref", target.ToXid());
        folder.AddChild(alias);
        _entries.Add(owner);
        _aliases.Add(owner);
        if (exposeTarget) { _projectedTargets.Add(destination); }
        return alias;

        Func<ISystemContext, string?> Both(Func<ISystemContext, string?> targetAccess) => context =>
        {
            var view = authorize(context);
            if (string.IsNullOrEmpty(view)) { return null; }
            var other = targetAccess(context);
            return string.IsNullOrEmpty(other) ? null : FormattableString.Invariant($"{view.Length}:{view}{other}");
        };
    }

    /// <summary>Adds a retained non-default Version without changing the logical file or selected VersionId.</summary>
    public FileState AddRetainedVersion(RegistryPath version, OpcUaEntityRevision revision,
        ReadOnlyMemory<byte> documentBytes, Func<ISystemContext, string?> authorize, string? contentType = null) =>
        AddRetainedVersionCore(version, revision, documentBytes, authorize, contentType, null);

    /// <summary>Adds a non-default Version with one domain document locator and no cached bytes.</summary>
    /// <remarks>Use ExternalReference only with an explicit exact-Version mapping and the host's namespace
    /// and server tables. This does not create a logical federation proxy.</remarks>
    public FileState AddRetainedExternalVersion(RegistryPath version, OpcUaEntityRevision revision,
        Func<ISystemContext, string?> authorize, string? resourceUrl = null, ExpandedNodeId? externalReference = null,
        string? contentType = null) =>
        AddRetainedVersionCore(version, revision, default, authorize, contentType, Locator(resourceUrl, externalReference));

    private FileState AddRetainedVersionCore(RegistryPath version, OpcUaEntityRevision revision,
        ReadOnlyMemory<byte> documentBytes, Func<ISystemContext, string?> authorize, string? contentType,
        DocumentLocator? locator)
    {
        var (_, definition, owner) = ResourceParent(version);
        if (!_documents.TryGetValue(owner, out var document))
        {
            throw new ArgumentException("Create the logical document Resource first.", nameof(version));
        }
        RequireUnprojected(owner);
        if (definition.MaxVersions > 0 && document.Entries.Count >= definition.MaxVersions)
        {
            throw new ArgumentException("The snapshot exceeds the model's Version limit.", nameof(version));
        }
        var snapshot = new VersionSnapshot(version.VersionId!, Capture(revision), documentBytes.ToArray(),
            authorize, contentType, locator);
        var exact = AddVersion(document.Versions, owner, document.Type, snapshot);
        document.Entries.Add(snapshot);
        return exact;
    }

    private FileState AddVersion(BaseObjectState versions, string owner, NodeId type, VersionSnapshot snapshot)
    {
        var xid = owner + "/versions/" + Uri.EscapeDataString(snapshot.Id.Value);
        CheckDuplicate(xid);
        var exact = new FileState(versions);
        Entry(exact, xid, snapshot.Id.Value, type, snapshot.Revision);
        BindDocument(exact, snapshot.Bytes, snapshot.Authorize, snapshot.ContentType, snapshot.Locator);
        versions.AddChild(exact);
        _entries.Add(xid);
        return exact;
    }

    private void BindDocument(FileState file, byte[] bytes, Func<ISystemContext, string?> authorize, string? contentType,
        DocumentLocator? locator)
    {
        if (contentType is not null) { Text(file, "ContentType", contentType); }
        if (locator is not null)
        {
            var property = Property(file, locator.Name, default, locator.DataType);
            property.OnSimpleReadValue = (ISystemContext context, NodeState _, ref Variant value) =>
            {
                value = default;
                if (string.IsNullOrEmpty(authorize(context))) { return StatusCodes.BadUserAccessDenied; }
                value = locator.Value;
                return ServiceResult.Good;
            };
        }
        _files.Add(new OpcUaSnapshotFile(_context, file, bytes, authorize, contentType, locatorOnly: locator is not null));
    }

    /// <summary>Adds a sole-Version metadata-only Resource from admitted raw metadata. The host
    /// supplies whole-document authorization and forwards Session closures to the layout.</summary>
    public (BaseObjectState Resource, FileState Metadata) AddMetadataResource(
        RegistryPath version, BaseObjectTypeState type, OpcUaEntityRevision revision, ReadOnlyMemory<byte> metadata,
        Func<ISystemContext, string?> authorize)
    {
        var (folder, definition, owner) = ResourceParent(version);
        CheckDuplicate(owner);
        if (definition.HasDocument || definition.MaxVersions != 1)
        {
            throw new ArgumentException("MetadataResourceType requires hasdocument=false and maxversions=1.", nameof(version));
        }
        var bytes = metadata.ToArray();
        var document = RegistryJson.Parse(bytes).RootElement;
        if (document.ValueKind != JsonValueKind.Object ||
            document.TryGetProperty("xid", out var xid) &&
                (xid.ValueKind != JsonValueKind.String || xid.GetString() != owner) ||
            document.TryGetProperty(definition.Singular + "id", out var id) &&
                (id.ValueKind != JsonValueKind.String || id.GetString() != version.ResourceId!.Value) ||
            document.TryGetProperty("versionid", out var vid) &&
                (vid.ValueKind != JsonValueKind.String || vid.GetString() != version.VersionId!.Value))
        {
            throw new ArgumentException("The metadata must be an object matching the assigned identity.", nameof(metadata));
        }
        var resource = new BaseObjectState(folder);
        Entry(resource, owner, version.ResourceId!.Value, Concrete(type), revision);
        Text(resource, "ResourceId", version.ResourceId.Value);
        Text(resource, "VersionId", version.VersionId!.Value);
        var file = Snapshot(resource, "Metadata", bytes, authorize);
        folder.AddChild(resource);
        _entries.Add(owner);
        return (resource, file);
    }

    private FileState Snapshot(BaseObjectState owner, string name, byte[] bytes, Func<ISystemContext, string?> authorize)
    {
        var file = CreateFile(owner, name);
        _files.Add(new OpcUaSnapshotFile(_context, file, bytes, authorize));
        owner.AddChild(file);
        return file;
    }

    private FileState CreateFile(BaseObjectState owner, string name)
    {
        var file = new FileState(owner)
        {
            NodeId = new NodeId(owner.NodeId.IdentifierAsString + "#" + name, _domain),
            BrowseName = new QualifiedName(name, _companion),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            TypeDefinitionId = ObjectTypeIds.FileType
        };
        file.AddReference(ReferenceTypeIds.HasTypeDefinition, false, ObjectTypeIds.FileType);
        return file;
    }

    private (BaseObjectState Folder, RegistryResourceDefinition Definition, string Owner) ResourceParent(RegistryPath version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.Kind != RegistryPathKind.Version || version.HasView)
        {
            throw new ArgumentException("Expected an exact Version XID.", nameof(version));
        }
        var group = RegistryPath.ForGroup(version.GroupType!, version.GroupId!).ToXid();
        var owner = RegistryPath.ForResource(version.GroupType!, version.GroupId!, version.ResourceType!, version.ResourceId!).ToXid();
        var folder = RequireFolder(group + "/" + version.ResourceType);
        return (folder, _model.Groups[version.GroupType!].Resources[version.ResourceType!], owner);
    }

    private BaseObjectState RequireFolder(string collection)
    {
        if (!_folders.TryGetValue(collection, out var folder))
        {
            throw new ArgumentException("The model collection or owning Group is absent.", nameof(collection));
        }
        return folder;
    }

    private void CheckDuplicate(string xid)
    {
        if (_entries.Contains(xid)) { throw new ArgumentException("Duplicate or case-colliding entity.", nameof(xid)); }
    }

    private void AddFolders(BaseObjectState owner, string path, IEnumerable<string> keys, NodeId type)
    {
        var pending = new List<(string Path, BaseObjectState Folder)>();
        foreach (var key in keys)
        {
            var collection = path + "/" + key;
            var relation = _collectionReference?.Invoke(owner.NodeId, key) ?? ReferenceTypeIds.Organizes;
            if (relation != ReferenceTypeIds.Organizes &&
                (relation.IsNull || _context.TypeTable?.IsTypeOf(relation, ReferenceTypeIds.HierarchicalReferences) != true))
            {
                throw new ArgumentException("A collection requires a forward hierarchical ReferenceType.");
            }
            var folder = Child(owner, collection, new QualifiedName("collection-" + key, _domain), type, relation);
            Text(folder, "CollectionName", key);
            pending.Add((collection, folder));
        }
        foreach (var item in pending) { _folders.Add(item.Path, item.Folder); }
    }

    private BaseObjectState Child(BaseObjectState owner, string path, QualifiedName name, NodeId type, NodeId reference)
    {
        var child = new BaseObjectState(owner)
        {
            NodeId = Id(path), BrowseName = name, DisplayName = new LocalizedText(name.Name),
            TypeDefinitionId = type, ReferenceTypeId = reference
        };
        child.AddReference(ReferenceTypeIds.HasTypeDefinition, false, type);
        owner.AddChild(child);
        return child;
    }

    private void Entry(BaseObjectState entry, string xid, string id, NodeId type, OpcUaEntityRevision revision)
    {
        EntryIdentity(entry, xid, id, type);
        Entity(entry, xid, id, revision);
    }

    private void EntryIdentity(BaseObjectState entry, string xid, string id, NodeId type)
    {
        entry.NodeId = Id(xid);
        entry.BrowseName = new QualifiedName(id, _companion);
        entry.ReferenceTypeId = ReferenceTypeIds.Organizes;
        entry.TypeDefinitionId = type;
        entry.AddReference(ReferenceTypeIds.HasTypeDefinition, false, type);
    }

    private void Entity(BaseObjectState entry, string xid, string id, OpcUaEntityRevision revision)
    {
        RevisionProperties(entry, xid == "/" ? "" : xid, revision, "");
        entry.DisplayName = new LocalizedText(revision.Name ?? id);
        Text(entry, "Xid", xid);
    }

    private void RevisionProperties(BaseObjectState entry, string path, OpcUaEntityRevision revision, string prefix)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (!Representable(revision.CreatedAt) || !Representable(revision.ModifiedAt))
        {
            throw new ArgumentException("Committed timestamps must be UTC and within the OPC UA DateTime range, excluding sentinel values.", nameof(revision));
        }
        Property(entry, prefix + "Epoch", new Variant(revision.Epoch), DataTypeIds.UInt32);
        Property(entry, prefix + "CreatedAt", Variant.From(revision.CreatedAt), DataTypeIds.DateTime);
        Property(entry, prefix + "ModifiedAt", Variant.From(revision.ModifiedAt), DataTypeIds.DateTime);
        if (revision.Name is not null) { Text(entry, prefix + "Name", revision.Name); }
        if (revision.Description is not null) { Text(entry, prefix + "Description", revision.Description); }
        if (revision.Documentation is not null) { Text(entry, prefix + "Documentation", revision.Documentation); }
        if (revision.Labels is not null)
        {
            var name = prefix + "Labels";
            var container = Child(entry, path + "#" + name,
                new QualifiedName(name, _companion), _attributesType, ReferenceTypeIds.HasComponent);
            var index = 0;
            foreach (var (key, value) in revision.Labels.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!OpcUaLabelKey.IsValid(key) || value is null)
                {
                    throw new ArgumentException("Projected labels require a valid QualifiedName key and String value.", nameof(revision));
                }
                Property(container, key, new Variant(value), DataTypeIds.String, index++);
            }
        }
    }

    internal static bool Representable(DateTime timestamp) =>
        timestamp.Kind == DateTimeKind.Utc && timestamp > DateTime.FromFileTimeUtc(0) &&
        timestamp < DateTime.MaxValue && DateTimeUtc.From(timestamp).ToDateTime() == timestamp;

    private void Text(BaseObjectState owner, string name, string value) =>
        Property(owner, name, new Variant(value), DataTypeIds.String);

    private BaseDataVariableState Property(BaseObjectState owner, string name, Variant value, NodeId dataType, int? labelIndex = null)
    {
        var property = new BaseDataVariableState(owner)
        {
            NodeId = new NodeId(owner.NodeId.IdentifierAsString + "#" +
                (labelIndex?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? name), _domain),
            BrowseName = new QualifiedName(name, labelIndex.HasValue ? (ushort)1 : _companion),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = dataType,
            ValueRank = ValueRanks.Scalar,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            Value = value
        };
        owner.AddChild(property);
        return property;
    }

    private NodeId Id(string path) => new(_prefix + path, _domain);

    private NodeId ConcreteSubtype(BaseObjectTypeState type, NodeId baseType)
    {
        var id = Concrete(type);
        return id != baseType && _context.TypeTable?.IsTypeOf(id, baseType) == true ? id :
            throw new ArgumentException($"The ObjectType must be a registered subtype of {baseType}.", nameof(type));
    }

    private static NodeId Concrete(BaseObjectTypeState type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return !type.IsAbstract && !type.NodeId.IsNull ? type.NodeId :
            throw new ArgumentException("A concrete ObjectType with a NodeId is required.", nameof(type));
    }
}
