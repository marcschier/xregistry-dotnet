// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Server;

namespace XRegistry.Federation;

internal static class MqttShortReadSource
{
    internal static async ValueTask<(RegistryJson Result, RegistryResourceDefinition? ResourceType)> ReadAsync(
        IFederationReadSource source, MqttShortReadRequest request, RegistryJsonLimits limits,
        Func<NativeRegistryContext, string> originLabel,
        CancellationToken cancellationToken, string? requestedSpecVersion = null,
        MqttNativeRequest? native = null, Uri? broker = null, Func<NativeRegistryContext, bool>? discloseRegistryUri = null)
    {
        var operation = request.Operation switch
        {
            "model" => FederationOperation.Model,
            "capabilities" => FederationOperation.Capabilities,
            "entity" => FederationOperation.Entity,
            "collection" => FederationOperation.Collection,
            "document" => FederationOperation.Document,
            _ => throw new FederationException(FederationErrorCode.UnsupportedOperation, "Unsupported MQTT short read.")
        };
        var target = request.Target.EscapedPath;
        var evidence = CaptureSourceEvidence(source, checkOwner: operation != FederationOperation.Capabilities);
        var (context, model, _) = evidence;
        RegistryResourceDefinition? resource = null;
        if (operation == FederationOperation.Document)
        {
            if (model is null)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation, "The source does not expose its applicable Model.");
            }
            if (!model.Groups.TryGetValue(request.Target.GroupType!, out var group) ||
                !group.Resources.TryGetValue(request.Target.ResourceType!, out resource))
            {
                throw FederationJson.Invalid("The MQTT short read target type is not in the exposed Model.");
            }
            if (!resource.HasDocument)
            {
                operation = FederationOperation.Entity;
            }
        }
        else if (model is not null && request.Target.GroupType is { } groupType &&
            (!model.Groups.TryGetValue(groupType, out var declared) ||
             request.Target.ResourceType is { } resourceType && !declared.Resources.TryGetValue(resourceType, out resource)))
        {
            throw FederationJson.Invalid("The MQTT short read target type is not in the exposed Model.");
        }
        var selector = request.Label is null ? null : new FederationLabelSelector(request.Label, request.Value!);
        var read = await source.ReadAsync(new(operation, target, selector), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        RequireSourceEvidence(source, evidence, read.Context, requestedSpecVersion, target);
        if ((operation is FederationOperation.Model or FederationOperation.Capabilities or FederationOperation.Entity ||
             operation == FederationOperation.Collection && selector is null) &&
            !FederationSyntax.SameXid(read.SelectedXid, target, operation == FederationOperation.Collection))
        {
            throw FederationJson.Invalid("The MQTT source returned metadata for a different target.");
        }
        if (operation == FederationOperation.Document && read.Document is null)
        {
            if (native is not null)
            {
                throw new RegistryException(new("data_retrieval_error", target,
                    "The serving Registry did not obtain the selected Document bytes."));
            }
            throw new FederationException(FederationErrorCode.Unavailable, "The binding did not obtain the selected Document bytes.");
        }
        if (operation != FederationOperation.Document && read.Document is not null)
        {
            throw FederationJson.Invalid("A metadata read cannot return Document bytes.");
        }
        if (operation == FederationOperation.Document)
        {
            var selected = FederationSyntax.Xid(read.SelectedXid);
            if (selected.Length != 6 || request.Target.VersionId is { } version && selected[5] != version.Value)
            {
                throw FederationJson.Invalid("The MQTT source must identify the supplying exact Version.");
            }
        }

        var collection = operation == FederationOperation.Collection;
        var budget = new FederationReadBudget();
        var label = CacheOriginLabels(originLabel);
        if (read.Metadata.ValueKind != JsonValueKind.Undefined)
        {
            budget.CheckObjectBytes(read.Metadata.GetRawText().Length);
            FederationJson.CountWork(read.Metadata, budget, cancellationToken);
        }
        var members = new List<(string Name, JsonElement Value, string Xid)>();
        if (collection && selector is null)
        {
            if (model is null)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation, "Collection navigation requires the source Model.");
            }
            if (FederationJson.Required(read.Metadata, "complete").ValueKind != JsonValueKind.True)
            {
                throw FederationJson.Invalid("An MQTT collection read cannot return a partial collection.");
            }
            RequireMatchingMetadataXid(read.Metadata, target, collection: true);
            var entities = FederationJson.Required(read.Metadata, "entities");
            FederationJson.RequireObject(entities);
            foreach (var member in entities.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                RequireMemberId(member.Name);
                var xid = target.TrimEnd('/') + "/" + Uri.EscapeDataString(member.Name);
                var token = DocumentViewNavigation.PointerToken(member.Name);
                members.Add((member.Name, Rebase(member.Value, model, xid, "/" + token,
                    "/entities/" + token, limits, budget, native, broker, cancellationToken), xid));
            }
        }
        else if (collection)
        {
            if (model is null)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation, "Collection navigation requires the source Model.");
            }
            var parts = FederationSyntax.Xid(read.SelectedXid);
            if (parts.Length < 2 ||
                !FederationSyntax.SameXid(DocumentTreeFormat.XidPath(parts[..^1]), target, collection: true))
            {
                throw FederationJson.Invalid("A collection selector must select a direct member of the requested collection.");
            }
            var name = parts[^1];
            members.Add((name, Rebase(FederationJson.Required(read.Metadata, "entity"), model, read.SelectedXid,
                "/" + DocumentViewNavigation.PointerToken(name),
                "/entity", limits, budget, native, broker, cancellationToken),
                read.SelectedXid));
        }
        JsonElement documentMetadata = default;
        if (read.Document is { } document)
        {
            if (native is not null)
            {
                var metadata = await source.ReadAsync(new(FederationOperation.Entity, target), cancellationToken).ConfigureAwait(false);
                RequireSourceEvidence(source, evidence, metadata.Context, requestedSpecVersion, target);
                if (!FederationSyntax.SameXid(metadata.SelectedXid, target))
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The document metadata changed target.");
                }
                documentMetadata = Rebase(FederationJson.Required(metadata.Metadata, "entity"), model!, target, "",
                    "/entity", limits, budget, native, broker, cancellationToken);
            }
            if (native is not null && !MqttShortReadReply.CompatibleDocumentTypes(document.ContentType,
                MqttShortReadReply.DocumentContentType(documentMetadata)))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The selected Document and its metadata do not agree on a valid media type.");
            }
            if (4L * ((document.Length + 2L) / 3) > limits.MaxBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The selected Document cannot fit in an MQTT reply.");
            }
        }
        var result = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WritePropertyName("value");
            if (collection)
            {
                writer.WriteStartObject();
                foreach (var member in members)
                {
                    writer.WritePropertyName(member.Name);
                    member.Value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            else if (read.Document is { } bytes)
            {
                if (native is not null)
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName("metadata");
                    MqttNativeResourceRoute.WriteMetadata(writer, documentMetadata, resource!.Singular, cancellationToken);
                    writer.WritePropertyName("document");
                }
                writer.WriteStartObject();
                writer.WriteBase64String("base64", bytes.ExactBytes);
                if (bytes.ContentType is { } contentType)
                {
                    writer.WriteString("contenttype", contentType);
                }
                writer.WriteEndObject();
                if (native is not null) { writer.WriteEndObject(); }
            }
            else
            {
                var metadata = operation == FederationOperation.Entity
                    ? Rebase(FederationJson.Required(read.Metadata, "entity"), model ??
                        throw new FederationException(FederationErrorCode.UnsupportedOperation, "Entity navigation requires the source Model."),
                        read.SelectedXid, "", "/entity", limits, budget, native, broker, cancellationToken)
                    : read.Metadata;
                if (native is not null && operation == FederationOperation.Capabilities)
                {
                    // The source-only route has no cursor store, even when the upstream Registry does.
                    var projection = new MqttCapabilityProjection(false, false, false, false, false);
                    projection.Project(RegistryJson.FromElement(metadata, limits), false, limits).RootElement.WriteTo(writer);
                }
                else { metadata.WriteTo(writer); }
            }
            var disclose = discloseRegistryUri?.Invoke(context) != false;
            WriteOrigin(writer, "origin", collection ? target : read.SelectedXid, context, label, disclose);
            if (collection)
            {
                writer.WriteStartObject("memberorigins");
                foreach (var member in members)
                {
                    if (read.MemberOrigins is { } origins)
                    {
                        var origin = origins[member.Name];
                        WriteOrigin(writer, member.Name, origin.SelectedXid, origin.Context, label,
                            origin.Context == context ? disclose : discloseRegistryUri?.Invoke(origin.Context) != false);
                    }
                    else { WriteOrigin(writer, member.Name, member.Xid, read.Context, label, disclose); }
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }, limits);
        return (result, resource);
    }

    private static JsonElement Rebase(JsonElement metadata, RegistryModel model, string xid, string targetPointer,
        string sourcePointer, RegistryJsonLimits limits, FederationReadBudget budget, MqttNativeRequest? native,
        Uri? broker, CancellationToken cancellationToken)
    {
        FederationJson.RequireObject(metadata);
        var entity = JsonNode.Parse(metadata.GetRawText(), documentOptions: new() { MaxDepth = limits.MaxDepth })!.AsObject();
        var rootParts = FederationSyntax.Xid(xid);
        List<(JsonObject Entity, string[] Path)>? api = native is { UsesDocumentProjection: false } ? [] : null;
        DocumentViewNavigation.Rebase(entity, rootParts, model, targetPointer, sourcePointer,
            fragmentBudget: budget, validate: CheckNavigation, cancellationToken: cancellationToken);
        if (api is not null)
        {
            if (broker is null || native?.TopicBase is not { } topicBase)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "The Registry cannot supply API-view MQTT navigation without its broker and topic base.");
            }
            foreach (var (value, path) in api)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = DocumentTreeFormat.XidPath(path);
                value.Remove("shortself");
                value["self"] = Link(target);
                foreach (var name in DocumentViewNavigation.Collections(model, path))
                {
                    if (value.ContainsKey(name + "url") || value.ContainsKey(name))
                    {
                        value[name + "url"] = Link(target.TrimEnd('/') + "/" + name);
                    }
                }
                if (path.Length == 4) { value["metaurl"] = Link(target + "/meta"); }
                if (path.Length == 5 && value["defaultversionid"] is JsonValue defaultId)
                {
                    if (!defaultId.TryGetValue<string>(out var id) || !FederationSyntax.Id(id))
                    {
                        throw FederationJson.Invalid("A Meta default must identify a Version.");
                    }
                    value["defaultversionurl"] = Link(DocumentTreeFormat.XidPath([.. path[..4], "versions", id]));
                }
                if (path.Length is not (4 or 6)) { continue; }
                var type = DocumentTreeFormat.Resource(model, path);
                if (!type.HasDocument)
                {
                    value.Remove("documenturl");
                    continue;
                }
                var external = value[type.Singular + "url"];
                if (external is null) { value["documenturl"] = Link(target, document: true); }
                else if (external is JsonValue locator && locator.TryGetValue<string>(out var url) &&
                    MqttNativeReadReply.IsDocumentUrl(url) && !DocumentUriReference.HasAuthoredUserInfo(url))
                {
                    value["documenturl"] = url;
                }
                else
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The external Document has no absolute retrieval URL.");
                }
            }

            string Link(string target, bool document = false)
            {
                var link = MqttNavigationAddress.EncodeRead(broker, topicBase, target, null, document);
                budget.ChargeWork(link.Length);
                return link;
            }
        }
        return RegistryJson.Parse(entity.ToJsonString(), limits).RootElement;

        void CheckNavigation(JsonObject value, string[] parts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.TryGetPropertyValue("xid", out var suppliedXid) &&
                (suppliedXid is not JsonValue jsonXid || !jsonXid.TryGetValue<string>(out var text) ||
                 text is null || !FederationSyntax.SameXid(text, DocumentTreeFormat.XidPath(parts))))
            {
                throw FederationJson.Invalid("The MQTT source metadata contradicts its selected XID.");
            }
            api?.Add((value, parts));
            if (native?.UsesDocumentProjection == true && parts.Length is 4 or 6)
            {
                value.Remove("documenturl");
            }
            var pointer = sourcePointer;
            foreach (var part in parts.AsSpan(rootParts.Length))
            {
                budget.ChargeWork(1L + part.Length);
                pointer += "/" + DocumentViewNavigation.PointerToken(part);
            }
            CheckLink(value, "self", pointer, required: true);
            foreach (var name in DocumentViewNavigation.Collections(model, parts))
            {
                budget.ChargeWork(1L + name.Length);
                JsonObject? members = null;
                if (value.TryGetPropertyValue(name, out var included))
                {
                    members = included as JsonObject ??
                        throw FederationJson.Invalid("An MQTT document-view collection must be an object.");
                    foreach (var member in members)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Key.Length);
                        RequireMemberId(member.Key);
                    }
                    if (value.TryGetPropertyValue(name + "count", out var declared) &&
                        (declared is not JsonValue jsonCount || !jsonCount.TryGetValue<ulong>(out var count) ||
                         count != (ulong)members.Count))
                    {
                        throw FederationJson.Invalid("An MQTT document-view collection count contradicts its members.");
                    }
                }
                CheckLink(value, name + "url",
                    members is not null ? pointer + "/" + DocumentViewNavigation.PointerToken(name) : null);
            }
            if (parts.Length == 4)
            {
                var meta = value["meta"] as JsonObject;
                if (meta is not null && meta.ContainsKey("xref") && value["versions"] is JsonObject { Count: > 0 })
                {
                    throw FederationJson.Invalid("A document-view alias cannot contain its target's Version metadata.");
                }
                CheckLink(value, "metaurl", meta is null ? null : pointer + "/meta", required: true);
                if (meta is not null)
                {
                    var defaultId = meta["defaultversionid"] is JsonValue jsonId &&
                        jsonId.TryGetValue<string>(out var id) ? id : null;
                    CheckLink(meta, "defaultversionurl", defaultId is not null &&
                        value["versions"] is JsonObject versions && versions[defaultId] is JsonObject
                            ? pointer + "/versions/" + DocumentViewNavigation.PointerToken(defaultId) : null,
                        required: defaultId is not null);
                }
            }
            else if (parts.Length == 5)
            {
                if (value.TryGetPropertyValue("xref", out var alias))
                {
                    _ = DocumentViewNavigation.RequireLocalAliasTarget(model, DocumentTreeFormat.Resource(model, parts),
                        alias is JsonValue json && json.TryGetValue<string>(out var target) ? target : null);
                    foreach (var member in value)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Key.Length);
                        if (DocumentViewNavigation.IsAliasTargetState(member.Key))
                        {
                            throw FederationJson.Invalid("A document-view alias Meta cannot contain projected target state.");
                        }
                    }
                }
                if (rootParts.Length == 5)
                {
                    CheckLink(value, "defaultversionurl", null, required: value.ContainsKey("defaultversionid"));
                }
            }
        }

        void CheckLink(JsonObject value, string member, string? pointer, bool required = false)
        {
            if (!value.TryGetPropertyValue(member, out var node) && !required)
            {
                return;
            }
            if (node is JsonValue json && json.TryGetValue<string>(out var link) && link is not null)
            {
                if (pointer is not null && link.StartsWith('#') &&
                    DocumentViewNavigation.DecodeFragment(link, budget, cancellationToken) == pointer)
                {
                    return;
                }
                if (pointer is null && UriSyntax.IsReference(link, out var absolute, out var hasUserInfo) &&
                    absolute && !hasUserInfo)
                {
                    return;
                }
            }
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The MQTT read cannot represent a navigation link to its intended target.");
        }
    }

    private static void RequireMatchingMetadataXid(JsonElement metadata, string xid, bool collection = false)
    {
        if (metadata.TryGetProperty("xid", out var value) &&
            (value.ValueKind != JsonValueKind.String ||
             !FederationSyntax.SameXid(value.GetString()!, xid, collection)))
        {
            throw FederationJson.Invalid("The MQTT source metadata contradicts its selected XID.");
        }
    }

    private static void RequireMemberId(string name)
    {
        if (!FederationSyntax.Id(name))
        {
            throw FederationJson.Invalid("An MQTT collection member must use a valid Core ID.");
        }
    }

    internal static (NativeRegistryContext Context, RegistryModel? Model, FederationResolutionOwner? Owner)
        CaptureSourceEvidence(IFederationReadSource source, bool checkOwner = true) =>
        (source.Context, source.Model, checkOwner ? ResolutionOwner(source.Capabilities) : null);

    internal static void RequireSourceEvidence(IFederationReadSource source,
        (NativeRegistryContext Context, RegistryModel? Model, FederationResolutionOwner? Owner) expected,
        NativeRegistryContext readContext, string? requestedSpecVersion, string target)
    {
        if (readContext != expected.Context || source.Context != expected.Context ||
            !ReferenceEquals(source.Model, expected.Model))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The MQTT read changed source context or model.");
        }
        if (requestedSpecVersion is null && expected.Owner is null) { return; }
        var capabilities = source.Capabilities;
        if (expected.Owner is { } owner && ResolutionOwner(capabilities) != owner)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The MQTT read changed its resolution owner.");
        }
        if (requestedSpecVersion is null) { return; }
        if (!RequestFlags.IsCurrentSpecVersion(requestedSpecVersion) ||
            capabilities.ValueKind != JsonValueKind.Object ||
            !capabilities.TryGetProperty("specversions", out var versions) ||
            versions.ValueKind != JsonValueKind.Array || versions.GetArrayLength() != 1 ||
            versions[0].ValueKind != JsonValueKind.String || !RequestFlags.IsCurrentSpecVersion(versions[0].GetString()))
        {
            throw new RegistryException(new("unsupported_specversion", target,
                "The selected source does not establish a representation for the requested specification version."));
        }
    }

    private static FederationResolutionOwner ResolutionOwner(JsonElement capabilities) =>
        capabilities.ValueKind == JsonValueKind.Undefined ? FederationResolutionOwner.Consumer :
            FederationCapabilities.GetResolutionOwner(capabilities);

    internal static Func<NativeRegistryContext, string> CacheOriginLabels(Func<NativeRegistryContext, string> originLabel)
    {
        var labels = new Dictionary<NativeRegistryContext, string>();
        return context =>
        {
            if (!labels.TryGetValue(context, out var label))
            {
                label = originLabel(context);
                if (string.IsNullOrEmpty(label))
                {
                    throw new InvalidOperationException("An MQTT origin label must be nonempty.");
                }
                labels.Add(context, label);
            }
            return label;
        };
    }

    internal static void WriteOrigin(Utf8JsonWriter writer, string name, string xid, NativeRegistryContext context,
        Func<NativeRegistryContext, string> originLabel, bool discloseRegistryUri)
    {
        writer.WriteStartObject(name);
        writer.WriteString("source", originLabel(context));
        writer.WriteString("selectedxid", xid);
        writer.WriteString("revision", context.IsImmutable ? context.Revision : null);
        if (discloseRegistryUri && context.RegistryUri is { } identity)
        {
            writer.WriteString("registryuri", FederationSyntax.RegistryIdentity(identity));
        }
        if (context.CatalogOrigin is { } catalog)
        {
            writer.WriteStartObject("catalog");
            writer.WriteString("source", originLabel(catalog.CatalogContext));
            writer.WriteString("selectedxid", catalog.DescriptionVersionXid);
            writer.WritePropertyName("advertisement");
            catalog.Advertisement.Data.WriteTo(writer);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}
