// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Queries;

namespace XRegistry.Federation;

public sealed partial class ProducerRegistryView
{
    /// <summary>Captures the complete Core document-view metadata graph without acquiring domain Documents.</summary>
    /// <remarks>
    /// The graph retains the view's selected sources under its existing budget, not an atomic source-wide snapshot.
    /// Its encoded JSON must fit both the object and result byte limits.
    /// Document bytes, original identities, bases and immutable model-include provenance require separate capture.
    /// </remarks>
    public async ValueTask<ProducerRegistryResult> CaptureRegistryGraphAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _reading, 1, 0) != 0)
        {
            throw new InvalidOperationException("A producer view permits one active read.");
        }
        try
        {
            return (await CaptureRegistryGraphCoreAsync(cancellationToken).ConfigureAwait(false)).Graph;
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        finally { Volatile.Write(ref _reading, 0); }
    }

    private async ValueTask<(ProducerRegistryResult Graph, byte[] Bytes, CapturedRegistryReadSource Index)>
        CaptureRegistryGraphCoreAsync(CancellationToken token)
    {
        CheckCaptures(token);
        var root = RegistryPath.Parse("/");
        var options = new ProducerViewOptions
        {
            DocumentView = true,
            Inline = ["*", "model", "modelsource", "capabilities"]
        }.Capture(_model, root);
        var value = await new Presentation(this, options, inlineDomainDocuments: false)
            .MaterializeAsync(root, token).ConfigureAwait(false);
        var limits = JsonLimits();
        limits = limits with { MaxBytes = Math.Min(limits.MaxBytes, _budget.Limits.MaxObjectBytes) };
        var encoded = RegistryJson.WriteBounded(writer => value.WriteTo(writer), limits);
        var metadata = RegistryJson.Parse(encoded.WrittenSpan, limits).RootElement;
        token.ThrowIfCancellationRequested();
        var bytes = encoded.WrittenSpan.ToArray();
        var graph = Result("/", metadata);
        CheckCaptures(token);
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var context = new NativeRegistryContext("producer-graph", "urn:xregistry:producer-graph:sha256:" + digest,
            digest, true, digest);
        var index = new CapturedRegistryReadSource(bytes, _model, context,
            new Dictionary<string, FederationDocument>(StringComparer.Ordinal), _budget, false, token);
        CheckCaptures(token);
        return (graph, bytes, index);
    }

    private sealed class Presentation(ProducerRegistryView view, ProducerViewOptions options,
        RegistryQuerySelection? selection = null, bool inlineDomainDocuments = true)
    {
        private readonly List<(JsonObject Entity, RegistryPath Path, string Pointer)> _entities = [];
        private readonly Dictionary<string, string> _entityPointers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _collectionPointers = new(StringComparer.Ordinal);
        private long _minimumInlineDocumentBytes;

        internal async ValueTask<ProducerRegistryResult> ReadAsync(RegistryPath path, CancellationToken token)
        {
            var resource = view.Resource(path);
            if (path.GroupType is null && path.Kind != RegistryPathKind.Registry ||
                !options.DocumentView && resource?.HasDocument == true && !path.HasView &&
                path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version)
            {
                return await view.ReadBaseAsync(path, token).ConfigureAwait(false);
            }
            var target = LogicalPath(path);
            var metadata = await MaterializeAsync(path, token).ConfigureAwait(false);
            if (path.View != RegistryView.Bare) { return view.Result(target, view.Element(metadata)); }

            var origins = view.MemberOrigins(target, view.Element(metadata));
            var removed = new JsonObject();
            foreach (var (entity, entityPath, pointer) in _entities)
            {
                view._budget.ChargeWork();
                if (pointer.Length == 0)
                {
                    entity["self"] = view.Url(target) + (target == "/" ? "/$bare" : "$bare");
                    foreach (var name in Collections(entityPath))
                    {
                        AddView(entity, name + "url", "$bare");
                    }
                    if (entityPath.Kind == RegistryPathKind.Meta && entity["defaultversionid"] is { } version)
                    {
                        entity["defaultversionurl"] = view.Url(Owner(target) + "/versions/" + version.GetValue<string>()) + "$bare";
                    }
                }
                SystemAttributes.PruneBare(view._model, entityPath, entity, pointer.Length == 0 ? removed : null);
            }
            return view.Result(target, view.Element(metadata), origins: origins,
                prunedMetadata: removed.Count == 0 ? default : view.Element(removed));
        }

        private static void AddView(JsonObject entity, string name, string suffix)
        {
            if (entity[name]?.GetValue<string>() is not { } url) { return; }
            var query = url.IndexOf('?');
            entity[name] = url.Insert(query < 0 ? url.Length : query, suffix);
        }

        internal async ValueTask<JsonObject> MaterializeAsync(RegistryPath path, CancellationToken token)
        {
            if (selection is null && IsCollection(path))
            {
                await view.EnsureCollectionOwnerAsync(path, token).ConfigureAwait(false);
            }
            var value = IsCollection(path)
                ? await CollectionAsync(path, options.Inline, "", token).ConfigureAwait(false)
                : await EntityAsync(path, options.Inline, "", token).ConfigureAwait(false);
            if (options.DocumentView) { Pointers(); }
            return value;
        }

        private async ValueTask<JsonObject> CollectionAsync(RegistryPath path, IReadOnlyList<string> inline, string pointer, CancellationToken token)
        {
            view._budget.ChargeWork();
            var target = LogicalPath(path);
            IEnumerable<string> ids;
            if (selection is not null)
            {
                var selected = await SelectedChildrenAsync(path, token).ConfigureAwait(false);
                ids = selected.Select(child => child.VersionId?.Value ?? child.ResourceId?.Value ?? child.GroupId!.Value);
                if (options.DocumentView && path.Kind == RegistryPathKind.VersionCollection)
                {
                    var source = await SourceAsync(Owner(target), token).ConfigureAwait(false);
                    if (await DocumentAliasAsync(source, Owner(target), token).ConfigureAwait(false) is not null) { throw CannotDocAlias(); }
                }
            }
            else if (options.DocumentView)
            {
                var first = await view._slots[0].GetAsync(token).ConfigureAwait(false);
                SortedDictionary<string, Member> members;
                if (path.Kind == RegistryPathKind.VersionCollection)
                {
                    var source = await SourceAsync(Owner(target), token).ConfigureAwait(false);
                    if (await DocumentAliasAsync(source, Owner(target), token).ConfigureAwait(false) is not null) { throw CannotDocAlias(); }
                    members = await view.VersionsAsync(source, Owner(target), token).ConfigureAwait(false);
                }
                else if (first.Owner == FederationResolutionOwner.Producer)
                {
                    members = view.Complete(first, target,
                        await first.ReadAsync(new(FederationOperation.Collection, target), token).ConfigureAwait(false));
                }
                else { members = await view.CollectionAsync(target, token).ConfigureAwait(false); }
                ids = members.Keys;
            }
            else
            {
                var response = await view.ReadBaseAsync(path, token).ConfigureAwait(false);
                ids = response.Metadata.EnumerateObject().Select(property => property.Name).ToArray();
            }
            _collectionPointers[target] = pointer;
            var result = new JsonObject();
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                view._budget.ChargeWork();
                result[id] = await EntityAsync(PathFor(target + "/" + id, true), inline, pointer + "/" + PointerToken(id), token).ConfigureAwait(false);
            }
            return result;
        }

        private async ValueTask<JsonObject> EntityAsync(RegistryPath path, IReadOnlyList<string> inline, string pointer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            view._budget.ChargeWork();
            var target = LogicalPath(path);
            var resource = view.Resource(path);
            if (options.DocumentView && path.ResourceId is not null)
            {
                var source = await SourceAsync(Owner(target), token).ConfigureAwait(false);
                var alias = await DocumentAliasAsync(source, Owner(target), token).ConfigureAwait(false);
                if (alias is not null)
                {
                    if (path.Kind == RegistryPathKind.Version) { throw CannotDocAlias(); }
                    if (path.Kind == RegistryPathKind.Meta) { await view.ValidateAliasMetaAsync(alias, token).ConfigureAwait(false); }
                    var dangling = view.Dangling(alias, path.Kind == RegistryPathKind.Meta);
                    Register(dangling, path, pointer);
                    if (path.Kind == RegistryPathKind.Resource && dangling["meta"] is JsonObject meta)
                    {
                        Register(meta, PathFor(target + "/meta"), pointer + "/meta");
                    }
                    return dangling;
                }
            }
            var metadataPath = path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version ? PathFor(target, true) : path;
            var response = await view.ReadBaseAsync(metadataPath, token).ConfigureAwait(false);
            var value = JsonObject.Create(response.Metadata)!;
            if (options.DocumentView && path.Kind == RegistryPathKind.Resource)
            {
                var allowed = resource!.ResourceAttributes.Keys.ToHashSet(StringComparer.Ordinal);
                foreach (var name in value.Select(property => property.Key).Where(name => !allowed.Contains(name)).ToArray()) { value.Remove(name); }
            }
            if (path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version && resource!.HasDocument)
            {
                if (options.DocumentView) { value.Remove("documenturl"); }
                value.Remove(resource.Singular);
                value.Remove(resource.Singular + "base64");
                if (inlineDomainDocuments && (!options.DocumentView || path.Kind == RegistryPathKind.Version) &&
                    ProducerViewOptions.Includes(inline, resource.Singular))
                {
                    await InlineDocumentAsync(value, path, resource, token).ConfigureAwait(false);
                }
            }
            if (options.DocumentView && path.Kind == RegistryPathKind.Version)
            {
                foreach (var name in DocumentViewVersionFields.Validation) { value.Remove(name); }
            }
            if (path.Kind == RegistryPathKind.Registry)
            {
                foreach (var name in new[] { "model", "modelsource", "capabilities" })
                {
                    value.Remove(name);
                    if (ProducerViewOptions.Includes(inline, name, configuration: true))
                    {
                        value[name] = JsonObject.Create(name == "model" ? view._model.EffectiveModel.RootElement :
                            name == "modelsource" ? view._model.Source.RootElement : view._capabilities);
                    }
                }
            }
            var topCollections = options.Collections && pointer.Length == 0;
            if (!topCollections) { Register(value, path, pointer); }
            if (path.Kind == RegistryPathKind.Resource)
            {
                if (ProducerViewOptions.Includes(inline, "meta"))
                {
                    value["meta"] = await EntityAsync(PathFor(target + "/meta"), [], pointer + "/meta", token).ConfigureAwait(false);
                }
                else if (value["meta"] is JsonObject meta && meta["xref"] is not null)
                {
                    Register(meta, PathFor(target + "/meta"), pointer + "/meta");
                }
                else { value.Remove("meta"); }
            }
            var output = topCollections ? new JsonObject() : value;
            foreach (var name in Collections(path))
            {
                var collection = (target == "/" ? "" : target) + "/" + name;
                value.Remove(name);
                if (selection is not null)
                {
                    var collectionPath = PathFor(collection);
                    var children = await SelectedChildrenAsync(collectionPath, token).ConfigureAwait(false);
                    value[name + "count"] = children.Count;
                    value[name + "url"] = selection.CollectionUrl(collectionPath, children.Count);
                }
                if (ProducerViewOptions.Includes(inline, name))
                {
                    output[name] = await CollectionAsync(PathFor(collection), ProducerViewOptions.Child(inline, name),
                        pointer + "/" + PointerToken(name), token).ConfigureAwait(false);
                }
            }
            return output;
        }

        private async ValueTask<IReadOnlyList<RegistryPath>> SelectedChildrenAsync(RegistryPath collection, CancellationToken token)
        {
            if (LogicalPath(selection!.Target) == LogicalPath(collection)) { return selection.RootPaths; }
            var children = await view.QueryChildrenAsync(collection, token).ConfigureAwait(false);
            return children.Where(selection.Includes).ToArray();
        }

        private async ValueTask InlineDocumentAsync(JsonObject value, RegistryPath path, RegistryResourceDefinition resource, CancellationToken token)
        {
            if (value[resource.Singular + "url"] is not null) { return; }
            var read = await view.ReadBaseAsync(PathFor(LogicalPath(path)), token).ConfigureAwait(false);
            if (read.ExternalDocument.ValueKind == JsonValueKind.Object)
            {
                throw Unsupported("An external Document descriptor without a modeled Document URL must be acquired before it can be inlined.");
            }
            var document = read.Document ?? throw Invalid("No Document bytes were supplied for inline output.");
            view._budget.CheckObjectBytes(document.Length);
            token.ThrowIfCancellationRequested();
            var bytes = document.ExactBytes;
            var contentType = value["contenttype"] switch
            {
                null => null,
                JsonValue type when type.TryGetValue<string>(out var text) => text,
                _ => throw Invalid("The captured Version content type must be a string.")
            };
            var format = options.Binary || bytes.SequenceEqual("null"u8) ? RegistryDocumentFormat.Binary :
                resource.ResolveInlineDocumentFormat(contentType);
            if (bytes.Length != 0 && format == RegistryDocumentFormat.Json)
            {
                try
                {
                    using var json = RegistryJson.ParseDocument(bytes,
                        view.JsonLimits() with { MaxBytes = view._budget.Limits.MaxObjectBytes });
                    var root = json.RootElement;
                    if (root.ValueKind != JsonValueKind.Null)
                    {
                        ReserveInlineJson(resource.Singular, bytes, token);
                        value[resource.Singular] = FederationJson.Materialize(root.Clone());
                        return;
                    }
                }
                catch (RegistryException exception) when (exception.Diagnostic.Code is
                    "invalid_json" or "invalid_utf8" or "invalid_unicode" or "duplicate_member")
                {
                    // Invalid JSON remains exact bytes rather than becoming a lossy inline value.
                }
            }
            else if (bytes.Length != 0 && format == RegistryDocumentFormat.String)
            {
                if (RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) &&
                    encoding.TryDecode(bytes, out var text))
                {
                    ReserveInlineText(resource.Singular, text, token);
                    value[resource.Singular] = text;
                    return;
                }
            }
            var binaryName = resource.Singular + "base64";
            var overhead = _minimumInlineDocumentBytes + binaryName.Length + 7;
            if (!JsonStringEncoding.TryCountBase64(bytes, view._budget.Limits.MaxResultBytes - overhead, token, out var size))
            {
                view._budget.CheckResultBytes(overhead + size);
            }
            _minimumInlineDocumentBytes = overhead + size;
            value[binaryName] = Convert.ToBase64String(bytes);
        }

        private void ReserveInlineText(string name, string text, CancellationToken token)
        {
            long size = _minimumInlineDocumentBytes + name.Length + 7;
            var remaining = text.AsSpan();
            view._budget.CheckResultBytes(size + remaining.Length);
            Span<char> scratch = stackalloc char[JsonStringEncoding.ChunkSize];
            while (!remaining.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                size += JsonStringEncoding.CountChunk(ref remaining, scratch);
                view._budget.CheckResultBytes(size + remaining.Length);
            }
            _minimumInlineDocumentBytes = size;
        }

        private void ReserveInlineJson(string name, ReadOnlySpan<byte> bytes, CancellationToken token)
        {
            long size = _minimumInlineDocumentBytes + name.Length + 5;
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = view._budget.Limits.MaxJsonDepth });
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                view._budget.ChargeWork();
                size += reader.TokenType switch
                {
                    JsonTokenType.StartObject or JsonTokenType.EndObject or
                        JsonTokenType.StartArray or JsonTokenType.EndArray => 1,
                    JsonTokenType.String or JsonTokenType.PropertyName => 2L +
                        (reader.TokenType == JsonTokenType.PropertyName ? 1 : 0) +
                        // An escape can shrink up to six input bytes to one output byte.
                        (reader.ValueIsEscaped ? (reader.ValueSpan.Length + 5L) / 6 : reader.ValueSpan.Length),
                    _ => reader.ValueSpan.Length
                };
                view._budget.CheckResultBytes(size);
            }
            _minimumInlineDocumentBytes = size;
        }

        private async ValueTask<Slot> SourceAsync(string owner, CancellationToken token)
        {
            var first = await view._slots[0].GetAsync(token).ConfigureAwait(false);
            return first.Owner == FederationResolutionOwner.Producer ? first : await view.SelectAsync(owner, token).ConfigureAwait(false);
        }

        private async ValueTask<AliasState?> DocumentAliasAsync(Slot source, string owner, CancellationToken token)
        {
            var entity = Entity(await source.ReadAsync(new(FederationOperation.Entity, owner), token).ConfigureAwait(false));
            var meta = entity["meta"] is JsonObject included ? included :
                Entity(await source.ReadAsync(new(FederationOperation.Entity, owner + "/meta"), token).ConfigureAwait(false));
            if (meta["xref"] is null) { return null; }
            var target = view.ValidateAliasTarget(source, owner, meta);
            if (view._slots.Length > 1 && view._slots[0].Owner != FederationResolutionOwner.Producer)
            {
                // Multiple sources require the same explicit target-ownership compatibility check as API projection.
                await view.AliasAsync(source, owner, token).ConfigureAwait(false);
            }
            return new AliasState(source, owner, target, RequiredString(meta, "xref"), null, null);
        }

        private void Register(JsonObject entity, RegistryPath path, string pointer)
        {
            _entities.Add((entity, path, pointer));
            _entityPointers[LogicalPath(path)] = pointer;
        }

        private void Pointers()
        {
            foreach (var (entity, path, pointer) in _entities)
            {
                view._budget.ChargeWork();
                var target = LogicalPath(path);
                entity["self"] = Relative(pointer);
                entity.Remove("shortself");
                foreach (var name in Collections(path))
                {
                    var collection = (target == "/" ? "" : target) + "/" + name;
                    if (entity.ContainsKey(name + "url") && _collectionPointers.TryGetValue(collection, out var collectionPointer))
                    {
                        entity[name + "url"] = Relative(collectionPointer);
                    }
                    else { AddView(entity, name + "url", "$doc"); }
                }
                if (path.Kind == RegistryPathKind.Resource && entity.ContainsKey("metaurl") &&
                    _entityPointers.TryGetValue(target + "/meta", out var metaPointer))
                {
                    entity["metaurl"] = Relative(metaPointer);
                }
                if (path.Kind == RegistryPathKind.Meta && entity["defaultversionid"] is JsonValue id && id.TryGetValue<string>(out var version))
                {
                    var selected = Owner(target) + "/versions/" + version;
                    entity["defaultversionurl"] = _entityPointers.TryGetValue(selected, out var versionPointer)
                        ? Relative(versionPointer) : view.Url(selected) + "$doc";
                }
            }
        }

        private IEnumerable<string> Collections(RegistryPath path) => path.Kind switch
        {
            RegistryPathKind.Registry => view._model.Groups.Keys,
            RegistryPathKind.Group => view._model.Groups[path.GroupType!].Resources.Keys,
            RegistryPathKind.Resource => ["versions"],
            _ => []
        };

        private static bool IsCollection(RegistryPath path) =>
            path.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection;
        private static string Relative(string pointer) => "#" + pointer;
        private static string PointerToken(string value) => Uri.EscapeDataString(value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
        private static FederationException CannotDocAlias() => new(FederationErrorCode.UnsupportedOperation,
            "An alias has no local Version hierarchy in Core document view.", "cannot_doc_xref");
    }
}
