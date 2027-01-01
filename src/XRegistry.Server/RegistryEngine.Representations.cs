// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Http;
using XRegistry.Models;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private RegistryJson DefaultCapabilities()
    {
        var mutable = !IsReadOnly;
        var available = new JsonObject
        {
            ["capabilities"] = new JsonObject { ["mutable"] = mutable && _options.AllowCapabilityUpdates },
            ["capabilitiesoffered"] = new JsonObject { ["mutable"] = false },
            ["entities"] = new JsonObject { ["mutable"] = mutable },
            ["export"] = new JsonObject { ["mutable"] = false },
            ["model"] = new JsonObject { ["mutable"] = false },
            ["modelsource"] = new JsonObject { ["mutable"] = mutable }
        };
        return ServerJson.Own(new JsonObject
        {
            ["available"] = available,
            ["events"] = new JsonObject(),
            ["flags"] = JsonNode.Parse("""["binary","collections","epoch","filter","ignore","inline","setdefaultversionid","sort","specversion"]"""),
            ["formats"] = new JsonArray((_options.ResourceValidator?.Formats ?? []).Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["compatibilities"] = CompatibilityCapabilities(),
            ["ignores"] = new JsonArray(RequestFlags.IgnoreValues.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            ["mutable"] = new JsonArray(),
            ["pagination"] = false,
            ["shortself"] = false,
            ["specversions"] = JsonNode.Parse("""["1.0-rc4"]"""),
            ["versionmodes"] = JsonNode.Parse("""["manual","createdat","modifiedat","semver"]""")
        }, Limits.Json);
    }

    private JsonObject CompatibilityCapabilities()
    {
        var result = new JsonObject();
        if (_options.ResourceValidator is { } validator)
        {
            foreach (var format in validator.Compatibilities)
            {
                result[format.Key] = new JsonArray(format.Value.Select(static value => (JsonNode?)JsonValue.Create(value)).ToArray());
            }
        }

        return result;
    }

    private RegistryJson Offered()
    {
        var result = new JsonObject();
        foreach (var property in ServerJson.Object(DefaultCapabilities()))
        {
            result[property.Key] = Offer(property.Value!);
        }

        result["flags"]!["enum"]!.AsArray().Add((JsonNode?)JsonValue.Create("limit"));
        result["pagination"]!["enum"] = JsonNode.Parse("[false,true]");
        result["shortself"]!["enum"] = JsonNode.Parse(SupportsShortSelf ? "[false,true]" : "[false]");
        if (!IsReadOnly)
        {
            if (_options.AllowCapabilityUpdates)
            {
                result["available"]!["attributes"]!["capabilities"]!["attributes"]!["mutable"]!["enum"] = JsonNode.Parse("[false,true]");
            }
            result["available"]!["attributes"]!["entities"]!["attributes"]!["mutable"]!["enum"] = JsonNode.Parse("[false,true]");
            result["available"]!["attributes"]!["modelsource"]!["attributes"]!["mutable"]!["enum"] = JsonNode.Parse("[false,true]");
        }

        return ServerJson.Own(result, Limits.Json);
        static JsonObject Offer(JsonNode value)
        {
            if (value is JsonObject obj)
            {
                var attributes = new JsonObject();
                foreach (var property in obj)
                {
                    attributes[property.Key] = Offer(property.Value!);
                }

                return new JsonObject { ["type"] = "object", ["attributes"] = attributes };
            }

            if (value is JsonArray array)
            {
                return new JsonObject { ["type"] = "array", ["item"] = new JsonObject { ["type"] = "string" }, ["enum"] = array.DeepClone() };
            }

            return new JsonObject { ["type"] = "boolean", ["enum"] = new JsonArray(value.DeepClone()) };
        }
    }

    private sealed partial class Request
    {
        private readonly Dictionary<string, List<Entity>> _visible = new(StringComparer.Ordinal);
        private readonly Dictionary<JsonNode, long> _responseSizes = new(ReferenceEqualityComparer.Instance);
        private Entity? _separateResponseVersion;
        private RegistryJson? _prunedMetadata;
        private Dictionary<string, InlinedRegistryDocument>? _inlinedDocuments;
        private List<NestedDescriptorMetadata>? _nestedDescriptors;

        private async ValueTask<RegistryResult> RenderAsync()
        {
            // An immediately pruned Version has no representation to return for the successful write.
            if (_operation.Action == RegistryAction.Delete ||
                _responsePath.Kind == RegistryPathKind.Version && WasDeleted(ServerJson.Key(_responsePath)))
            {
                await InitializeQueryAsync(_responsePath, validateOnly: true).ConfigureAwait(false);
                return new(RegistryResultKind.NoContent, _responsePath);
            }

            var path = _responsePath.Kind == RegistryPathKind.Export ? RegistryPath.Parse("/") : _responsePath;
            await InitializeQueryAsync(path).ConfigureAwait(false);
            JsonObject output;
            RegistryResourceDefinition? resource = path.ResourceType is null ? null : ResourceDefinition(path);
            var isDocument = path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version && resource!.HasDocument &&
                !path.HasView && (!_flags.Doc || _context.SeparateDocumentResponse);
            if (isDocument && _context.SeparateDocumentResponse)
            {
                _separateResponseVersion = await VersionForReadAsync(path).ConfigureAwait(false);
            }
            switch (path.Kind)
            {
                case RegistryPathKind.Model:
                    output = ServerJson.Object(_model.EffectiveModel);
                    break;
                case RegistryPathKind.ModelSource:
                    output = ServerJson.Object(_modelSource);
                    break;
                case RegistryPathKind.Capabilities:
                    output = ServerJson.Object(ProjectCapabilities(_capabilities.Metadata));
                    break;
                case RegistryPathKind.CapabilitiesOffered:
                    output = ServerJson.Object(ProjectCapabilities(_engine.Offered(), offered: true));
                    break;
                case RegistryPathKind.Discovery:
                    var peers = _engine._options.DiscoveryRegistries;
                    output = new JsonObject
                    {
                        ["registries"] = peers.Count == 0 ? new JsonArray(JsonValue.Create(NavigationUrl("/"))) :
                            new JsonArray(peers.Select(static peer =>
                                (JsonNode?)JsonValue.Create(peer.OriginalString)).ToArray())
                    };
                    break;
                case RegistryPathKind.GroupCollection:
                case RegistryPathKind.ResourceCollection:
                case RegistryPathKind.VersionCollection:
                    EnsureCollectionExists(path);
                    if (ShouldStartPagination())
                    {
                        return await PreparePageAsync(path).ConfigureAwait(false);
                    }

                    output = await RenderCollectionAsync(path, _flags.Inline, "", Selection()).ConfigureAwait(false);
                    break;
                case RegistryPathKind.Registry or RegistryPathKind.Group when _operation.Action == RegistryAction.Post:
                    output = new JsonObject();
                    var input = _ownerPostCollections ??
                        throw new InvalidOperationException("The processed owner POST collections are unavailable.");
                    foreach (var property in input)
                    {
                        var nestedPath = RegistryPath.Parse((path.Kind == RegistryPathKind.Registry ? "" : ServerJson.Key(path)) + "/" + property.Key);
                        output[property.Key] = await RenderCollectionAsync(nestedPath, RequestFlags.Child(_flags.Inline, property.Key),
                            "/" + Pointer(property.Key), Map(property.Value, nestedPath.EscapedPath).Select(static entry => entry.Key).ToHashSet(StringComparer.Ordinal))
                            .ConfigureAwait(false);
                    }
                    break;
                default:
                    output = await RenderEntityAsync(path, _flags.Inline, "").ConfigureAwait(false);
                    break;
            }

            RegistryDocument? document = null;
            RegistryPath? documentVersion = null;
            RegistryDocumentPin? documentPin = null;
            Uri? redirect = null;
            string? authoredRedirect = null;
            if (isDocument)
            {
                Entity? version;
                if (_operation.CaptureLocalDocument)
                {
                    var owner = Require(ResourceKey(path));
                    if (owner.Attributes["xref"] is not null)
                    {
                        throw ServerErrors.Create("unsupported_operation", owner.Key, "A local file cannot follow a cross-reference.");
                    }
                    var exact = RetainedVersion(path) ??
                        throw ServerErrors.Create("not_found", owner.Key, "No usable Version is selected.");
                    await _engine.AuthorizeAsync(_context, RegistryPath.Parse(exact.Key), RegistryAccess.Read, _ct).ConfigureAwait(false);
                    if (exact.VersionIncarnation is null || !exact.HadDocument && exact.DocumentAction != RegistryDocumentAction.Replace ||
                        exact.Attributes[resource!.Singular + "url"] is not null)
                    {
                        throw ServerErrors.Create("unsupported_operation", exact.Key, "A retained local document is required.");
                    }
                    var epoch = ServerJson.Unsigned(exact.Attributes["epoch"]!, exact.Key);
                    if (epoch > uint.MaxValue) { throw ServerErrors.Create("epoch_overflow", exact.Key, "The epoch exceeds UInt32."); }
                    documentPin = new(exact.VersionIncarnation, (uint)epoch, ServerJson.Boolean(owner.Attributes, "readonly"));
                    version = exact;
                }
                else
                {
                    version = _context.SeparateDocumentResponse ? _separateResponseVersion :
                        await VersionForReadAsync(path).ConfigureAwait(false);
                }
                if (version is not null) { documentVersion = RegistryPath.Parse(version.Key); }
                var reference = version is null ? null : ServerJson.Text(version.Attributes, resource!.Singular + "url");
                if (reference is not null && _operation.Action is RegistryAction.Read or RegistryAction.Head)
                {
                    if (UriSyntax.IsReference(reference, out var absolute) && absolute)
                    {
                        authoredRedirect = reference;
                    }
                    else if (_context.RequireAbsoluteDocumentRedirect)
                    {
                        throw ServerErrors.With("invalid_attribute", version!.Key,
                            "A relative Document location cannot be redirected without a trusted request URI.",
                            ("name", resource!.Singular + "url"));
                    }
                    redirect = DocumentReference(version!.Key, reference);
                    await AuthorizeDocumentReferenceAsync(redirect).ConfigureAwait(false);
                }
                else if (reference is null)
                {
                    document = new(version is null ? [] : await ReadResponseDocumentAsync(version).ConfigureAwait(false));
                }
                if (_context.EncodeReadNavigation is null)
                {
                    output["self"] = NavigationAttribute("self", _engine.Url(ServerJson.Key(path)));
                }
            }

            var metadata = ServerJson.Own(output, _engine.Limits.Json with { MaxBytes = _engine.Limits.MaxResponseBytes });
            if (document?.Length > _engine.Limits.MaxResponseBytes)
            {
                throw ServerErrors.Create("too_large", path.EscapedPath, "The response Document exceeds its byte budget.");
            }

            var contentType = isDocument
                ? ServerJson.Text(_separateResponseVersion?.Attributes ?? output, "contenttype")
                : "application/json; charset=utf-8";
            if (document is not null && resource is not null && IsWotResource(resource))
            {
                var wotType = WotMediaType(resource);
                if (!RegistryHeaderMetadata.TryParseConcreteMediaType(contentType, out var suppliedType) ||
                    !string.Equals(suppliedType.MediaType, wotType, StringComparison.OrdinalIgnoreCase))
                {
                    contentType = wotType;
                }
            }

            return new(redirect is null ? RegistryResultKind.Success : RegistryResultKind.SeeOther, _responsePath, metadata)
            {
                Location = redirect,
                AuthoredDocumentRedirect = authoredRedirect,
                Document = document,
                DocumentVersion = documentVersion,
                DocumentPin = documentPin,
                PrunedMetadata = _prunedMetadata,
                ContentLocation = isDocument && path.Kind == RegistryPathKind.Resource &&
                    _operation.Action is RegistryAction.Read or RegistryAction.Head &&
                    ServerJson.Text(output, "versionid") is { } versionId
                    ? new Uri(_engine.Url(ResourceKey(path) + "/versions/" + Uri.EscapeDataString(versionId), redirect is not null))
                    : null,
                InlinedDocuments = _inlinedDocuments?.Values.ToArray() ?? [],
                NestedDescriptors = _nestedDescriptors?.ToArray() ?? [],
                IsDocument = isDocument,
                ContentType = contentType,
                ResourceDefinition = resource
            };
        }

        private HashSet<string>? Selection() =>
            _operation.Action is RegistryAction.Post or RegistryAction.Patch && SubmittedMetadata is not null
                ? ServerJson.Object(SubmittedMetadata).Select(static property => property.Key).ToHashSet(StringComparer.Ordinal) : null;

        private void EnsureCollectionExists(RegistryPath path)
        {
            if (path.Kind == RegistryPathKind.ResourceCollection)
            {
                Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!)));
            }
            else if (path.Kind == RegistryPathKind.VersionCollection)
            {
                var resource = Require(ResourceKey(path));
                if (DocumentView && resource.Attributes["xref"] is not null)
                {
                    throw ServerErrors.Create("cannot_doc_xref", ResourceKey(path), "Cross-reference Versions do not exist in document view.");
                }
            }
        }

        private async ValueTask<List<Entity>> AuthorizedChildrenAsync(string key)
        {
            if (_visible.TryGetValue(key, out var known))
            {
                return known;
            }

            var actualKey = key;
            var collectionPath = RegistryPath.Parse(key);
            if (collectionPath.Kind == RegistryPathKind.VersionCollection)
            {
                var source = Require(ResourceKey(collectionPath));
                if (source.Attributes["xref"] is not null)
                {
                    if (DocumentView)
                    {
                        throw ServerErrors.Create("cannot_doc_xref", ResourceKey(collectionPath), "Cross-reference Versions do not exist in document view.");
                    }

                    var target = await ResolveCrossReferenceAsync(source).ConfigureAwait(false);
                    if (target is null)
                    {
                        return [];
                    }

                    actualKey = target.Key + "/versions";
                }
            }

            var result = new List<Entity>();
            if (_queryBudget is not null && !await CanReadAsync(collectionPath).ConfigureAwait(false))
            {
                return result;
            }

            foreach (var entity in Children(actualKey))
            {
                if (await CanReadAsync(RegistryPath.Parse(entity.Key)).ConfigureAwait(false) &&
                    (actualKey == key || await CanReadAsync(
                        RegistryPath.Parse(key + "/" + entity.Key[(entity.Key.LastIndexOf('/') + 1)..])).ConfigureAwait(false)))
                {
                    if (_queryBudget is not null && RegistryPath.Parse(entity.Key).Kind == RegistryPathKind.Resource &&
                        entity.Attributes["xref"] is null && await VersionForReadAsync(RegistryPath.Parse(entity.Key)).ConfigureAwait(false) is null)
                    {
                        continue;
                    }

                    result.Add(entity);
                }
            }

            _visible.Add(key, result);
            return result;
        }

        private async ValueTask<JsonObject> RenderCollectionAsync(RegistryPath path, IReadOnlyList<string> inline,
            string pointer, HashSet<string>? selected = null)
        {
            var output = new JsonObject();
            long size = 2;
            foreach (var entity in await OrderedChildrenAsync(path, pointer).ConfigureAwait(false))
            {
                Work();
                var childPath = RegistryPath.Parse(entity.Key);
                var id = childPath.Kind switch
                {
                    RegistryPathKind.Group => childPath.GroupId!.Value,
                    RegistryPathKind.Resource => childPath.ResourceId!.Value,
                    _ => childPath.VersionId!.Value
                };
                if (selected is null || selected.Contains(id))
                {
                    childPath = RegistryPath.Parse(ServerJson.Key(path) + "/" + Uri.EscapeDataString(id));
                    if (selected is not null && _ignoredReadonly.Contains(ServerJson.Key(childPath)))
                    {
                        continue;
                    }

                    var child = await RenderEntityAsync(childPath, inline, pointer + "/" + Pointer(id)).ConfigureAwait(false);
                    size += PropertyNameSize(id) + ResponseSize(child) + (output.Count == 0 ? 0 : 1);
                    CheckResponseSize(size);
                    output[id] = child;
                }
            }

            _responseSizes[output] = size;
            return output;
        }

        private async ValueTask<JsonObject> RenderEntityAsync(RegistryPath path, IReadOnlyList<string> inline, string pointer)
        {
            Work();
            var key = ServerJson.Key(path);
            var entity = path.Kind == RegistryPathKind.Version ? await VersionForReadAsync(path).ConfigureAwait(false) ??
                throw ServerErrors.Create("not_found", key, "The requested Version is not accessible.") :
                Require(path.Kind == RegistryPathKind.Meta ? ResourceKey(path) : key);
            var collectionsOnly = _flags.Collections && pointer.Length == 0;
            JsonObject output;
            if (path.Kind is RegistryPathKind.Resource or RegistryPathKind.Meta or RegistryPathKind.Version)
            {
                output = await RenderResourcePartAsync(path, entity, inline, pointer).ConfigureAwait(false);
            }
            else
            {
                output = collectionsOnly ? new JsonObject() : (JsonObject)entity.Attributes.DeepClone();
                var root = path.Kind == RegistryPathKind.Registry;
                var collections = root ? _model.Groups.Keys : _model.Groups[path.GroupType!].Resources.Keys;
                if (!collectionsOnly)
                {
                    output["self"] = NavigationAttribute("self", DocumentView ? Relative(pointer) : EntityUrl(key));
                    output["xid"] = key;
                }
                foreach (var name in collections)
                {
                    var collectionKey = (root ? "" : key) + "/" + name;
                    var included = collectionsOnly || RequestFlags.Includes(inline, name);
                    if (!collectionsOnly)
                    {
                        var count = (await VisibleChildrenAsync(collectionKey).ConfigureAwait(false)).Count;
                        var attribute = name + "url";
                        output[attribute] = NavigationAttribute(attribute, DocumentView && included
                            ? Relative(pointer + "/" + Pointer(name)) : CollectionUrl(collectionKey, count));
                        output[name + "count"] = count;
                    }
                    if (included)
                    {
                        output[name] = await RenderCollectionAsync(RegistryPath.Parse(collectionKey), RequestFlags.Child(inline, name),
                            pointer + "/" + Pointer(name)).ConfigureAwait(false);
                    }
                    else
                    {
                        output.Remove(name);
                    }

                    _responseSizes.Remove(output);
                    _ = ResponseSize(output);
                }

                if (root && !collectionsOnly)
                {
                    foreach (var name in new[] { "model", "modelsource", "capabilities" })
                    {
                        output.Remove(name);
                        if (RequestFlags.Includes(inline, name, configuration: true))
                        {
                            CheckAvailability(RegistryPath.Parse("/" + name), RegistryAction.Read, _capabilities);
                            await RequireReadAsync(RegistryPath.Parse("/" + name)).ConfigureAwait(false);
                            output[name] = JsonObject.Create((name == "model" ? _model.EffectiveModel : name == "modelsource" ?
                                _modelSource : ProjectCapabilities(_capabilities.Metadata)).RootElement);
                        }
                    }
                }
            }

            output.Remove("shortself");
            if (EmitShortSelf && !DocumentView && !collectionsOnly)
            {
                output["shortself"] = ShortSelf(path);
            }

            if (_operation.Path.View == RegistryView.Bare)
            {
                if (path.Kind == RegistryPathKind.Resource && output["meta"] is JsonObject meta)
                {
                    SystemAttributes.PruneBare(_model, RegistryPath.Parse(key + "/meta"), meta, null);
                }
                var removed = pointer.Length == 0 ? new JsonObject() : null;
                SystemAttributes.PruneBare(_model, path, output, removed);
                if (removed is not null)
                {
                    _prunedMetadata = ServerJson.Own(removed, _engine.Limits.Json with { MaxBytes = _engine.Limits.MaxResponseBytes });
                }
            }

            _responseSizes.Remove(output);
            _ = ResponseSize(output);

            if (_context.CaptureNestedDescriptorMetadata && pointer.Length != 0 &&
                path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version &&
                ResourceDefinition(path) is { HasDocument: false } definition &&
                definition.Annotations.ModelCompatibleWith == RegistryDomainRules.DescriptorModelUri)
            {
                (_nestedDescriptors ??= []).Add(new(path, pointer));
            }
            return output;
        }

        private async ValueTask<JsonObject> RenderResourcePartAsync(RegistryPath path, Entity entity,
            IReadOnlyList<string> inline, string pointer)
        {
            var resourceKey = ResourceKey(path);
            var source = Require(resourceKey);
            var resource = source;
            var definition = ResourceDefinition(path);
            if (source.Attributes["xref"] is not null)
            {
                if (DocumentView && path.Kind == RegistryPathKind.Version)
                {
                    throw ServerErrors.Create("cannot_doc_xref", resourceKey, "Cross-reference Versions do not exist in document view.");
                }

                var target = await ResolveCrossReferenceAsync(source).ConfigureAwait(false);
                if (target is null)
                {
                    return DanglingResource(path, source, pointer, RequestFlags.Includes(inline, "meta"));
                }

                resource = target;
            }

            var defaultId = ServerJson.Text(resource.Attributes, "defaultversionid")!;
            var versionsInline = RequestFlags.Includes(inline, "versions");
            if (path.Kind == RegistryPathKind.Meta)
            {
                var meta = (JsonObject)resource.Attributes.DeepClone();
                meta[definition.Singular + "id"] = path.ResourceId!.Value;
                meta["self"] = NavigationAttribute("self", DocumentView ? Relative(pointer) : EntityUrl(resourceKey + "/meta"));
                meta["xid"] = resourceKey + "/meta";
                if (source.Attributes["xref"] is not null)
                {
                    meta["xref"] = source.Attributes["xref"]!.DeepClone();
                    if (DocumentView)
                    {
                        foreach (var attribute in new[]
                        {
                            "epoch", "labels", "createdat", "modifiedat", "readonly", "compatibility", "deprecated",
                            "defaultversionid", "defaultversionurl", "defaultversionsticky"
                        })
                        {
                            meta.Remove(attribute);
                        }
                    }
                }

                if (!DocumentView || source.Attributes["xref"] is null)
                {
                    var versionUrl = EntityUrl(resourceKey + "/versions/" + Uri.EscapeDataString(defaultId), definition.HasDocument);
                    meta["defaultversionurl"] = !DocumentView || pointer.Length == 0
                        ? NavigationAttribute("defaultversionurl", versionUrl) : versionUrl;
                }
                meta.Remove("shortself");
                if (EmitShortSelf && !DocumentView)
                {
                    meta["shortself"] = ShortSelf(path);
                }

                return meta;
            }

            var version = path.Kind == RegistryPathKind.Version ? entity : await VersionForReadAsync(path).ConfigureAwait(false) ??
                throw ServerErrors.Create("forbidden", resourceKey, "The default Version is not accessible.");
            var output = DocumentView && path.Kind == RegistryPathKind.Resource ? new JsonObject() : (JsonObject)version.Attributes.DeepClone();
            ProjectWotDiscovery(output, definition);
            var key = ServerJson.Key(path);
            output[definition.Singular + "id"] = path.ResourceId!.Value;
            output["self"] = NavigationAttribute("self", DocumentView ? Relative(pointer) : EntityUrl(key, definition.HasDocument));
            output["xid"] = key;
            if (!DocumentView || path.Kind == RegistryPathKind.Version)
            {
                output["isdefault"] = Id(version) == defaultId;
                if (DocumentView)
                {
                    output.Remove("formatvalidated");
                    output.Remove("formatvalidatedreason");
                    output.Remove("compatibilityvalidated");
                    output.Remove("compatibilityvalidatedreason");
                }

                if (definition.HasDocument)
                {
                    if (!DocumentView)
                    {
                        output["documenturl"] = NavigationAttribute("documenturl",
                            ServerJson.Text(version.Attributes, definition.Singular + "url") ??
                            _context.EncodeDocumentNavigation?.Invoke(RegistryPath.Parse(key)) ?? NavigationUrl(key));
                    }
                    output.Remove(definition.Singular);
                    output.Remove(definition.Singular + "base64");
                    if (ReferenceEquals(version, _separateResponseVersion))
                    {
                        output.Remove(definition.Singular + "url");
                    }
                    else if (RequestFlags.Includes(inline, definition.Singular))
                    {
                        await InlineDocumentAsync(output, version, definition).ConfigureAwait(false);
                    }
                }
            }

            if (path.Kind == RegistryPathKind.Resource)
            {
                var metaInline = RequestFlags.Includes(inline, "meta");
                output["metaurl"] = NavigationAttribute("metaurl",
                    DocumentView && metaInline ? Relative(pointer + "/meta") : NavigationUrl(resourceKey + "/meta"));
                var visibleVersions = await VisibleChildrenAsync(resourceKey + "/versions").ConfigureAwait(false);
                var count = visibleVersions.Count;
                output["versionsurl"] = NavigationAttribute("versionsurl",
                    DocumentView && versionsInline ? Relative(pointer + "/versions") : CollectionUrl(resourceKey + "/versions", count));
                output["versionscount"] = count;
                if (metaInline)
                {
                    await RequireReadAsync(RegistryPath.Parse(resourceKey + "/meta")).ConfigureAwait(false);
                    var meta = await RenderResourcePartAsync(RegistryPath.Parse(resourceKey + "/meta"), resource, [], pointer + "/meta")
                        .ConfigureAwait(false);
                    if (DocumentView && versionsInline && visibleVersions.Any(version => Id(version) == defaultId))
                    {
                        meta["defaultversionurl"] = NavigationAttribute("defaultversionurl",
                            Relative(pointer + "/versions/" + Pointer(defaultId)));
                    }
                    else if (DocumentView && ServerJson.Text(meta, "defaultversionurl") is { } versionUrl)
                    {
                        _ = NavigationAttribute("defaultversionurl", versionUrl);
                    }

                    output["meta"] = meta;
                }

                if (versionsInline)
                {
                    output["versions"] = await RenderCollectionAsync(RegistryPath.Parse(resourceKey + "/versions"),
                        RequestFlags.Child(inline, "versions"), pointer + "/versions").ConfigureAwait(false);
                }
            }

            return output;
        }

        private async ValueTask<byte[]> ReadDocumentAsync(Entity version, CancellationToken? cancellationToken = null)
        {
            var token = cancellationToken ?? _queryBudget?.Shared.CancellationToken ?? _ct;
            try
            {
                token.ThrowIfCancellationRequested();
                if (version.Document is not null)
                {
                    return version.Document;
                }

                if (!version.HadDocument)
                {
                    throw new InvalidDataException("The stored document-bearing Version has no Document.");
                }

                using var stream = _snapshot.OpenDocument(version.Key, token);
                version.Document = await BoundedContent.ReadAsync(stream, _engine.Limits.MaxDocumentBytes, token).ConfigureAwait(false);
                WorkingBytes(version.Document.Length);
                return version.Document;
            }
            catch (OperationCanceledException exception) when (!_ct.IsCancellationRequested &&
                _queryBudget?.Shared.CancellationToken.IsCancellationRequested == true)
            {
                throw new RegistryException(new("server_busy", version.Key, "The query Document-read deadline is exhausted."), exception);
            }
        }

        private async ValueTask<byte[]> ReadResponseDocumentAsync(Entity version)
        {
            try
            {
                return await ReadDocumentAsync(version).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                throw new RegistryException(new("data_retrieval_error", _responsePath.EscapedPath,
                    "A requested Document could not be retrieved."), exception);
            }
        }

        private async ValueTask InlineDocumentAsync(JsonObject output, Entity version, RegistryResourceDefinition definition)
        {
            if (version.Attributes[definition.Singular + "url"] is not null)
            {
                return;
            }

            var bytes = await ReadResponseDocumentAsync(version).ConfigureAwait(false);
            _inlinedDocuments ??= new(StringComparer.Ordinal);
            if (!_inlinedDocuments.ContainsKey(version.Key))
            {
                var digest = _context.CaptureInlineDocumentDigests
                    ? "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant()
                    : null;
                _inlinedDocuments.Add(version.Key, new(version.Key, bytes.LongLength, digest));
            }
            var contentType = ServerJson.Text(version.Attributes, "contenttype");
            var format = _flags.Binary || _context.Base64InlineNullBytes && bytes.AsSpan().SequenceEqual("null"u8)
                ? RegistryDocumentFormat.Binary :
                definition.ResolveInlineDocumentFormat(contentType);
            if (bytes.Length != 0 && format == RegistryDocumentFormat.Json)
            {
                try
                {
                    using var json = RegistryJson.ParseDocument(bytes,
                        _engine.Limits.Json with { MaxBytes = _engine.Limits.MaxDocumentBytes });
                    if (json.RootElement.ValueKind != JsonValueKind.Null &&
                        (!_context.CaptureInlineDocumentDigests || InlineJsonPreservesPublicationBytes(json.RootElement, bytes)))
                    {
                        var parseOptions = new JsonDocumentOptions { MaxDepth = _engine.Limits.Json.MaxDepth };
                        output[definition.Singular] = bytes.Length > _engine.Limits.MaxResponseBytes
                            ? JsonNode.Parse(ServerJson.Encode(json.RootElement, _engine.Limits.MaxResponseBytes),
                                documentOptions: parseOptions)
                            : JsonNode.Parse(bytes, documentOptions: parseOptions);
                        return;
                    }
                }
                catch (RegistryException exception) when (exception.Diagnostic.Code is
                    "invalid_json" or "invalid_utf8" or "invalid_unicode" or "duplicate_member")
                {
                    // The binding explicitly requires binary fallback for a document that is not valid inline JSON.
                }
            }
            else if (bytes.Length != 0 && format == RegistryDocumentFormat.String && !_context.CaptureInlineDocumentDigests)
            {
                if (RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) &&
                    encoding.TryDecode(bytes, out var text))
                {
                    output[definition.Singular] = text;
                    return;
                }
            }

            var binaryAttribute = definition.Singular + "base64";
            CheckInlineBase64ResponseSize(output, binaryAttribute, bytes);
            output[binaryAttribute] = Convert.ToBase64String(bytes);
        }

        private bool InlineJsonPreservesPublicationBytes(JsonElement element, ReadOnlySpan<byte> original)
        {
            if (original.Length > _engine.Limits.MaxResponseBytes) { return false; }
            try
            {
                var encoded = RegistryJson.WriteBounded(element.WriteTo, _engine.Limits.Json with { MaxBytes = original.Length });
                return encoded.WrittenSpan.SequenceEqual(original);
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code == "byte_limit")
            {
                return false;
            }
        }

        private void CheckInlineBase64ResponseSize(JsonObject output, string name, ReadOnlySpan<byte> bytes)
        {
            var encodedLength = JsonStringEncoding.Base64Length(bytes.Length);
            var size = ResponseSize(output) + (output.Count == 0 ? 0 : 1) + PropertyNameSize(name) + 2;
            CheckResponseSize(size + encodedLength);
            if (size + 6 * encodedLength <= _engine.Limits.MaxResponseBytes) { return; }

            if (!JsonStringEncoding.TryCountBase64(bytes, _engine.Limits.MaxResponseBytes - size, _ct, out var escapedLength))
            {
                CheckResponseSize(size + escapedLength);
            }
        }

        private void ValidateInline(RegistryPath path, IReadOnlyList<string> inline)
        {
            foreach (var expression in inline)
            {
                var kind = path.Kind;
                var group = path.GroupType is null ? null : _model.Groups[path.GroupType];
                var resource = path.ResourceType is null ? null : group!.Resources[path.ResourceType];
                var parts = expression.Split('.');
                for (var index = 0; index < parts.Length; index++)
                {
                    var name = parts[index];
                    var leaf = index == parts.Length - 1;
                    if (name == "*" && leaf)
                    {
                        break;
                    }

                    if (kind == RegistryPathKind.Registry && _model.Groups.TryGetValue(name, out group))
                    {
                        kind = RegistryPathKind.Group;
                        continue;
                    }

                    if (kind is RegistryPathKind.Group or RegistryPathKind.GroupCollection && group!.Resources.TryGetValue(name, out resource))
                    {
                        kind = RegistryPathKind.Resource;
                        continue;
                    }

                    if (kind is RegistryPathKind.Resource or RegistryPathKind.ResourceCollection && name == "versions")
                    {
                        kind = RegistryPathKind.Version;
                        continue;
                    }

                    if (leaf && (kind == RegistryPathKind.Registry && name is "model" or "modelsource" or "capabilities" ||
                        kind is RegistryPathKind.Resource or RegistryPathKind.ResourceCollection && name == "meta" ||
                        kind is RegistryPathKind.Resource or RegistryPathKind.ResourceCollection or RegistryPathKind.Version or RegistryPathKind.VersionCollection &&
                        resource!.HasDocument && name == resource.Singular))
                    {
                        continue;
                    }

                    var definitions = kind switch
                    {
                        RegistryPathKind.Registry => _model.Attributes,
                        RegistryPathKind.Group or RegistryPathKind.GroupCollection => group!.Attributes,
                        RegistryPathKind.Meta => resource!.MetaAttributes,
                        RegistryPathKind.Resource or RegistryPathKind.ResourceCollection or RegistryPathKind.Version or RegistryPathKind.VersionCollection => resource!.Attributes,
                        _ => null
                    };
                    if (leaf && definitions?.ContainsKey(name) == true)
                    {
                        throw ServerErrors.With("bad_inline", path.EscapedPath, "The named attribute is not inlineable.", ("value", expression));
                    }

                    throw ServerErrors.With("bad_inline", path.EscapedPath, "An inline path is unknown or is not an inlineable attribute.", ("value", expression));
                }
            }
        }

        private RegistryJson ProjectCapabilities(RegistryJson core, bool offered = false)
        {
            if (!offered && _context.ProjectEnabledCapabilities is { } enabled)
            {
                core = enabled(_snapshot, core);
            }
            return _context.ProjectReadCapabilities is { } project ? project(core, offered) : core;
        }

        private bool EmitShortSelf => _capabilities.ShortSelf && _context.EncodeReadNavigation is null;

        private string NavigationUrl(string key, bool details = false) => _context.EncodeReadNavigation is { } encode
            ? encode(RegistryPath.Parse(key)) : _engine.Url(key, details);

        private string EntityUrl(string key, bool details = false) =>
            _context.EncodeReadNavigation is null && _operation.Path.View is RegistryView.Document or RegistryView.Bare
                ? _engine.Url(key + _operation.Path.ViewSuffix)
                : NavigationUrl(key, details);

        private static string Pointer(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
        private string NavigationAttribute(string name, string value)
        {
            if (!ScalarValues.FitsString(value, ScalarValues.MaxAttributeBytes - Encoding.UTF8.GetByteCount(name)))
            {
                throw ServerErrors.With("too_large", _operation.Path.EscapedPath,
                    "The generated navigation attribute name and value exceed 4096 UTF-8 bytes.", ("name", name));
            }
            return value;
        }

        private static string Relative(string pointer) => "#" + pointer;

        private long ResponseSize(JsonNode? node)
        {
            _ct.ThrowIfCancellationRequested();
            if (node is null)
            {
                return 4;
            }

            if (_responseSizes.TryGetValue(node, out var cached))
            {
                return cached;
            }

            long size;
            switch (node)
            {
                case JsonObject obj:
                    size = 2L + Math.Max(0, obj.Count - 1);
                    CheckResponseSize(size);
                    foreach (var (name, value) in obj)
                    {
                        size += PropertyNameSize(name);
                        CheckResponseSize(size);
                        size += ResponseSize(value);
                        CheckResponseSize(size);
                    }
                    break;
                case JsonArray array:
                    size = 2L + Math.Max(0, array.Count - 1);
                    CheckResponseSize(size);
                    foreach (var value in array)
                    {
                        size += ResponseSize(value);
                        CheckResponseSize(size);
                    }
                    break;
                case JsonValue value when !value.TryGetValue<JsonElement>(out _) &&
                    value.TryGetValue<string>(out var text):
                    size = CountResponseString(text, 2);
                    break;
                default:
                    size = Encoding.UTF8.GetByteCount(node.ToJsonString());
                    CheckResponseSize(size);
                    break;
            }
            _responseSizes[node] = size;
            return size;
        }

        private void CheckResponseSize(long size)
        {
            if (size > _engine.Limits.MaxResponseBytes)
            {
                throw ServerErrors.Create("too_large", _operation.Path.EscapedPath, "The response exceeds its encoded byte budget.");
            }
        }

        private long PropertyNameSize(string name) => CountResponseString(name, 3);

        private long CountResponseString(string text, int overhead)
        {
            CheckResponseSize(text.Length + (long)overhead);
            long size = overhead;
            Span<char> scratch = stackalloc char[JsonStringEncoding.ChunkSize];
            var remaining = text.AsSpan();
            while (!remaining.IsEmpty)
            {
                _ct.ThrowIfCancellationRequested();
                size += JsonStringEncoding.CountChunk(ref remaining, scratch);
                CheckResponseSize(size);
            }
            return size;
        }
    }
}
