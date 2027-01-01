// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Http;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed partial class Request
    {
        private JsonObject? _ownerPostCollections;
        private RegistryJson? _decodedMetadata;
        private string? _headerGeneratedVersion;
        private WotVersionAssignment? _headerWotAssignment;
        private string? _headerWotResourceKey;
        private JsonObject? _headerWotInput;

        private RegistryJson? SubmittedMetadata => _decodedMetadata ?? _operation.Metadata;

        private async ValueTask<RegistryJson> DecodeHeaderMetadataAsync(RegistryPath path, string key, bool documentMode)
        {
            if (!documentMode || _operation.Metadata is not null || _operation.Action is not (RegistryAction.Replace or RegistryAction.Post))
            {
                throw ServerErrors.Create("bad_request", key, "Metadata headers apply only to Document-form Resource and Version writes.");
            }

            var definition = ResourceDefinition(path);
            var headers = _operation.MetadataHeaders!;
            var retained = default(JsonElement);
            var server = default(JsonElement);
            Entity? version = null;
            string? specified = null;
            if (path.Kind == RegistryPathKind.Resource)
            {
                var versionHeaders = headers.Where(static header =>
                    header.Key.Equals("xRegistry-versionid", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (versionHeaders.Length != 0)
                {
                    var identifier = DecodeSelectionHeaders(versionHeaders, definition, key);
                    var identifierBody = ServerJson.Object(identifier);
                    specified = IsWotResource(definition)
                        ? WotVersionIdentifier(identifierBody, key)
                        : Identifier(identifierBody, "versionid", key);
                }
            }
            if (_operation.Action == RegistryAction.Replace)
            {
                version = RetainedVersion(path);
            }
            else if (specified is not null)
            {
                version = Find(ResourceKey(path) + "/versions/" + Uri.EscapeDataString(specified));
            }
            if (version is not null)
            {
                await _engine.AuthorizeAsync(_context, RegistryPath.Parse(version.Key), RegistryAccess.Update, _ct)
                    .ConfigureAwait(false);
            }

            JsonObject? wotServer = null;
            if (IsWotResource(definition))
            {
                var resource = EnsureResource(path);
                var requested = path.Kind == RegistryPathKind.Version ? path.VersionId!.Value :
                    _operation.Action == RegistryAction.Post ? specified :
                    version is not null ? Id(version) : specified ??
                        (_flags.SetDefault is { } flag && flag is not ("null" or "request") ? flag : null);
                _wotDocumentInput ??= await BoundedContent.ReadAsync(_operation.Document ?? Stream.Null,
                    _engine.Limits.MaxDocumentBytes, _ct, requestBody: true).ConfigureAwait(false);
                var assignmentHeaders = headers.Where(static header =>
                    header.Key.Equals("xRegistry-versionid", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("xRegistry-wotid", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("xRegistry-compatibilityline", StringComparison.OrdinalIgnoreCase));
                var preliminary = DecodeSelectionHeaders(assignmentHeaders, definition, key);
                var assignmentInput = ServerJson.Object(preliminary);
                var assignment = AssignWotVersion(resource, definition, assignmentInput, requested)
                    ?? throw new InvalidOperationException("The WoT Document did not produce a Version assignment.");
                if (version is null &&
                    Find(resource.Key + "/versions/" + Uri.EscapeDataString(assignment.VersionId)) is { } selected)
                {
                    await _engine.AuthorizeAsync(_context, RegistryPath.Parse(selected.Key), RegistryAccess.Update, _ct)
                        .ConfigureAwait(false);
                    version = selected;
                }

                _headerWotAssignment = assignment;
                _headerWotResourceKey = resource.Key;
                _headerWotInput = assignmentInput;
                wotServer = new JsonObject
                {
                    ["versionid"] = assignment.VersionId,
                    ["versionorigin"] = assignment.Origin,
                    ["wotid"] = assignment.WotId
                };
                if (assignmentInput.TryGetPropertyValue("compatibilityline", out var line))
                {
                    wotServer["compatibilityline"] = line?.DeepClone();
                }
            }

            JsonObject? orderingInput = null;
            if (definition.Attributes["isdefault"].IfValues.Count != 0 && definition.VersionMode != "semver")
            {
                var orderingHeaders = headers.Where(static header =>
                    header.Key.Equals("xRegistry-createdat", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("xRegistry-modifiedat", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("xRegistry-ancestorid", StringComparison.OrdinalIgnoreCase));
                orderingInput = ServerJson.Object(DecodeSelectionHeaders(orderingHeaders, definition, key));
            }

            if (version is not null)
            {
                retained = ServerJson.Own(VersionConditionalContext(version, retainWritable: true, Id(version), orderingInput),
                    _engine.Limits.Json).RootElement;
                if (wotServer is not null)
                {
                    server = ServerJson.Own(wotServer, _engine.Limits.Json).RootElement;
                }
            }

            var groupPath = RegistryPath.ForGroup(path.GroupType!, path.GroupId!);
            var group = Find(ServerJson.Key(groupPath)) is null
                ? _model.Groups[path.GroupType!]
                : GroupForValidation(path);
            var newTarget = version is null;
            if (newTarget)
            {
                var versionId = _headerWotAssignment?.VersionId ??
                    (path.Kind == RegistryPathKind.Version ? path.VersionId!.Value : specified);
                var requested = _flags.SetDefault;
                if (versionId is null && path.Kind == RegistryPathKind.Resource &&
                    _operation.Action == RegistryAction.Replace && requested is not null and not ("null" or "request"))
                {
                    versionId = requested;
                }

                var versionDiscriminator = definition.Attributes["versionid"].IfValues.Count != 0;
                var defaultDiscriminator = definition.Attributes["isdefault"].IfValues.Count != 0;
                if (versionId is null && path.Kind == RegistryPathKind.Resource && !IsWotResource(definition) &&
                    (versionDiscriminator || defaultDiscriminator))
                {
                    var resource = EnsureResource(path);
                    versionId = GenerateVersionId(resource, definition);
                    _headerGeneratedVersion = versionId;
                }

                var values = wotServer ?? new JsonObject();
                values["epoch"] = 0;
                values[definition.Singular + "id"] = path.ResourceId!.Value;
                if (versionId is not null)
                {
                    values["versionid"] = versionId;
                }
                if (defaultDiscriminator)
                {
                    var resource = Find(ResourceKey(path));
                    if (CandidateDefaultMembership(resource, definition, versionId, null, orderingInput) is { } isDefault)
                    {
                        values["isdefault"] = isDefault;
                    }
                }
                server = ServerJson.Own(values, _engine.Limits.Json).RootElement;
            }

            var limits = _engine.Limits;
            return RegistryHeaderMetadata.Decode(
                headers.Select(static header => new KeyValuePair<string, IEnumerable<string?>>(header.Key, header.Value)),
                definition, RegistryHeaderMetadataDirection.ClientInput,
                new()
                {
                    MaxHeaderBytes = limits.MaxHeaderBytes,
                    MaxHeaderCount = limits.MaxHeaderBytes,
                    Json = limits.Json,
                    RetainedMetadata = retained,
                    Group = group,
                    NewTarget = newTarget,
                    ServerMetadata = server
                },
                key);
        }

        private RegistryJson DecodeSelectionHeaders(
            IEnumerable<KeyValuePair<string, IReadOnlyList<string?>>> headers,
            RegistryResourceDefinition definition, string key)
        {
            var limits = _engine.Limits;
            return RegistryHeaderMetadata.Decode(
                headers.Select(static header => new KeyValuePair<string, IEnumerable<string?>>(header.Key, header.Value)),
                definition, RegistryHeaderMetadataDirection.ClientInput,
                new()
                {
                    MaxHeaderBytes = limits.MaxHeaderBytes,
                    MaxHeaderCount = limits.MaxHeaderBytes,
                    Json = limits.Json
                }, key);
        }

        private Entity? RetainedVersion(RegistryPath path)
        {
            if (path.Kind == RegistryPathKind.Version)
            {
                return Find(ServerJson.Key(path));
            }

            var resource = Find(ResourceKey(path));
            if (resource is null)
            {
                return null;
            }

            var versionId = ServerJson.Text(resource.Attributes, "defaultversionid");
            return versionId is null ? null : Find(resource.Key + "/versions/" + Uri.EscapeDataString(versionId));
        }

        private async ValueTask ApplyAsync()
        {
            if (_operation.OpcUaWriteEpoch is { } expected && _operation.ResourceCreation is null)
            {
                CheckOpcUaWrite(_operation.Path, expected);
            }
            if (_operation.ExpectedDocument is { } pin)
            {
                var exact = Require(ServerJson.Key(_operation.Path));
                if (exact.VersionIncarnation != pin.Incarnation || !exact.HadDocument ||
                    ServerJson.Unsigned(exact.Original["epoch"]!, exact.Key) != pin.Epoch)
                {
                    throw ServerErrors.Create("invalid_state", exact.Key, "The opened Version changed or was replaced.");
                }
            }
            CheckReadonlyTarget();
            var path = _operation.Path;
            var key = ServerJson.Key(path);
            var patch = _operation.Action == RegistryAction.Patch;
            if (_operation.Action == RegistryAction.Delete)
            {
                Delete(path, _operation.Metadata is null ? null : InputMetadata());
                return;
            }

            var documentMode = path.Kind is RegistryPathKind.Resource or RegistryPathKind.Version &&
                ResourceDefinition(path).HasDocument && !path.HasView;
            if (documentMode && !patch)
            {
                CheckVersionContentType(_operation.ContentType, key);
            }
            if (_operation.MetadataHeaders is not null)
            {
                _decodedMetadata = await DecodeHeaderMetadataAsync(path, key, documentMode).ConfigureAwait(false);
            }

            if (!documentMode && SubmittedMetadata is null)
            {
                throw ServerErrors.Create("missing_body", key, "The metadata body is absent; use an empty object for no attributes.");
            }

            if (documentMode && patch)
            {
                throw ServerErrors.Create("view_required", key, "PATCH requires the metadata view for document-bearing entities.");
            }

            var body = InputMetadata();
            if (documentMode)
            {
                body["contenttype"] = _operation.ContentType;
                var definition = ResourceDefinition(path);
                if (IsWotResource(definition))
                {
                    if (body.ContainsKey(definition.Singular + "url"))
                    {
                        throw ServerErrors.With("invalid_attribute", key,
                            "WoT Versions require the complete Document to be stored by the Registry.",
                            ("name", definition.Singular + "url"));
                    }

                    _wotDocumentInput ??= await BoundedContent.ReadAsync(_operation.Document ?? Stream.Null,
                        _engine.Limits.MaxDocumentBytes, _ct, requestBody: true).ConfigureAwait(false);
                }
            }

            switch (path.Kind)
            {
                case RegistryPathKind.Registry:
                    await ApplyContainerAsync(Require("/"), body, patch, _operation.Action == RegistryAction.Post).ConfigureAwait(false);
                    break;
                case RegistryPathKind.Group:
                    await ApplyContainerAsync(EnsureGroup(path), body, patch, _operation.Action == RegistryAction.Post).ConfigureAwait(false);
                    break;
                case RegistryPathKind.GroupCollection:
                case RegistryPathKind.ResourceCollection:
                case RegistryPathKind.VersionCollection:
                    await ApplyCollectionAsync(path, body, patch).ConfigureAwait(false);
                    break;
                case RegistryPathKind.Resource:
                    if (_operation.Action == RegistryAction.Post)
                    {
                        var resource = EnsureResource(path);
                        var definition = ResourceDefinition(path);
                        var specifiedVersion = IsWotResource(definition)
                            ? WotVersionIdentifier(body, key)
                            : Identifier(body, "versionid", key);
                        var version = ApplyAssignedVersion(resource, specifiedVersion ?? _headerGeneratedVersion,
                            VersionInput(body, definition), documentMode, documentMode,
                            generated: specifiedVersion is null);
                        _responsePath = RegistryPath.Parse(version.Key + path.ViewSuffix);
                    }
                    else
                    {
                        ApplyResource(path, body, patch, documentMode);
                    }

                    break;
                case RegistryPathKind.Meta:
                    if (ApplyCrossReference(path, body, metaOnly: true, patch))
                    {
                        break;
                    }

                    var meta = EnsureResource(path);
                    ApplyMeta(meta, body, patch);
                    if (ChildCount(meta.Key + "/versions") == 0)
                    {
                        if (IsIncrementalWot(ResourceDefinition(path)))
                        {
                            throw ServerErrors.With("invalid_attribute", meta.Key,
                                "A new incremental WoT revision requires its complete Document.",
                                ("name", ResourceDefinition(path).Singular));
                        }
                        ApplyVersion(meta, GenerateVersionId(meta, ResourceDefinition(path)), new JsonObject(), false, false, generated: true);
                    }

                    break;
                case RegistryPathKind.Version:
                    ApplyAssignedVersion(EnsureResource(path), path.VersionId!.Value,
                        VersionInput(body, ResourceDefinition(path)), patch || documentMode, documentMode, generated: false);
                    break;
                case RegistryPathKind.ModelSource:
                    await ApplyModelAsync(ServerJson.Own(body, _engine.Limits.Json)).ConfigureAwait(false);
                    break;
                case RegistryPathKind.Capabilities:
                    await ApplyCapabilitiesAsync(body, patch).ConfigureAwait(false);
                    break;
                default:
                    throw ServerErrors.Create("action_not_supported", key, "This administrative metadata is not mutable.");
            }
        }

        private void CheckOpcUaWrite(RegistryPath path, uint expected)
        {
            var key = ServerJson.Key(path);
            Entity? target;
            if (path.Kind is RegistryPathKind.Group or RegistryPathKind.Registry)
            {
                target = Find(key);
            }
            else if (path.Kind == RegistryPathKind.VersionCollection && ResourceDefinition(path).HasDocument &&
                _operation.Action == RegistryAction.Post && expected == 0)
            {
                Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!)));
                return;
            }
            else if (path.Kind is RegistryPathKind.Meta or RegistryPathKind.Version && ResourceDefinition(path).HasDocument)
            {
                var entityKey = path.Kind == RegistryPathKind.Meta ? ResourceKey(path) : key;
                target = _operation.OpcUaLabelUpdate ? Find(entityKey) : Require(entityKey);
            }
            else if (path.Kind == RegistryPathKind.Resource &&
                (_operation.OpcUaLabelUpdate && ResourceDefinition(path).HasDocument ||
                 ResourceDefinition(path) is { HasDocument: false } definition && definition.MaxVersions == 1))
            {
                target = RetainedVersion(path);
            }
            else
            {
                throw ServerErrors.Create("unsupported_operation", key, "The native metadata target is not supported.");
            }
            if (expected != 0 && (target?.Original["epoch"] is not { } epoch ||
                ServerJson.Unsigned(epoch, key) != expected))
            {
                throw ServerErrors.Create("invalid_state", key, "The native metadata precondition failed.");
            }
            if (target is null && _operation.Action is RegistryAction.Post or RegistryAction.Patch)
            {
                throw ServerErrors.Create("not_found", key, "The native update requires an existing target.");
            }
            if (_operation.ApplyNativeChanges is { } apply)
            {
                _decodedMetadata = apply(ServerJson.Own(target!.Original, _engine.Limits.Json));
                foreach (var field in _decodedMetadata.RootElement.EnumerateObject())
                {
                    var invalid = path.Kind switch
                    {
                        _ when _operation.OpcUaLabelUpdate => field.Name != "labels",
                        RegistryPathKind.Meta => field.Name is not ("defaultversionid" or "defaultversionsticky"),
                        RegistryPathKind.Group => _model.Groups[path.GroupType!].Resources.ContainsKey(field.Name),
                        _ => field.Name is "meta" or "versions"
                    };
                    if (invalid)
                    {
                        throw ServerErrors.Create("bad_request", key, "The native change cannot address this field.");
                    }
                }
            }
            else if (path.Kind == RegistryPathKind.Resource && _operation.Metadata is { } metadata &&
                (metadata.RootElement.TryGetProperty("meta", out _) || metadata.RootElement.TryGetProperty("versions", out _)))
            {
                throw ServerErrors.Create("bad_request", key, "A native metadata record cannot replace nested entities.");
            }
        }

        private Entity EnsureGroup(RegistryPath path)
        {
            var key = ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!));
            var existing = Find(key);
            if (existing is not null)
            {
                return existing;
            }

            var entity = New(key);
            entity.Attributes[_model.Groups[path.GroupType!].Singular + "id"] = path.GroupId!.Value;
            Touch(Require("/"));
            return entity;
        }

        private Entity EnsureResource(RegistryPath path)
        {
            var key = ResourceKey(path);
            EnsureGroup(path);
            var existing = Find(key);
            if (existing is not null && ServerJson.Boolean(existing.Attributes, "readonly"))
            {
                throw ServerErrors.Create("readonly", ServerJson.Key(path), "This Resource is read-only.");
            }

            if (existing is not null && existing.Attributes["xref"] is not null)
            {
                throw ServerErrors.With("extra_xref_attribute", key, "Cross-reference Resources cannot be updated through their target projection.",
                    ("name", "versions"), ("singular", ResourceDefinition(path).Singular));
            }

            _resources.Add(key);
            if (existing is not null)
            {
                return existing;
            }

            var entity = New(key);
            var definition = ResourceDefinition(path);
            entity.Attributes[definition.Singular + "id"] = path.ResourceId!.Value;
            entity.Attributes["readonly"] = false;
            entity.Attributes["defaultversionsticky"] = DefaultVersionSticky(definition);
            Touch(Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!))));
            return entity;
        }

        private static bool DefaultVersionSticky(RegistryResourceDefinition definition) =>
            definition.MetaAttributes["defaultversionsticky"].DefaultValue.ValueKind == JsonValueKind.True;

        private async ValueTask ApplyContainerAsync(Entity entity, JsonObject body, bool patch, bool collectionsOnly)
        {
            var path = RegistryPath.Parse(entity.Key);
            var root = path.Kind == RegistryPathKind.Registry;
            var group = root ? null : _model.Groups[path.GroupType!];
            var names = root ? _model.Groups.Keys : group!.Resources.Keys;
            var attributes = (JsonObject)body.DeepClone();
            foreach (var name in names)
            {
                attributes.Remove(name);
            }

            if (collectionsOnly)
            {
                if (attributes.Count != 0)
                {
                    throw ServerErrors.With(root ? "groups_only" : "resources_only", entity.Key,
                        "POST to this entity accepts only nested collection maps.", ("name", attributes.First().Key));
                }

                _ownerPostCollections = body;
            }
            else
            {
                if (root)
                {
                    var capabilitiesRequested = attributes.ContainsKey("capabilities") && _previousCapabilities.Mutable("capabilities");
                    var modelRequested = attributes.ContainsKey("modelsource");
                    if (capabilitiesRequested)
                    {
                        await ApplyCapabilitiesAsync(attributes["capabilities"] is null ? null :
                            Map(attributes["capabilities"], "/capabilities"), patch).ConfigureAwait(false);
                    }

                    attributes.Remove("capabilities");

                    if (attributes.TryGetPropertyValue("modelsource", out var source))
                    {
                        await ApplyModelAsync(ServerJson.Own(source is null ? new JsonObject() : Map(source, "/modelsource"), _engine.Limits.Json)).ConfigureAwait(false);
                        names = _model.Groups.Keys;
                        attributes.Remove("modelsource");
                        foreach (var name in names)
                        {
                            attributes.Remove(name);
                        }
                    }

                    attributes.Remove("model");
                    if (!_capabilities.Mutable("entities") && (!capabilitiesRequested && !modelRequested ||
                        attributes.Any(property => !_model.Attributes.TryGetValue(property.Key, out var definition) ||
                            !definition.ReadOnly && property.Key is not ("registryid" or "epoch"))))
                    {
                        throw ServerErrors.Create("readonly", "/", "Registry entity metadata is not mutable in the enabled profile.");
                    }
                }

                Merge(entity, attributes, root ? _model.Attributes : group!.Attributes, patch,
                    root ? "registryid" : group!.Singular + "id", root ? _engine._options.RegistryId : path.GroupId!.Value);
                if (!root)
                {
                    _constraintGroups.Remove(entity.Key);
                }
            }

            foreach (var name in names)
            {
                if (body.TryGetPropertyValue(name, out var collection))
                {
                    await ApplyCollectionAsync(RegistryPath.Parse((root ? "" : entity.Key) + "/" + name),
                        Map(collection, entity.Key + "/" + name), patch).ConfigureAwait(false);
                }
            }
        }

        private async ValueTask ApplyCollectionAsync(RegistryPath path, JsonObject collection, bool patch)
        {
            if (!_capabilities.Mutable("entities"))
            {
                throw ServerErrors.Create("readonly", path.EscapedPath, "Entity collections are not mutable in the enabled profile.");
            }

            var key = ServerJson.Key(path);
            if (path.Kind == RegistryPathKind.ResourceCollection)
            {
                EnsureGroup(path);
            }
            else if (path.Kind == RegistryPathKind.VersionCollection && collection.Count == 0)
            {
                if (Find(ResourceKey(path)) is null)
                {
                    throw ServerErrors.Create("missing_versions", key, "A new Resource requires at least one Version.");
                }
                if (_flags.SetDefault is not null) { EnsureResource(path); }
            }

            foreach (var entry in collection.OrderBy(static entry => entry.Key, StringComparer.OrdinalIgnoreCase))
            {
                Work();
                var id = ParseId(entry.Key);
                var childPath = RegistryPath.Parse(key + "/" + Uri.EscapeDataString(id.Value));
                var body = Map(entry.Value, childPath.EscapedPath);
                switch (path.Kind)
                {
                    case RegistryPathKind.GroupCollection:
                        await ApplyContainerAsync(EnsureGroup(childPath), body, patch, false).ConfigureAwait(false);
                        break;
                    case RegistryPathKind.ResourceCollection:
                        ApplyResource(childPath, body, patch, false);
                        break;
                    case RegistryPathKind.VersionCollection:
                        ApplyAssignedVersion(EnsureResource(childPath), id.Value,
                            VersionInput(body, ResourceDefinition(childPath)), patch, false, generated: false);
                        break;
                    default:
                        throw new InvalidOperationException("The staged collection has an unsupported shape.");
                }
            }
        }

        private void ApplyResource(RegistryPath path, JsonObject body, bool patch, bool documentMode)
        {
            if (ApplyCrossReference(path, body, metaOnly: false, patch))
            {
                return;
            }

            var resource = EnsureResource(path);
            var definition = ResourceDefinition(path);
            CheckId(body, definition.Singular + "id", path.ResourceId!.Value, resource.Key);
            var previousDefault = ServerJson.Text(resource.Attributes, "defaultversionid");
            var versions = body.TryGetPropertyValue("versions", out var values) ? Map(values, resource.Key + "/versions") : null;
            if (documentMode && (body.ContainsKey("versions") || body.ContainsKey("meta")))
            {
                throw ServerErrors.With("extra_xregistry_header", resource.Key, "Complex Resource metadata requires the metadata view.",
                    ("name", body.ContainsKey("versions") ? "xRegistry-versions" : "xRegistry-meta"));
            }

            if (versions is not null)
            {
                var batchDefault = SemverBatchDefault(resource, definition, body, versions);
                foreach (var version in versions.OrderBy(static item => item.Key, StringComparer.OrdinalIgnoreCase))
                {
                    _ = ParseId(version.Key);
                    ApplyAssignedVersion(resource, version.Key,
                        VersionInput(Map(version.Value, resource.Key), definition), patch, false, generated: false,
                        defaultMembership: batchDefault is null ? null : version.Key == batchDefault);
                }
            }

            var versionInput = VersionInput(body, definition, resourceEnvelope: true);
            var explicitVersion = previousDefault is not null && versions?.ContainsKey(previousDefault) == true
                ? null : Identifier(versionInput, "versionid", resource.Key);
            var metaInput = body.TryGetPropertyValue("meta", out var metaValue) ? Map(metaValue, resource.Key + "/meta") : null;
            var chosen = previousDefault ?? explicitVersion;
            if (chosen is null)
            {
                chosen = _flags.SetDefault switch
                {
                    null => metaInput is null ? null : Identifier(metaInput, "defaultversionid", resource.Key),
                    "request" or "null" => null,
                    var requested => requested
                };
            }

            var applyDefault = chosen is not null ? versions?.ContainsKey(chosen) != true : versions is null || versions.Count == 0;
            if (patch && versionInput.Count == 0 && metaInput is not null && previousDefault is not null && !resource.IsNew)
            {
                applyDefault = false;
            }

            if (applyDefault)
            {
                if (previousDefault is not null && explicitVersion is not null && previousDefault != explicitVersion)
                {
                    throw ServerErrors.With("mismatched_id", resource.Key, "versionid does not match the previous default Version.",
                        ("singular", "version"), ("invalid_id", explicitVersion), ("expected_id", previousDefault));
                }

                var generated = chosen is null;
                ApplyAssignedVersion(resource, chosen ?? _headerGeneratedVersion,
                    versionInput, patch || documentMode, documentMode, generated);
            }

            if (metaInput is not null)
            {
                ApplyMeta(resource, metaInput, patch);
            }
        }

        private void ApplyMeta(Entity resource, JsonObject body, bool patch)
        {
            var path = RegistryPath.Parse(resource.Key);
            var definition = ResourceDefinition(path);
            if (IsIncrementalWot(definition) && body["compatibility"] is not null)
            {
                throw ServerErrors.With("invalid_attribute", resource.Key,
                    "Resource-wide compatibility does not classify separate incremental compatibility lines.",
                    ("name", "compatibility"));
            }
            var input = (JsonObject)body.DeepClone();
            if (_flags.SetDefault is not null)
            {
                input.Remove("defaultversionid");
                input.Remove("defaultversionsticky");
            }
            else if (patch && input.ContainsKey("defaultversionid") && !input.ContainsKey("defaultversionsticky"))
            {
                input["defaultversionsticky"] = input["defaultversionid"] is not null;
            }

            Merge(resource, input, definition.MetaAttributes, patch, definition.Singular + "id", path.ResourceId!.Value);
            resource.Attributes["readonly"] ??= false;
            resource.Attributes["defaultversionsticky"] ??= DefaultVersionSticky(definition);
            _resources.Add(resource.Key);
        }

        private Entity ApplyVersion(Entity resource, string versionId, JsonObject input, bool patch, bool documentMode,
            bool generated = false, bool? defaultMembership = null)
        {
            _ = ParseId(versionId);
            if (versionId is "null" or "request")
            {
                throw ServerErrors.With("malformed_id", _engine.Url(ServerJson.Key(_operation.Path)), "This Version identifier is reserved.", ("id", versionId));
            }

            var path = RegistryPath.Parse(resource.Key);
            var definition = ResourceDefinition(path);
            var key = resource.Key + "/versions/" + Uri.EscapeDataString(versionId);
            var entity = Find(key);
            var isNew = entity is null;
            var incremental = IsIncrementalWot(definition);
            var fixedLine = entity?.Attributes["compatibilityline"]?.DeepClone();
            var fixedWotId = entity?.Attributes["wotid"]?.DeepClone();
            if (isNew && !definition.SetVersionId && !generated)
            {
                throw ServerErrors.With("versionid_not_allowed", resource.Key, "This Resource type requires server-generated Version identifiers.",
                    ("plural", definition.Plural));
            }

            entity ??= New(key);
            CheckId(input, definition.Singular + "id", path.ResourceId!.Value, key);
            var attributes = (JsonObject)input.DeepClone();
            var oldAncestor = entity.Attributes["ancestorid"]?.DeepClone();
            var documentName = definition.Singular;
            var submittedDocuments = definition.HasDocument
                ? new[] { documentName, documentName + "base64", documentName + "url" }.Where(input.ContainsKey).ToArray()
                : [];

            if (_operation.ExpectedDocument is not null && submittedDocuments.Length != 0)
            {
                throw ServerErrors.Create("bad_request", key, "Derived metadata cannot replace the staged file or supply a locator.");
            }
            if (submittedDocuments.Length > 1)
            {
                throw ServerErrors.With("one_resource", key, "Only one Document representation may be supplied.",
                    ("list", string.Join(", ", documentName, documentName + "base64", documentName + "url")));
            }

            foreach (var name in submittedDocuments)
            {
                attributes.Remove(name);
            }

            if (!attributes.ContainsKey("ancestorid") && oldAncestor is not null)
            {
                attributes["ancestorid"] = oldAncestor;
            }

            if (attributes["ancestorid"] is JsonValue ancestor && ancestor.TryGetValue<string>(out var ancestorId) && ancestorId == "request")
            {
                attributes["ancestorid"] = versionId;
            }

            try
            {
                Merge(entity, attributes, definition.Attributes, patch, "versionid", versionId, defaultMembership);
            }
            catch (RegistryException exception) when (!definition.HasDocument &&
                exception.Diagnostic.Code == "unknown_attribute" &&
                exception.Data["xregistry.args"] is IReadOnlyDictionary<string, string> arguments &&
                arguments.TryGetValue("name", out var name) &&
                (name == documentName || name == documentName + "base64" || name == documentName + "url"))
            {
                // Core determines admission; unmodeled Document-form input retains its existing error.
                throw ServerErrors.With("hasdocument_violation", key, "This Resource type has no separate Document.", ("plural", definition.Plural));
            }
            entity.Attributes[definition.Singular + "id"] = path.ResourceId!.Value;
            if (incremental && !isNew &&
                !ServerJson.Equal(fixedLine, entity.Attributes["compatibilityline"]))
            {
                throw ServerErrors.With("invalid-line", key,
                    "An incremental revision's compatibility line, including its absence, cannot change.",
                    ("name", "compatibilityline"));
            }
            if (incremental && !isNew && !ServerJson.Equal(fixedWotId, entity.Attributes["wotid"]))
            {
                throw ServerErrors.With("invalid_attribute", key,
                    "An incremental revision's wotid must retain its Document identity.", ("name", "wotid"));
            }
            if (definition.HasDocument)
            {
                ApplyDocument(entity, resource, definition, input, submittedDocuments, patch, documentMode);
            }
            else if (documentMode || _operation.Document is not null)
            {
                throw ServerErrors.With("hasdocument_violation", key, "A separate Document cannot be supplied for this type.", ("plural", definition.Plural));
            }
            CheckVersionContentType(ServerJson.Text(entity.Attributes, "contenttype"), key, definition);

            if (isNew)
            {
                if (entity.Attributes["ancestorid"] is null)
                {
                    var existing = Children(resource.Key + "/versions").Where(version => version.Key != entity.Key).ToList();
                    entity.Attributes["ancestorid"] = existing.Count == 0 ? versionId : Id(Newest(existing, definition));
                }

                _newVersions.Add(key);
                Touch(resource);
            }

            _resources.Add(resource.Key);
            return entity;
        }

        private static void CheckVersionContentType(string? contentType, string key, RegistryResourceDefinition? definition = null)
        {
            if (contentType is null) { return; }
            if (!RegistryHeaderMetadata.TryParseConcreteMediaType(contentType, out var parsed))
            {
                throw ServerErrors.With("invalid_attribute", key, "The contenttype attribute must name a concrete media type.",
                    ("name", "contenttype"));
            }
            if (definition is not null && IsWotResource(definition) &&
                !string.Equals(parsed.MediaType, WotMediaType(definition), StringComparison.OrdinalIgnoreCase))
            {
                throw ServerErrors.With("invalid_attribute", key, "The media type is not registered for this WoT document kind.",
                    ("name", "contenttype"));
            }
        }

        private void ApplyDocument(Entity entity, Entity resource, RegistryResourceDefinition definition, JsonObject input,
            string[] submitted, bool patch, bool documentMode)
        {
            var name = definition.Singular;
            var previousUrl = entity.Original[name + "url"];
            if (submitted.Length != 0 && submitted[0] == name + "url" && input[submitted[0]] is not null)
            {
                if (_engine._options.DocumentReferencePolicy is null)
                {
                    throw ServerErrors.Create("document_reference_policy_required", entity.Key, "External Document references require an explicit host policy.");
                }

                var value = input[submitted[0]]!;
                var validated = ValidateMetadata(ServerJson.Own(new JsonObject { [name + "url"] = value.DeepClone() }, _engine.Limits.Json),
                    definition.Attributes, new() { Mode = RegistryMetadataMode.ClientInput, Model = _model, Limits = _engine.Limits.Json }, entity.Key);
                var reference = validated.Metadata.RootElement.GetProperty(name + "url").GetString()!;
                if (_context.RequireAbsoluteDocumentRedirect &&
                    (!UriSyntax.IsReference(reference, out var absoluteReference) || !absoluteReference))
                {
                    throw ServerErrors.With("invalid_attribute", entity.Key, "An absolute Document location is required.",
                        ("name", name + "url"));
                }
                _documentReferences.Add(DocumentReference(entity.Key, reference));
                entity.Attributes[name + "url"] = reference;
                entity.DocumentAction = RegistryDocumentAction.Remove;
                entity.DocumentInput = null;
                _requireEmptyBody |= documentMode;
                return;
            }

            entity.Attributes.Remove(name + "url");
            if (documentMode)
            {
                if (entity.IsNew && _operation.ContentType is null &&
                    DefaultOpenUsdDocumentMediaType(definition, entity.Attributes) is { } defaultContentType)
                {
                    entity.Attributes["contenttype"] = defaultContentType;
                }
                var stream = _operation.Document ?? Stream.Null;
                entity.DocumentInput = ct => _wotDocumentInput is { } wotDocument
                    ? ValueTask.FromResult(wotDocument)
                    : BoundedContent.ReadAsync(stream, _engine.Limits.MaxDocumentBytes, ct, requestBody: true);
            }
            else if (submitted.Length != 0)
            {
                var value = input[submitted[0]];
                if (value is null)
                {
                    entity.Document = [];
                    entity.DocumentAction = RegistryDocumentAction.Replace;
                }
                else if (_activeWotAssignment is { } assignment)
                {
                    entity.DocumentInput = _ => ValueTask.FromResult(assignment.Bytes);
                }
                else if (submitted[0] == name + "base64")
                {
                    if (value is not JsonValue base64 || !base64.TryGetValue<string>(out var text))
                    {
                        throw ServerErrors.With("invalid_attribute", entity.Key, "The base64 Document must be a string.", ("name", name + "base64"));
                    }

                    entity.DocumentInput = ct => ValueTask.FromResult(DecodeBase64Document(text, entity.Key, submitted[0], ct));
                }
                else
                {
                    entity.DocumentInput = ct =>
                    {
                        ct.ThrowIfCancellationRequested();
                        var contentType = ServerJson.Text(entity.Attributes, "contenttype") ??
                            _operation.ContentType ?? "application/json";
                        var format = definition.ResolveDocumentFormat(contentType);
                        byte[] bytes;
                        try
                        {
                            if (format == RegistryDocumentFormat.String && value is JsonValue scalar &&
                                scalar.TryGetValue<string>(out var text))
                            {
                                if (!RegistryDocumentTextEncoding.TryResolve(contentType, out var encoding, out _) ||
                                    !encoding.TryEncode(text, out var encoded))
                                {
                                    throw ServerErrors.With("invalid_attribute", entity.Key,
                                        "The inline Document cannot be encoded using its declared character encoding.", ("name", name));
                                }
                                bytes = encoded;
                            }
                            else
                            {
                                bytes = ServerJson.Encode(value, _engine.Limits.MaxDocumentBytes);
                            }
                        }
                        catch (RegistryException exception) when (exception.Diagnostic.Code == "too_large")
                        {
                            throw ServerErrors.Wrap(exception, "request_too_large", entity.Key);
                        }
                        CheckDocumentSize(bytes.Length, entity.Key);
                        return ValueTask.FromResult(bytes);
                    };
                }

                if (!input.ContainsKey("contenttype") && (submitted[0] == name && !patch || entity.Attributes["contenttype"] is null))
                {
                    entity.Attributes["contenttype"] = IsWotResource(definition)
                        ? WotMediaType(definition)
                        : DefaultOpenUsdDocumentMediaType(definition, entity.Attributes) ?? _operation.ContentType ?? "application/json";
                }
            }
            else if (entity.IsNew || previousUrl is not null && !patch)
            {
                entity.Document = [];
                entity.DocumentAction = RegistryDocumentAction.Replace;
            }
            else if (patch && previousUrl is not null)
            {
                entity.Attributes[name + "url"] = previousUrl.DeepClone();
            }

            _resources.Add(resource.Key);
        }

        private byte[] DecodeBase64Document(string text, string path, string name, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!System.Buffers.Text.Base64.IsValid(text, out var length))
            {
                throw ServerErrors.With("invalid_attribute", path, "The Document is not valid base64.", ("name", name));
            }

            cancellationToken.ThrowIfCancellationRequested();
            CheckDocumentSize(length, path);
            var bytes = new byte[length];
            if (!Convert.TryFromBase64String(text, bytes, out var written) || written != length)
            {
                throw ServerErrors.With("invalid_attribute", path, "The Document is not valid base64.", ("name", name));
            }

            return bytes;
        }

        private void CheckDocumentSize(int count, string path)
        {
            if (count > _engine.Limits.MaxDocumentBytes)
            {
                throw ServerErrors.Create("request_too_large", path, "The Document exceeds its byte budget.");
            }
        }

        private string GenerateVersionId(Entity resource, RegistryResourceDefinition definition)
        {
            var existing = Collection(resource.Key + "/versions");
            string id;
            do
            {
                Work();
                resource.NextVersion += BigInteger.One;
                id = resource.NextVersion.ToString(CultureInfo.InvariantCulture) + (definition.VersionMode == "semver" ? ".0.0" : "");
            }
            while (existing.Ids.Contains(id));
            return id;
        }

        private string? Identifier(JsonObject body, string name, string path)
        {
            if (!body.TryGetPropertyValue(name, out var value))
            {
                return null;
            }

            if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var id))
            {
                throw ServerErrors.With("invalid_attribute", path, "A supplied identifier must be a non-null string.", ("name", name));
            }

            _ = ParseId(id);
            return id;
        }

        private JsonObject VersionInput(JsonObject body, RegistryResourceDefinition definition, bool resourceEnvelope = false)
        {
            var attributes = (JsonObject)body.DeepClone();
            foreach (var attribute in definition.ResourceAttributes.Values)
            {
                if (attribute.ReadOnly || resourceEnvelope && attribute.Name is "meta" or "versions")
                {
                    attributes.Remove(attribute.Name);
                }
            }

            if (IsWotResource(definition) && attributes[definition.Singular] is JsonObject)
            {
                var original = OriginalWotInput(body);
                _wotInputs![attributes] = original;
            }
            return attributes;
        }

        private static JsonObject Map(JsonNode? value, string path) =>
            value as JsonObject ?? throw ServerErrors.Create("bad_request", path, "Collections and their entities must be non-null JSON objects.");

        private void Delete(RegistryPath path, JsonObject? body)
        {
            var key = ServerJson.Key(path);
            if (path.Kind is RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or RegistryPathKind.VersionCollection)
            {
                if (path.Kind == RegistryPathKind.ResourceCollection)
                {
                    Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!)));
                }
                else if (path.Kind == RegistryPathKind.VersionCollection)
                {
                    Require(ResourceKey(path));
                    if (_flags.SetDefault is not null) { EnsureResource(path); }
                }

                if (body is null)
                {
                    foreach (var entity in Children(key))
                    {
                        if (path.Kind == RegistryPathKind.ResourceCollection && IgnoreReadonly(RegistryPath.Parse(entity.Key)))
                        {
                            continue;
                        }

                        DeleteEntity(entity, new JsonObject());
                    }
                }
                else
                {
                    foreach (var entry in body)
                    {
                        var id = ParseId(entry.Key);
                        var childKey = key + "/" + Uri.EscapeDataString(id.Value);
                        var child = Find(childKey);
                        var input = Map(entry.Value, key);
                        if (child is not null)
                        {
                            DeleteEntity(child, input);
                        }
                        else
                        {
                            var idName = path.Kind switch
                            {
                                RegistryPathKind.GroupCollection => _model.Groups[path.GroupType!].Singular + "id",
                                RegistryPathKind.ResourceCollection => ResourceDefinition(path).Singular + "id",
                                _ => "versionid"
                            };
                            CheckId(input, idName, id.Value, childKey);
                        }
                    }
                }
            }
            else
            {
                var entity = Require(key);
                var input = body ?? new JsonObject();
                if (_operation.OpcUaDeleteEpoch is { } expected)
                {
                    CheckOpcUaDelete(path, entity, expected);
                }
                if (_flags.Epoch is { } epoch && !_flags.Ignore.Contains("epoch"))
                {
                    if (path.Kind == RegistryPathKind.Resource)
                    {
                        input["meta"] = new JsonObject { ["epoch"] = epoch.DeepClone() };
                    }
                    else
                    {
                        input["epoch"] = epoch.DeepClone();
                    }
                }

                DeleteEntity(entity, input);
            }
        }

        private void CheckOpcUaDelete(RegistryPath path, Entity entity, uint expected)
        {
            var counter = entity;
            if (path.Kind == RegistryPathKind.Version)
            {
                if (!ResourceDefinition(path).HasDocument ||
                    ChildCount(ResourceKey(path) + "/versions") <= 1)
                {
                    throw ServerErrors.Create("invalid_state", entity.Key, "The only Version cannot be deleted independently.");
                }
            }
            else if (path.Kind == RegistryPathKind.Resource && !ResourceDefinition(path).HasDocument)
            {
                var versions = Children(entity.Key + "/versions");
                if (ResourceDefinition(path).MaxVersions != 1 || versions.Count != 1)
                {
                    throw ServerErrors.Create("unsupported_operation", entity.Key, "A native metadata Resource requires a sole Version.");
                }
                counter = versions[0];
            }
            if (expected != 0 && (counter.Original["epoch"] is not { } epoch ||
                ServerJson.Unsigned(epoch, counter.Key) != expected))
            {
                throw ServerErrors.Create("mismatched_epoch", entity.Key, "The native Delete precondition failed.");
            }
        }

        private void DeleteEntity(Entity entity, JsonObject input)
        {
            Work();
            var path = RegistryPath.Parse(entity.Key);
            if (path.Kind == RegistryPathKind.Resource)
            {
                var definition = ResourceDefinition(path);
                CheckId(input, definition.Singular + "id", path.ResourceId!.Value, entity.Key);
                if (input.ContainsKey("epoch") && (input["meta"] as JsonObject)?.ContainsKey("epoch") != true)
                {
                    throw ServerErrors.Create("misplaced_epoch", entity.Key, "A Resource deletion guard belongs in meta.epoch.");
                }

                Guard(entity, input["meta"] as JsonObject ?? new JsonObject(), definition.Singular + "id", path.ResourceId!.Value);
                if (ServerJson.Boolean(entity.Attributes, "readonly"))
                {
                    throw ServerErrors.With(_flags.Ignore.Contains("readonly") ? "bad_flag" : "readonly", entity.Key,
                        "A cascade cannot omit a readonly Resource while deleting its parent.", ("flag", "ignore"));
                }

                CheckRemovalPromise(entity);
                foreach (var version in Children(entity.Key + "/versions"))
                {
                    DeleteEntity(version, new JsonObject());
                }

                Touch(Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!))));
            }
            else if (path.Kind == RegistryPathKind.Group)
            {
                var group = _model.Groups[path.GroupType!];
                Guard(entity, input, group.Singular + "id", path.GroupId!.Value);
                CheckRemovalPromise(entity);
                foreach (var type in group.Resources.Keys)
                {
                    foreach (var resource in Children(entity.Key + "/" + type))
                    {
                        DeleteEntity(resource, new JsonObject());
                    }
                }

                Touch(Require("/"));
            }
            else if (path.Kind == RegistryPathKind.Version)
            {
                if (_operation.Path.Kind != RegistryPathKind.VersionCollection)
                {
                    CheckId(input, ResourceDefinition(path).Singular + "id", path.ResourceId!.Value, entity.Key);
                }
                Guard(entity, input, "versionid", path.VersionId!.Value);
                if (_operation.OpcUaDeleteEpoch is not null) { CheckRemovalPromise(entity); }
                var resource = Require(ResourceKey(path));
                if (ServerJson.Boolean(resource.Attributes, "readonly"))
                {
                    throw ServerErrors.Create("readonly", resource.Key, "This Resource is read-only.");
                }

                Touch(resource);
                _resources.Add(resource.Key);
            }
            else
            {
                throw ServerErrors.Create("action_not_supported", entity.Key, "This entity cannot be deleted.");
            }

            entity.Deleted = true;
            entity.Dirty = true;
            RemoveMember(entity.Key);
        }
    }
}
