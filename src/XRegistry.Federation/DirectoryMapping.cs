// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

/// <summary>A bounded, read-only directory-mapping session over an explicitly selected virtual tree.</summary>
/// <remarks>The caller owns the reader. One session is one cumulative operation budget; concurrent reads are rejected.</remarks>
public sealed partial class DirectoryMapping : IAsyncDisposable, IFederationReadSource
{
    private readonly IDocumentTreeReader _reader;
    private readonly NativeRegistryContext _selectedContext;
    private readonly FederationReadBudget _budget;
    private readonly Dictionary<string, TreeFileReference> _allocations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TreeObject> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<TreeInlineReference, TreeObject> _inlineObjects = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, byte[]> _documents = new(StringComparer.Ordinal);
    private Dictionary<string, byte[]>? _publicationFiles;
    private readonly TreeObject _root;
    private readonly RegistryModel _model;
    private readonly DocumentTreeModelValidation _modelValidation;
    private int _reading;
    private bool _disposed;

    private DirectoryMapping(IDocumentTreeReader reader, NativeRegistryContext selected,
        FederationReadBudget budget, TreeObject root, RegistryModel model, string rootHash,
        DocumentTreeModelValidation modelValidation, NativeFileOrigin? fileOrigin)
    {
        _reader = reader;
        _selectedContext = selected;
        _budget = budget;
        _root = root;
        _model = model;
        _modelValidation = modelValidation;
        Context = new(selected.Binding, selected.Source, selected.Revision, selected.IsImmutable, rootHash)
        {
            RegistryUri = FederationSyntax.RegistryIdentity(root.Entity),
            RootIdentityChecked = true,
            RootPath = selected.RootPath,
            RequestedRevision = selected.RequestedRevision,
            CatalogOrigin = selected.CatalogOrigin,
            FileOrigin = fileOrigin
        };
        Context.CheckIdentity(selected.RegistryUri);
        _objects.Add("registry.json", root);
        _allocations.Add("registry.json", new("registry", "/", "registry.json", 0, rootHash));
    }

    /// <summary>Gets the selected source/revision and exact root-byte hash without asserting publisher authenticity.</summary>
    public NativeRegistryContext Context { get; }
    /// <summary>Gets the captured, enabled capabilities of this source view.</summary>
    public JsonElement Capabilities => _root.Entity.GetProperty("capabilities");
    /// <summary>Gets the captured effective model, retaining shared Resource type identities.</summary>
    public RegistryModel Model => _model;

    /// <summary>Captures registry.json once and compiles only its captured, include-resolved model material.</summary>
    public static ValueTask<DirectoryMapping> OpenAsync(IDocumentTreeReader reader,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        OpenCoreAsync(reader, budget ?? new(), null, cancellationToken);

    private static async ValueTask<DirectoryMapping> OpenCoreAsync(IDocumentTreeReader reader,
        FederationReadBudget budget, Dictionary<string, byte[]>? publicationFiles, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var selected = reader.Context;
        var fileOrigin = selected.FileOriginFor("document-tree");
        budget.ChargeSource();
        var bytes = await ReadBytesAsync(reader, selected, "registry.json", budget, true, cancellationToken).ConfigureAwait(false);
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (selected.RootSha256 is not null && selected.RootSha256 != digest)
        {
            throw new FederationException(FederationErrorCode.IntegrityError, "The root bytes do not match the selected root commitment.");
        }
        fileOrigin = selected.FileOriginFor("document-tree", digest);

        var data = FederationJson.Parse(bytes, budget, cancellationToken);
        var root = DocumentTreeFormat.Parse(data, null, budget, cancellationToken);
        ChargeInlineObjects(data, budget, cancellationToken);
        CapturedCapabilityValidation.Validate(FederationJson.Required(root.Entity, "capabilities"), budget, cancellationToken);
        var source = FederationJson.Required(root.Entity, "modelsource");
        var hasIncludes = ContainsIncludes(source);
        var resolved = data.TryGetProperty("resolvedmodelsource", out var value) ? value : default;
        if (hasIncludes && (resolved.ValueKind != JsonValueKind.Object || !data.TryGetProperty("modelbase", out _)))
        {
            throw FederationJson.Invalid("Captured includes require a resolved model source and explicit original base.");
        }

        RegistryModel model;
        try
        {
            var limits = new RegistryJsonLimits
            {
                MaxBytes = budget.Limits.MaxObjectBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Max(1, Math.Min(int.MaxValue, budget.Limits.MaxWork - budget.Work)),
            };
            var options = new RegistryModelCompilationOptions
            {
                SourceUri = data.TryGetProperty("modelbase", out var modelBase)
                    ? FederationJson.WithoutFragment(FederationJson.AbsoluteUri(modelBase.GetString()!)) : null,
                MaxIncludeDocuments = 0,
                MaxIncludeDepth = Math.Min(32, budget.Limits.MaxDepth),
                MaxResourceImportDepth = Math.Min(64, budget.Limits.MaxDepth),
                MaxExpandedNodes = limits.MaxNodes,
                JsonLimits = limits,
                ChargeWork = count =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork(count);
                },
            };
            model = RegistryModel.CompileCaptured(RegistryJson.FromElement(source, limits),
                RegistryJson.FromElement(resolved.ValueKind == JsonValueKind.Undefined ? source : resolved, limits),
                options, cancellationToken);
            FederationJson.CountWork(model.EffectiveModel.RootElement, budget, cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }

        if (root.Entity.TryGetProperty("model", out var full) &&
            !FederationJson.EqualBounded(full, model.EffectiveModel.RootElement, budget, cancellationToken))
        {
            throw FederationJson.Invalid("Captured full model contradicts the effective model.");
        }

        root = DocumentTreeFormat.Parse(data, model, budget, cancellationToken);
        var validation = new DocumentTreeModelValidation(model, budget);
        validation.Validate(root, cancellationToken);
        publicationFiles?.Add("registry.json", bytes);
        var mapping = new DirectoryMapping(reader, selected, budget, root, model, digest, validation, fileOrigin)
        {
            _publicationFiles = publicationFiles
        };
        await mapping.ValidateContentsAsync(root, cancellationToken).ConfigureAwait(false);
        return mapping;
    }

    /// <summary>Reads an exact entity, complete collection, document, model, or capabilities without implicit external acquisition.</summary>
    public async ValueTask<FederationReadResult> ReadAsync(
        FederationReadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Enter();

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckContext();
            Context.CheckIdentity(request.ExpectedRegistryUri);
            if (request.Representation != FederationRepresentation.DocumentView)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation, "Directory mappings do not invent an HTTP API view.");
            }

            if (request.Operation == FederationOperation.Model)
            {
                var interpreted = _root.Entity.TryGetProperty("model", out var fullModel)
                    ? fullModel : _model.EffectiveModel.RootElement;
                var source = _root.Entity.GetProperty("modelsource");
                FederationJson.CountWork(interpreted, _budget, cancellationToken);
                FederationJson.CountWork(source, _budget, cancellationToken);
                var result = new JsonObject { ["model"] = Copy(interpreted), ["modelsource"] = Copy(source) };

                foreach (var name in new[] { "resolvedmodelsource", "modelbase" })
                {
                    if (_root.Data.TryGetProperty(name, out var value))
                    {
                        FederationJson.CountWork(value, _budget, cancellationToken);
                        result[name] = Copy(value);
                    }
                }

                return Metadata("/", result, cancellationToken);
            }

            if (request.Operation == FederationOperation.Capabilities)
            {
                return Metadata("/", Copy(_root.Entity.GetProperty("capabilities")).AsObject(), cancellationToken);
            }

            if (request.Parts.Length >= 3)
            {
                var resource = DocumentTreeFormat.Resource(_model, request.Parts);
                if (request.Operation == FederationOperation.Document && !resource.HasDocument)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation, "This Resource type has no domain Document.");
                }
            }
            else if (request.Parts.Length > 0)
            {
                DocumentTreeFormat.Group(_model, request.Parts);
            }

            if (request.Operation == FederationOperation.Document)
            {
                return await ReadDocumentAsync(request.Target, false, cancellationToken).ConfigureAwait(false);
            }

            var item = await LocateAsync(request.Target, cancellationToken,
                request.Operation == FederationOperation.Collection).ConfigureAwait(false);
            if (request.Operation == FederationOperation.Collection)
            {
                if (request.Selector is null && request.Parts.Length != 5)
                {
                    return await CollectionResultAsync(item, null, cancellationToken).ConfigureAwait(false);
                }
                var members = await CollectionMembersAsync(item, cancellationToken).ConfigureAwait(false);
                if (request.Parts.Length == 5)
                {
                    var owner = await LocateAsync(DocumentTreeFormat.XidPath(request.Parts.Take(4)), cancellationToken).ConfigureAwait(false);
                    var state = await VersionStateAsync(owner, item, cancellationToken).ConfigureAwait(false);
                    await ValidateVersionSetAsync(state, members, cancellationToken).ConfigureAwait(false);
                }
                if (request.Selector is { } selector)
                {
                    TreeObject? match = null;
                    var ambiguous = false;
                    foreach (var member in members)
                    {
                        var effective = await EffectiveLabelsAsync(member, cancellationToken).ConfigureAwait(false);
                        if (selector.Matches(effective, _budget, cancellationToken))
                        {
                            ambiguous |= match is not null;
                            match = member;
                        }
                    }

                    if (match is not { } selected || ambiguous)
                    {
                        throw new FederationException(ambiguous ? FederationErrorCode.Ambiguous : FederationErrorCode.NotFound,
                            "The complete collection did not have exactly one literal-label match.");
                    }

                    item = selected;
                }
                else
                {
                    return await CollectionResultAsync(item, members, cancellationToken).ConfigureAwait(false);
                }
            }

            var envelope = new JsonObject
            {
                ["kind"] = item.Kind,
                ["entity"] = await MaterializeAsync(item, "/entity", 1, cancellationToken).ConfigureAwait(false)
            };
            if (item.Kind == "meta" && !item.Entity.TryGetProperty("xref", out _))
            {
                var resourceXid = DocumentTreeFormat.XidPath(FederationSyntax.Xid(item.Xid).Take(4));
                var id = FederationJson.String(item.Entity, "defaultversionid");
                var version = await LocateAsync(resourceXid + "/versions/" + Uri.EscapeDataString(id), cancellationToken).ConfigureAwait(false);
                envelope["related"] = new JsonObject
                {
                    ["defaultversion"] = await MaterializeAsync(version, "/related/defaultversion", 1, cancellationToken).ConfigureAwait(false)
                };
                envelope["entity"]!["defaultversionurl"] = "#/related/defaultversion";
            }

            if (item.Kind == "registry")
            {
                envelope["snapshot"] = Copy(_root.Data.GetProperty("snapshot"));
                if (_root.Data.TryGetProperty("source", out var source))
                {
                    envelope["source"] = Copy(source);
                }
            }

            CheckContext();
            return Metadata(item.Xid, envelope, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref _reading, 0);
        }
    }

    private async ValueTask<FederationReadResult> CollectionResultAsync(TreeObject collection,
        List<TreeObject>? validatedMembers, CancellationToken token)
    {
        var buffer = new BoundedJsonBufferWriter(_budget.Limits.MaxResultBytes);
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 256 });
        try
        {
            writer.WriteStartObject();
            writer.WriteString("kind", "collection");
            writer.WriteString("xid", collection.Xid);
            writer.WriteBoolean("complete", true);
            writer.WriteStartObject("entities");
            writer.Flush();
            _budget.CheckResultBytes(writer.BytesCommitted + 2);
            for (var index = 0; index < collection.Children.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var child = collection.Children[index];
                var id = FederationSyntax.Xid(child.Xid)[^1];
                writer.WritePropertyName(id);
                writer.Flush();
                _budget.CheckResultBytes(writer.BytesCommitted + 4); // Empty member object and both closing braces.
                var member = validatedMembers is null
                    ? await LoadAsync(child, token).ConfigureAwait(false) : validatedMembers[index];
                var entity = await MaterializeAsync(member, "/entities/" + PointerToken(id), 1, token).ConfigureAwait(false);
                entity.WriteTo(writer);
                writer.Flush();
                _budget.CheckResultBytes(writer.BytesCommitted + 2);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
            CheckContext();
            return Metadata(collection.Xid, RegistryJson.Parse(buffer.WrittenSpan, ResultLimits()), token);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        finally
        {
            writer.Reset();
        }
    }

    private async ValueTask<TreeObject> LocateAsync(string target, CancellationToken cancellationToken, bool collectionTarget = false)
    {
        if (target == "/")
        {
            return _root;
        }

        var parts = FederationSyntax.Xid(target, collectionTarget);
        var current = _root;
        for (var index = 0; index < parts.Length; index += 2)
        {
            _budget.CheckDepth(index + 1);
            if (current.Kind == "resource")
            {
                var meta = await GetMetaAsync(current, cancellationToken).ConfigureAwait(false);
                if (parts[index] == "meta")
                {
                    return meta;
                }

                if (meta.Entity.TryGetProperty("xref", out _))
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "Alias Version metadata is not available in document view.", "cannot_doc_xref");
                }
            }

            var collectionXid = (current.Xid == "/" ? "" : current.Xid) + "/" + Uri.EscapeDataString(parts[index]);
            var reference = current.Children.FirstOrDefault(child => FederationSyntax.SameXid(child.Xid, collectionXid, true))
                ?? throw FederationJson.Invalid("A modeled collection is absent from its parent record.");
            var collection = await LoadAsync(reference, cancellationToken).ConfigureAwait(false);
            if (current.Kind == "resource")
            {
                await ValidateDefaultAsync(current, collection, cancellationToken).ConfigureAwait(false);
            }

            if (index + 1 == parts.Length)
            {
                return collection;
            }

            var childXid = collectionXid + "/" + Uri.EscapeDataString(parts[index + 1]);
            var child = collection.Children.FirstOrDefault(entry => FederationSyntax.SameXid(entry.Xid, childXid))
                ?? throw new FederationException(FederationErrorCode.NotFound, "The requested exact XID is absent.");
            var parent = current;
            current = await LoadAsync(child, cancellationToken).ConfigureAwait(false);
            if (current.Kind == "version")
            {
                await ValidateSelectedVersionAsync(parent, collection, current, cancellationToken).ConfigureAwait(false);
            }
        }

        return current;
    }

    private async ValueTask<TreeObject> GetMetaAsync(TreeObject resource, CancellationToken cancellationToken)
    {
        var meta = await LoadAsync(resource.Meta ?? throw FederationJson.Invalid("Resource Meta is absent."),
            cancellationToken).ConfigureAwait(false);
        var alias = meta.Entity.TryGetProperty("xref", out _);
        if (resource.Children.Count != (alias ? 0 : 1))
        {
            throw FederationJson.Invalid("Resource Version containment contradicts its alias state.");
        }

        return meta;
    }

    private async ValueTask ValidateDefaultAsync(TreeObject resource, TreeObject versions, CancellationToken cancellationToken)
    {
        await VersionStateAsync(resource, versions, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<List<TreeObject>> CollectionMembersAsync(TreeObject collection, CancellationToken cancellationToken)
    {
        var result = new List<TreeObject>();
        foreach (var child in collection.Children)
        {
            result.Add(await LoadAsync(child, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    private async ValueTask<JsonElement> EffectiveLabelsAsync(TreeObject item, CancellationToken cancellationToken)
    {
        if (item.Kind == "resource")
        {
            var meta = await GetMetaAsync(item, cancellationToken).ConfigureAwait(false);
            if (meta.Entity.TryGetProperty("xref", out var alias))
            {
                var source = item;
                try
                {
                    item = await LocateAsync(alias.GetString()!, cancellationToken).ConfigureAwait(false);
                }
                catch (FederationException exception) when (exception.Code == FederationErrorCode.NotFound)
                {
                    return default;
                }

                meta = await GetMetaAsync(item, cancellationToken).ConfigureAwait(false);
                if (meta.Entity.TryGetProperty("xref", out _))
                {
                    return default;
                }
                await ValidateApiAliasAsync(source, item, cancellationToken).ConfigureAwait(false);
                await ValidateAliasConstraintsAsync(source, item, cancellationToken).ConfigureAwait(false);
            }

            item = await LocateAsync(item.Xid + "/versions/" +
                Uri.EscapeDataString(FederationJson.String(meta.Entity, "defaultversionid")), cancellationToken).ConfigureAwait(false);
        }

        return item.Entity.TryGetProperty("labels", out var labels) ? labels : default;
    }

    private async ValueTask<FederationReadResult> ReadDocumentAsync(
        string target, bool followedAlias, CancellationToken cancellationToken)
    {
        var parts = FederationSyntax.Xid(target);
        var resourceXid = DocumentTreeFormat.XidPath(parts.Take(4));
        var resource = await LocateAsync(resourceXid, cancellationToken).ConfigureAwait(false);
        var meta = await GetMetaAsync(resource, cancellationToken).ConfigureAwait(false);
        if (meta.Entity.TryGetProperty("xref", out var reference))
        {
            if (followedAlias)
            {
                throw new FederationException(FederationErrorCode.NotFound, "A second alias hop has no retrievable Document.");
            }

            var referenced = await LocateAsync(reference.GetString()!, cancellationToken).ConfigureAwait(false);
            await ValidateApiAliasAsync(resource, referenced, cancellationToken).ConfigureAwait(false);
            await ValidateAliasConstraintsAsync(resource, referenced, cancellationToken).ConfigureAwait(false);
            var next = reference.GetString()! + (parts.Length == 6 ? "/versions/" + Uri.EscapeDataString(parts[5]) : "");
            return await ReadDocumentAsync(next, true, cancellationToken).ConfigureAwait(false);
        }

        var versionXid = parts.Length == 6 ? target : resourceXid + "/versions/" +
            Uri.EscapeDataString(FederationJson.String(meta.Entity, "defaultversionid"));
        var version = await LocateAsync(versionXid, cancellationToken).ConfigureAwait(false);
        var descriptor = version.Data.GetProperty("document");
        var kind = FederationJson.String(descriptor, "kind");
        if (kind == "none")
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "The Version has no Document by model.");
        }

        if (kind == "external")
        {
            return FederationReadResult.FromExternalDocument(version.Xid, Context, descriptor);
        }

        var document = DocumentTreeFormat.LocalDocument(descriptor, version.Xid);
        _budget.CheckResultBytes(document.Size);
        var bytes = await LoadDocumentAsync(document, cancellationToken).ConfigureAwait(false);
        string? Field(string name) => descriptor.TryGetProperty(name, out var value) ? value.GetString() : null;
        var contentType = version.Entity.TryGetProperty("contenttype", out var content) ? content.GetString() : null;
        return FederationReadResult.FromDocument(version.Xid, Context, new FederationDocument(bytes,
            contentType ?? "application/octet-stream", Field("base"), Field("origin")));
    }

    private async ValueTask<JsonObject> MaterializeAsync(
        TreeObject item, string pointer, int depth, CancellationToken cancellationToken)
    {
        _budget.CheckDepth(depth);
        _budget.ChargeWork();
        cancellationToken.ThrowIfCancellationRequested();
        var entity = Copy(item.Entity).AsObject();
        entity["self"] = "#" + pointer;
        if (item.Kind == "version") { entity.Remove("documenturl"); }
        if (item.Kind == "resource")
        {
            var meta = await GetMetaAsync(item, cancellationToken).ConfigureAwait(false);
            entity["meta"] = await MaterializeAsync(meta, pointer + "/meta", depth + 1, cancellationToken).ConfigureAwait(false);
            entity["metaurl"] = "#" + pointer + "/meta";
            if (meta.Entity.TryGetProperty("xref", out _))
            {
                return entity;
            }

            var defaultId = FederationJson.String(meta.Entity, "defaultversionid");
            entity["meta"]!["defaultversionurl"] = "#" + pointer + "/versions/" + PointerToken(defaultId);
        }

        foreach (var child in item.Children)
        {
            var collection = await LoadAsync(child, cancellationToken).ConfigureAwait(false);
            if (item.Kind == "resource")
            {
                await ValidateDefaultAsync(item, collection, cancellationToken).ConfigureAwait(false);
            }

            var name = FederationSyntax.Xid(collection.Xid, true)[^1];
            var collectionPointer = pointer + "/" + PointerToken(name);
            var map = new JsonObject();
            var members = await CollectionMembersAsync(collection, cancellationToken).ConfigureAwait(false);
            if (item.Kind == "resource")
            {
                var state = await VersionStateAsync(item, collection, cancellationToken).ConfigureAwait(false);
                await ValidateVersionSetAsync(state, members, cancellationToken).ConfigureAwait(false);
            }
            foreach (var value in members)
            {
                var id = FederationSyntax.Xid(value.Xid)[^1];
                map[id] = await MaterializeAsync(value, collectionPointer + "/" + PointerToken(id),
                    depth + 1, cancellationToken).ConfigureAwait(false);
            }

            entity[name] = map;
            entity[name + "url"] = "#" + collectionPointer;
            entity[name + "count"] = map.Count;
        }

        return entity;
    }

    private async ValueTask<TreeObject> LoadAsync(TreeReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JsonElement data;
        var inlineDepth = 0;
        if (reference is TreeInlineReference inline)
        {
            CheckContext();
            _budget.CheckDepth(inline.Depth);
            if (_inlineObjects.TryGetValue(inline, out var cached))
            {
                return cached;
            }
            if (FederationJson.String(inline.Content, "format") != "xregistry-document-tree" ||
                FederationJson.String(inline.Content, "formatversion") != "1")
            {
                throw FederationJson.Invalid("An inline object must use its containing object's format and version.");
            }
            data = inline.Content;
            inlineDepth = inline.Depth;
        }
        else if (reference is TreeFileReference file)
        {
            _budget.CheckObjectBytes(file.Size);
            Register(file);
            if (_objects.TryGetValue(file.Href, out var cached))
            {
                CheckContext();
                return cached;
            }
            var bytes = await ReadBytesAsync(_reader, _selectedContext, file.Href, _budget, false, cancellationToken,
                file.Size).ConfigureAwait(false);
            Verify(file, bytes);
            _publicationFiles?.Add(file.Href, bytes);
            data = FederationJson.Parse(bytes, _budget, cancellationToken);
            ChargeInlineObjects(data, _budget, cancellationToken);
        }
        else
        {
            throw FederationJson.Invalid("Unknown mapping reference form.");
        }

        var result = DocumentTreeFormat.Parse(data, _model, _budget, cancellationToken, inlineDepth);
        if (result.Kind != reference.Kind ||
            !FederationSyntax.SameXid(result.Xid, reference.Xid, reference.Kind == "collection"))
        {
            throw FederationJson.Invalid("A referenced object's kind or XID disagrees with its descriptor.");
        }
        if (result.Kind == "version" && FederationJson.String(result.Data.GetProperty("document"), "kind") == "external" &&
            FederationJson.String(_root.Data.GetProperty("snapshot"), "completeness") == "offline-complete")
        {
            throw FederationJson.Invalid("An offline-complete snapshot contains an external-only Document.");
        }

        _modelValidation.Validate(result, cancellationToken);
        await ValidateContentsAsync(result, cancellationToken).ConfigureAwait(false);
        if (reference is TreeInlineReference inlineReference)
        {
            _inlineObjects.Add(inlineReference, result);
        }
        else if (reference is TreeFileReference fileReference)
        {
            _objects.Add(fileReference.Href, result);
        }
        return result;
    }

    private async ValueTask ValidateContentsAsync(TreeObject item, CancellationToken token)
    {
        if (item.Kind == "version")
        {
            var descriptor = item.Data.GetProperty("document");
            if (FederationJson.String(descriptor, "kind") == "local")
            {
                Register(DocumentTreeFormat.LocalDocument(descriptor, item.Xid));
            }
            return;
        }
        if (item.Meta is TreeFileReference fileMeta) { Register(fileMeta); }
        else if (item.Meta is TreeInlineReference) { await GetMetaAsync(item, token).ConfigureAwait(false); }
        foreach (var reference in item.Children)
        {
            token.ThrowIfCancellationRequested();
            if (reference is TreeFileReference file)
            {
                Register(file);
                continue;
            }
            var child = await LoadAsync(reference, token).ConfigureAwait(false);
            if (item.Kind == "resource" && item.Meta is TreeInlineReference)
            {
                var state = await VersionStateAsync(item, child, token).ConfigureAwait(false);
                var versions = new List<TreeObject>();
                foreach (var entry in child.Children.OfType<TreeInlineReference>())
                {
                    var version = _inlineObjects[entry];
                    CheckDefault(state.Meta, version);
                    if (!state.Entries.ContainsKey(FederationJson.String(version.Entity, "ancestorid")))
                    {
                        throw FederationJson.Invalid("Captured Version ancestry names an absent Version.");
                    }
                    versions.Add(version);
                }
                if (versions.Count == child.Children.Count)
                {
                    await ValidateVersionSetAsync(state, versions, token).ConfigureAwait(false);
                }
            }
        }
    }

    private async ValueTask<byte[]> LoadDocumentAsync(TreeFileReference reference, CancellationToken cancellationToken)
    {
        _budget.CheckObjectBytes(reference.Size);
        Register(reference);
        if (_documents.TryGetValue(reference.Href, out var cached))
        {
            CheckContext();
            return cached;
        }

        var bytes = await ReadBytesAsync(_reader, _selectedContext, reference.Href, _budget, false, cancellationToken,
            reference.Size).ConfigureAwait(false);
        Verify(reference, bytes);
        _publicationFiles?.Add(reference.Href, bytes);
        _documents.Add(reference.Href, bytes);
        return bytes;
    }

    private void Register(TreeFileReference reference)
    {
        var key = RegistryCaseFolding.Fold(reference.Href);
        if (_allocations.TryGetValue(key, out var prior))
        {
            if (prior.Href != reference.Href || prior.Size != reference.Size || prior.Sha256 != reference.Sha256 ||
                prior.Kind != reference.Kind || reference.Kind != "document" &&
                !FederationSyntax.SameXid(prior.Xid, reference.Xid, reference.Kind == "collection"))
            {
                throw FederationJson.Invalid("One storage path has conflicting byte, role, case, or entity allocations.");
            }
        }
        else
        {
            _allocations.Add(key, reference);
        }
    }

    private static async ValueTask<byte[]> ReadBytesAsync(
        IDocumentTreeReader reader, NativeRegistryContext context, string path, FederationReadBudget budget,
        bool root, CancellationToken cancellationToken, long? expectedSize = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reader.Context != context)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The selected source context changed.");
        }

        if (expectedSize is { } declaredSize) { budget.CheckRemainingBytes(declaredSize); }
        budget.ChargeRequest();
        budget.ChargeObject();
        var maximumBytes = expectedSize ?? budget.Limits.MaxObjectBytes;
        var bytes = new ArrayBufferWriter<byte>();
        var stream = await reader.OpenReadAsync(path, cancellationToken).ConfigureAwait(false);
        Exception? readFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stream is null)
            {
                throw new FederationException(root ? FederationErrorCode.NotFound : FederationErrorCode.InvalidPackage,
                    root ? "The mapping root is absent." : "A referenced mapping object is missing.");
            }

            while (true)
            {
                var remaining = Math.Min(maximumBytes - bytes.WrittenCount, budget.RemainingBytes);
                var next = (int)Math.Clamp(remaining, 1, 8192);
                var count = await stream.ReadAsync(bytes.GetMemory(next)[..next], cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0)
                {
                    break;
                }

                budget.CheckObjectBytes((long)bytes.WrittenCount + count);
                budget.ChargeBytes(count);
                if (expectedSize is { } size && (long)bytes.WrittenCount + count > size)
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "A mapping object exceeds its declared size.");
                }
                bytes.Advance(count);
            }
        }
        catch (Exception failure)
        {
            readFailure = failure;
            throw;
        }
        finally
        {
            try { stream?.Dispose(); }
            catch (Exception closeFailure) when (readFailure is not null)
            {
                readFailure.Data["DirectoryMapping.StreamDisposeFailure"] = closeFailure;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (reader.Context != context)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The selected source changed during a read.");
        }

        return bytes.WrittenSpan.ToArray();
    }

    private static void Verify(TreeFileReference reference, byte[] bytes)
    {
        if (bytes.LongLength != reference.Size ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), reference.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new FederationException(FederationErrorCode.IntegrityError, "An object's exact size or SHA-256 differs from its descriptor.");
        }
    }

    private static void ChargeInlineObjects(JsonElement data, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        Visit(data, 0);

        void Visit(JsonElement value, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.ValueKind != JsonValueKind.Object) { return; }
            foreach (var name in new[] { "collections", "entries" })
            {
                if (value.TryGetProperty(name, out var references) && references.ValueKind == JsonValueKind.Array)
                {
                    foreach (var reference in references.EnumerateArray()) { Reference(reference, depth); }
                }
            }
            if (value.TryGetProperty("meta", out var meta)) { Reference(meta, depth); }
        }

        void Reference(JsonElement reference, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference.ValueKind != JsonValueKind.Object ||
                !reference.TryGetProperty("inline", out var inline) || inline.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            budget.CheckDepth(depth + 1);
            budget.ChargeObject();
            budget.ChargeWork();
            Visit(inline, depth + 1);
        }
    }

    private FederationReadResult Metadata(string xid, JsonObject value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Metadata(xid, RegistryJson.Create(writer => value.WriteTo(writer), ResultLimits()), cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
    }

    private FederationReadResult Metadata(string xid, RegistryJson owned, CancellationToken token)
    {
        FederationJson.CountWork(owned.RootElement, _budget, token);
        return FederationReadResult.FromMetadata(xid, Context, owned.RootElement);
    }

    private RegistryJsonLimits ResultLimits() => new()
    {
        MaxBytes = _budget.Limits.MaxResultBytes,
        MaxDepth = _budget.Limits.MaxJsonDepth,
        MaxNodes = (int)Math.Max(1, Math.Min(int.MaxValue, _budget.Limits.MaxWork - _budget.Work)),
    };

    private void CheckContext()
    {
        if (_reader.Context != _selectedContext)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The selected source context changed.");
        }
    }

    private void Enter()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            throw new InvalidOperationException("A directory-mapping session permits only one active read.");
        }
    }

    private static JsonNode Copy(JsonElement value) => FederationJson.Materialize(value)!;
    private static string PointerToken(string value) => Uri.EscapeDataString(value.Replace("~", "~0", StringComparison.Ordinal)
        .Replace("/", "~1", StringComparison.Ordinal));

    private static bool ContainsIncludes(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(property =>
            property.Name is "$include" or "$includes" || ContainsIncludes(property.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(ContainsIncludes),
        _ => false
    };

    /// <summary>Releases cached bytes without disposing the caller's reader or invalidating detached results.</summary>
    public ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _reading) != 0)
        {
            throw new InvalidOperationException("Complete or cancel the active read before disposing this session.");
        }

        _disposed = true;
        _objects.Clear();
        _inlineObjects.Clear();
        _documents.Clear();
        _versionStates.Clear();
        _matchingAttributes.Clear();
        _validatedApiAliases.Clear();
        _validatedAliasConstraints.Clear();
        _modelValidation.Clear();
        _allocations.Clear();
        return ValueTask.CompletedTask;
    }
}
