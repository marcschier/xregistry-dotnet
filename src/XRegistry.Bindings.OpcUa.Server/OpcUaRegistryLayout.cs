// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Opc.Ua;

namespace XRegistry.Bindings.OpcUa.Server;

/// <summary>Committed values for the common read-only entity Properties.</summary>
public sealed record OpcUaEntityRevision(uint Epoch, DateTime CreatedAt, DateTime ModifiedAt, string? Name = null);

/// <summary>Builds a detached, collection-qualified AddressSpace from one effective Registry model.</summary>
/// <remarks>Supply registered concrete subtypes of the corresponding companion types. The host binds
/// FileType services, domain Properties, access policy and optional notifiers before registering the
/// completed subtree. Build a new layout for a new snapshot; this is not a mutation service.</remarks>
public sealed class OpcUaRegistryLayout
{
    private readonly RegistryModel _model;
    private readonly ushort _domain;
    private readonly ushort _companion;
    private readonly string _prefix;
    private readonly NodeId _resourceCollectionType;
    private readonly Dictionary<string, BaseObjectState> _folders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (BaseObjectState Versions, NodeId Type, int Count)> _documents =
        new(StringComparer.Ordinal);

    /// <summary>Creates the Registry and a folder for every Group collection, including empty ones.</summary>
    public OpcUaRegistryLayout(ISystemContext context, RegistryModel model, NodeId rootId, RegistryId registryId,
        string specVersion, OpcUaEntityRevision revision, BaseObjectTypeState registryType,
        BaseObjectTypeState groupCollectionType, BaseObjectTypeState resourceCollectionType)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(registryId);
        ArgumentException.ThrowIfNullOrEmpty(specVersion);
        _model = model ?? throw new ArgumentNullException(nameof(model));
        var namespaces = context.NamespaceUris ?? throw new ArgumentException("A NamespaceArray is required.", nameof(context));
        var index = namespaces.GetIndex("http://opcfoundation.org/UA/xRegistry/");
        if (index is <= 0 or > ushort.MaxValue)
        {
            throw new ArgumentException("Register the xRegistry companion namespace first.", nameof(context));
        }
        _companion = (ushort)index;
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
        Text(Root, "RegistryId", registryId.Value);
        Text(Root, "SpecVersion", specVersion);
        foreach (var key in model.Groups.Keys) { Folder(Root, "", key, groupFolderType); }
    }

    /// <summary>Gets the root to register after binding the host's services and domain data.</summary>
    public BaseObjectState Root { get; }

    /// <summary>Adds a Group and every Resource collection declared for its type.</summary>
    public BaseObjectState AddGroup(string collection, RegistryId id, BaseObjectTypeState type, OpcUaEntityRevision revision)
    {
        var path = RegistryPath.ForGroup(collection, id);
        var xid = path.ToXid();
        var folder = RequireFolder("/" + collection);
        CheckDuplicate(xid);
        var group = new BaseObjectState(folder);
        Entry(group, xid, id.Value, Concrete(type), revision);
        foreach (var key in _model.Groups[collection].Resources.Keys)
        {
            Folder(group, xid, key, _resourceCollectionType);
        }
        folder.AddChild(group);
        _entries.Add(xid);
        return group;
    }

    /// <summary>Adds a local document Resource, its Versions component and the first default Version.</summary>
    /// <remarks>Bind both files to the default Version's bytes. The logical file delegates; it is not
    /// a second document. The supplied path identifies the exact Version, not a Resource selector.</remarks>
    public (FileState Resource, BaseObjectState Versions, FileState Version) AddDocumentResource(
        RegistryPath version, BaseObjectTypeState resourceType, BaseObjectTypeState versionsType,
        OpcUaEntityRevision revision, OpcUaEntityRevision meta, bool readOnly)
    {
        var (folder, definition, owner) = ResourceParent(version);
        CheckDuplicate(owner);
        if (!definition.HasDocument) { throw new ArgumentException("The Resource has no domain document.", nameof(version)); }
        var type = Concrete(resourceType);
        var resource = new FileState(folder);
        Entry(resource, owner, version.ResourceId!.Value, type, revision);
        Text(resource, "VersionId", version.VersionId!.Value);
        Counters(resource, meta, "Meta");
        Property(resource, "MetaReadonly", new Variant(readOnly), DataTypeIds.Boolean);
        var versions = Child(resource, owner + "/versions", new QualifiedName("Versions", _companion),
            Concrete(versionsType), ReferenceTypeIds.HasComponent);
        var exact = AddVersion(versions, owner, version.VersionId, type, revision);
        folder.AddChild(resource);
        _entries.Add(owner);
        _documents.Add(owner, (versions, type, 1));
        return (resource, versions, exact);
    }

    /// <summary>Adds a retained non-default Version without changing the logical file or selected VersionId.</summary>
    public FileState AddRetainedVersion(RegistryPath version, OpcUaEntityRevision revision)
    {
        var (_, definition, owner) = ResourceParent(version);
        if (!_documents.TryGetValue(owner, out var document))
        {
            throw new ArgumentException("Create the logical document Resource first.", nameof(version));
        }
        if (definition.MaxVersions > 0 && document.Count >= definition.MaxVersions)
        {
            throw new ArgumentException("The snapshot exceeds the model's Version limit.", nameof(version));
        }
        var exact = AddVersion(document.Versions, owner, version.VersionId!, document.Type, revision);
        _documents[owner] = (document.Versions, document.Type, document.Count + 1);
        return exact;
    }

    private FileState AddVersion(BaseObjectState versions, string owner, RegistryId id, NodeId type,
        OpcUaEntityRevision revision)
    {
        var xid = owner + "/versions/" + Uri.EscapeDataString(id.Value);
        CheckDuplicate(xid);
        var exact = new FileState(versions);
        Entry(exact, xid, id.Value, type, revision);
        versions.AddChild(exact);
        _entries.Add(xid);
        return exact;
    }

    /// <summary>Adds a sole-Version metadata-only Resource. Bind its Metadata file read-only.</summary>
    public (BaseObjectState Resource, FileState Metadata) AddMetadataResource(RegistryPath version,
        BaseObjectTypeState type, OpcUaEntityRevision revision)
    {
        var (folder, definition, owner) = ResourceParent(version);
        CheckDuplicate(owner);
        if (definition.HasDocument || definition.MaxVersions != 1)
        {
            throw new ArgumentException("MetadataResourceType requires hasdocument=false and maxversions=1.", nameof(version));
        }
        var resource = new BaseObjectState(folder);
        Entry(resource, owner, version.ResourceId!.Value, Concrete(type), revision);
        Text(resource, "ResourceId", version.ResourceId.Value);
        Text(resource, "VersionId", version.VersionId!.Value);
        var file = new FileState(resource)
        {
            NodeId = Id(owner + "#Metadata"),
            BrowseName = new QualifiedName("Metadata", _companion),
            DisplayName = new LocalizedText("Metadata"),
            ReferenceTypeId = ReferenceTypeIds.HasComponent,
            TypeDefinitionId = ObjectTypeIds.FileType
        };
        file.AddReference(ReferenceTypeIds.HasTypeDefinition, false, ObjectTypeIds.FileType);
        resource.AddChild(file);
        folder.AddChild(resource);
        _entries.Add(owner);
        return (resource, file);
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

    private void Folder(BaseObjectState owner, string path, string key, NodeId type)
    {
        var collection = path + "/" + key;
        var folder = Child(owner, collection, new QualifiedName("collection-" + key, _domain),
            type, ReferenceTypeIds.Organizes);
        Text(folder, "CollectionName", key);
        _folders.Add(collection, folder);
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
        entry.NodeId = Id(xid);
        entry.BrowseName = new QualifiedName(id, _companion);
        entry.ReferenceTypeId = ReferenceTypeIds.Organizes;
        entry.TypeDefinitionId = type;
        entry.AddReference(ReferenceTypeIds.HasTypeDefinition, false, type);
        Entity(entry, xid, id, revision);
    }

    private void Entity(BaseObjectState entry, string xid, string id, OpcUaEntityRevision revision)
    {
        Counters(entry, revision, "");
        entry.DisplayName = new LocalizedText(revision.Name ?? id);
        Text(entry, "Xid", xid);
        if (revision.Name is not null) { Text(entry, "Name", revision.Name); }
    }

    private void Counters(BaseObjectState entry, OpcUaEntityRevision revision, string prefix)
    {
        ArgumentNullException.ThrowIfNull(revision);
        if (revision.CreatedAt.Kind != DateTimeKind.Utc || revision.ModifiedAt.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Committed timestamps must be UTC.", nameof(revision));
        }
        Property(entry, prefix + "Epoch", new Variant(revision.Epoch), DataTypeIds.UInt32);
        Property(entry, prefix + "CreatedAt", Variant.From(revision.CreatedAt), DataTypeIds.DateTime);
        Property(entry, prefix + "ModifiedAt", Variant.From(revision.ModifiedAt), DataTypeIds.DateTime);
    }

    private void Text(BaseObjectState owner, string name, string value) =>
        Property(owner, name, new Variant(value), DataTypeIds.String);

    private void Property(BaseObjectState owner, string name, Variant value, NodeId dataType) =>
        owner.AddChild(new BaseDataVariableState(owner)
        {
            NodeId = new NodeId(owner.NodeId.IdentifierAsString + "#" + name, _domain),
            BrowseName = new QualifiedName(name, _companion),
            DisplayName = new LocalizedText(name),
            ReferenceTypeId = ReferenceTypeIds.HasProperty,
            TypeDefinitionId = VariableTypeIds.PropertyType,
            DataType = dataType,
            ValueRank = ValueRanks.Scalar,
            AccessLevel = AccessLevels.CurrentRead,
            UserAccessLevel = AccessLevels.CurrentRead,
            Value = value
        });

    private NodeId Id(string path) => new(_prefix + path, _domain);

    private static NodeId Concrete(BaseObjectTypeState type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return !type.IsAbstract && !type.NodeId.IsNull ? type.NodeId :
            throw new ArgumentException("A concrete ObjectType with a NodeId is required.", nameof(type));
    }
}
