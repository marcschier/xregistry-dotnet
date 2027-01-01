// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using XRegistry.Federation;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.AspNetCore;

/// <summary>Maps the bounded HTTP projection for one already verified Publication snapshot.</summary>
public static class PublicationEndpointRouteBuilderExtensions
{
    /// <summary>The reserved path, relative to the local Registry mount, that serves the open-record context.</summary>
    public const string ContextPath = "/.well-known/xregistry-open";

    /// <summary>The Publication relation URI used to link the projected Registry root to its open record.</summary>
    public const string ContextRelation = PublicationHttpContext.Relation;

    /// <summary>Redirects a moving Publication channel root to its selected immutable Registry mount.</summary>
    /// <remarks>
    /// The opener must enforce caller access and return a verified channel selection, or null when the
    /// channel is unavailable. Mount each admitted snapshot separately at the snapshot prefix followed by
    /// its manifest digest without the algorithm prefix. Mounts must never be reused for another snapshot.
    /// Endpoint authorization can also be applied to the returned convention builder.
    /// </remarks>
    public static IEndpointConventionBuilder MapPublicationChannelRedirect(this IEndpointRouteBuilder endpoints,
        string channelRoot, string snapshotRootPrefix,
        Func<HttpContext, CancellationToken, ValueTask<PublicationOpenedSnapshot?>> openChannel)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(channelRoot);
        ArgumentNullException.ThrowIfNull(snapshotRootPrefix);
        ArgumentNullException.ThrowIfNull(openChannel);
        if (channelRoot.Length == 0 || !RegistryEndpointRouteBuilderExtensions.IsLiteralMountPath(channelRoot))
        {
            throw new ArgumentException("Specify a nonempty literal channel root path.", nameof(channelRoot));
        }
        if (snapshotRootPrefix.Length == 0 ||
            !RegistryEndpointRouteBuilderExtensions.IsLiteralMountPath(snapshotRootPrefix) ||
            channelRoot.Equals(snapshotRootPrefix, StringComparison.OrdinalIgnoreCase) ||
            channelRoot.StartsWith(snapshotRootPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Specify a nonempty literal snapshot prefix outside the channel route.",
                nameof(snapshotRootPrefix));
        }

        return endpoints.MapMethods(channelRoot, [HttpMethods.Get, HttpMethods.Head], (RequestDelegate)RedirectAsync);

        async Task RedirectAsync(HttpContext http)
        {
            http.Response.Headers.CacheControl = "private, no-store";
            var token = http.RequestAborted;
            PublicationOpenedSnapshot? snapshot;
            try
            {
                snapshot = await openChannel(http, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                snapshot?.CheckRetainedContextPolicy(token);
            }
            catch (PublicationException exception) when (exception.Code == "policy_denied")
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (snapshot is null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (snapshot.OpenRecord.Channel is null)
            {
                throw new InvalidOperationException("The opener did not return a verified channel selection.");
            }

            var mount = new PathString(snapshotRootPrefix + "/" + snapshot.Manifest.SnapshotId);
            var location = http.Request.PathBase.Add(mount).ToUriComponent() +
                http.Request.QueryString.ToUriComponent();
            await Results.LocalRedirect(location, preserveMethod: true).ExecuteAsync(http).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Maps the Registry and serves the exact xregistry-open record retained by a verified snapshot.
    /// The backend must use read-only persistence; the caller must have constructed it from the snapshot's
    /// captured Registry bytes and matching model. Use <see cref="MapPublicationSnapshotAsync"/>
    /// when the record repeats constituent sources.
    /// </summary>
    public static IEndpointConventionBuilder MapPublicationSnapshot(this IEndpointRouteBuilder endpoints,
        IReadOnlyRegistryHostBackend backend, PublicationOpenedSnapshot snapshot, RegistryHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        options = PrepareProjection(backend, snapshot, options);
        if (snapshot.OpenRecord.HasRepeatedSources)
        {
            throw new ArgumentException("Verify repeated Publication sources with MapPublicationSnapshotAsync.", nameof(snapshot));
        }
        return endpoints.MapXRegistry(backend, options);
    }

    /// <summary>Maps a read-only snapshot after verifying any repeated source list against its composition record.</summary>
    /// <remarks>The caller must construct the backend from the verified snapshot's captured Registry and model.
    /// This does not open or reconstruct any constituent snapshot.</remarks>
    public static async ValueTask<IEndpointConventionBuilder> MapPublicationSnapshotAsync(this IEndpointRouteBuilder endpoints,
        IReadOnlyRegistryHostBackend backend, PublicationOpenedSnapshot snapshot, RegistryHttpOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        cancellationToken.ThrowIfCancellationRequested();
        options = PrepareProjection(backend, snapshot, options);
        if (snapshot.OpenRecord.HasRepeatedSources)
        {
            if (!snapshot.Manifest.Extensions.ContainsKey(PublicationComposition.ExtensionUri))
            {
                throw new ArgumentException("A Publication projection cannot repeat sources without a composition record.", nameof(snapshot));
            }
            _ = await snapshot.ReadCompositionAsync(cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return endpoints.MapXRegistry(backend, options);
    }

    private static RegistryHttpOptions PrepareProjection(IReadOnlyRegistryHostBackend backend,
        PublicationOpenedSnapshot snapshot, RegistryHttpOptions? options)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!backend.IsReadOnly)
        {
            throw new ArgumentException("A Publication snapshot projection requires a read-only backend.", nameof(backend));
        }

        var exactContextBytes = snapshot.OpenRecord.GetExactBytes();
        if (exactContextBytes.Length > backend.Limits.MaxResponseBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(snapshot),
                "The open-record context exceeds the backend response byte budget.");
        }
        var capturedBytes = snapshot.GetExactRegistryBytes();
        var capturedRoot = RegistryJson.Parse(capturedBytes, backend.Limits.Json with { MaxBytes = capturedBytes.Length });
        var capturedId = RegistryIdOf(capturedRoot);
        if (!RegistryId.IsValid(capturedId) || !HasRegistryRootXid(capturedRoot.RootElement))
        {
            throw new ArgumentException("The captured Registry must declare a valid Registry ID and any XID must be the root XID.",
                nameof(snapshot));
        }
        var capturedModel = ReadCapturedModel("model");
        var capturedModelSource = ReadCapturedModel("modelsource");
        var exportModel = capturedModel.ValueKind == JsonValueKind.Undefined ? CompileLocalModelSource() : capturedModel;
        var exportGroups = JsonChild(exportModel, "groups");
        var rootFields = ExcludedCollectionFields(exportGroups, excludeCounts: true);
        rootFields.UnionWith(s_rootConfigurationFields);

        return (options ?? new RegistryHttpOptions()) with
        {
            PublicationContextBytes = exactContextBytes,
            CheckPublicationRead = CheckRetainedRead
        };

        bool CheckRetainedRead(RegistryResult? result, PreparedResponse? response, bool exportEquivalent, CancellationToken token)
        {
            snapshot.CheckRetainedContextPolicy(token);
            if (result is not null)
            {
                foreach (var document in result.InlinedDocuments)
                {
                    var descriptor = CheckInlineDocumentRead(snapshot, document.VersionXid, token);
                    if (document.Length != descriptor.Size)
                    {
                        throw new PublicationException("size_mismatch", "", "An inlined Document differs from its retained length.");
                    }
                    if (!string.Equals(document.Digest, descriptor.Digest, StringComparison.Ordinal))
                    {
                        throw new PublicationException("digest_mismatch", "", "An inlined Document differs from its retained digest.");
                    }
                }
            }
            var isExport = exportEquivalent || result?.Path.Kind == RegistryPathKind.Export;
            if (response is { AdvertisesPublicationContext: true } ||
                response is { StatusCode: 200 } && isExport)
            {
                if (!string.Equals(RegistryIdOf(result?.Metadata), capturedId, StringComparison.Ordinal) ||
                    !HasRegistryRootXid(result?.Metadata?.RootElement ?? default))
                {
                    throw new PublicationException("registry_identity_mismatch", "",
                        "The projected Registry ID or root XID does not identify the captured Registry.");
                }
            }
            if (response is { StatusCode: 200 } && result is not null)
            {
                var metadata = result.Metadata?.RootElement ?? default;
                var verifyInlineBytes = backend is not RegistryEngine;
                if ((verifyInlineBytes || snapshot.HasVersionPolicy) && !result.IsDocument &&
                    metadata.ValueKind == JsonValueKind.Object)
                {
                    VerifyMetadataDocuments(snapshot, capturedRoot.RootElement, exportModel, result, metadata, verifyInlineBytes, token);
                }
                if (result.Path.Kind is RegistryPathKind.Model or RegistryPathKind.ModelSource)
                {
                    VerifyModel(result.Path.Kind == RegistryPathKind.Model ? capturedModel : capturedModelSource, metadata, token);
                }
                else if (!result.IsDocument &&
                    result.Path.Kind is (RegistryPathKind.Group or RegistryPathKind.Resource or RegistryPathKind.Meta or RegistryPathKind.Version))
                {
                    var path = result.Path;
                    var retained = FindRetainedEntity(capturedRoot.RootElement, path);
                    var owner = path.Kind is RegistryPathKind.Meta or RegistryPathKind.Version
                        ? FindRetainedResource(capturedRoot.RootElement, path) : default;
                    if (path.Kind == RegistryPathKind.Meta && owner.ValueKind == JsonValueKind.Object)
                    {
                        VerifyProjectedXref(retained, metadata);
                    }
                    if (path.Kind == RegistryPathKind.Version && IsRetainedAlias(owner))
                    {
                        var supplying = FindRetainedSupplyingVersion(capturedRoot.RootElement, path) ??
                            throw CollectionMembershipMismatch();
                        VerifyStandaloneEntity(capturedRoot.RootElement, FindRetainedEntity(capturedRoot.RootElement, supplying), metadata,
                            exportModel, path, result.ResourceDefinition, backend.Limits.Json, token, aliasVersion: true);
                    }
                    else if (retained.ValueKind == JsonValueKind.Object)
                    {
                        VerifyStandaloneEntity(capturedRoot.RootElement, retained, metadata, exportModel, path, result.ResourceDefinition,
                            backend.Limits.Json, token);
                    }
                    else if (HasCapturedGroupType(capturedRoot.RootElement, exportGroups, path.GroupType!) &&
                        (path.Kind != RegistryPathKind.Meta || owner.ValueKind != JsonValueKind.Object))
                    {
                        throw CollectionMembershipMismatch();
                    }
                }
                else if (result.Path.Kind is (RegistryPathKind.GroupCollection or RegistryPathKind.ResourceCollection or
                    RegistryPathKind.VersionCollection))
                {
                    VerifyCollectionMembers(capturedRoot.RootElement, metadata, exportModel, result.Path,
                        result.ResourceDefinition, backend.Limits.Json, token);
                }
                else if (result.Path.Kind is RegistryPathKind.Registry or RegistryPathKind.Export &&
                    metadata.ValueKind == JsonValueKind.Object)
                {
                    if (metadata.TryGetProperty("model", out var model)) { VerifyModel(capturedModel, model, token); }
                    if (metadata.TryGetProperty("modelsource", out var source)) { VerifyModel(capturedModelSource, source, token); }
                    if (isExport && exportGroups.ValueKind == JsonValueKind.Object)
                    {
                        VerifyExportGraph(snapshot.Manifest, capturedRoot.RootElement, metadata, exportGroups, backend.Limits.Json, token);
                    }
                    else if (response.AdvertisesPublicationContext)
                    {
                        VerifyRetainedAttributes(capturedRoot.RootElement, metadata, rootFields, backend.Limits.Json, token);
                        if (exportGroups.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var group in exportGroups.EnumerateObject())
                            {
                                token.ThrowIfCancellationRequested();
                                if (metadata.TryGetProperty(group.Name, out var shown))
                                {
                                    VerifyCollectionMembers(capturedRoot.RootElement, shown, exportModel,
                                        RegistryPath.Parse("/" + group.Name), null, backend.Limits.Json, token);
                                    VerifyInlineCollectionCount(metadata, group.Name, shown, token);
                                }
                            }
                        }
                    }
                }
            }
            if (result is not { IsDocument: true }) { return true; }
            RegistryPath? expectedVersion;
            try { expectedVersion = FindRetainedSupplyingVersion(capturedRoot.RootElement, result.Path); }
            catch (RegistryException exception) when (exception.Diagnostic.Code is "malformed_id" or "malformed_path" or "malformed_xid")
            {
                throw new PublicationException("document_version_mismatch", "",
                    "The retained Document selection does not have a valid Version path.");
            }
            if (result.DocumentVersion is not { Kind: RegistryPathKind.Version, HasView: false } version)
            {
                if (snapshot.HasVersionPolicy) { return false; }
                if (result.Path.Kind == RegistryPathKind.Resource && result.DocumentVersion is null &&
                    expectedVersion is null && result.Kind == RegistryResultKind.Success &&
                    result.Location is null && result.Document is { Length: 0 })
                {
                    return true;
                }
                throw new PublicationException("object_not_found", "", "The projected Document has no supplying Version.");
            }
            var xid = version.ToXid();
            var groupType = result.Path.GroupType;
            var hasCapturedCollection = groupType is not null &&
                HasCapturedGroupType(capturedRoot.RootElement, exportGroups, groupType);
            if (expectedVersion is null ? hasCapturedCollection :
                !FederationSyntax.SameXid(expectedVersion.ToXid(), xid))
            {
                throw new PublicationException("document_version_mismatch", "",
                    "The projected Document was supplied by a different Version than the captured selection.");
            }
            var association = snapshot.Manifest.FindDocument(xid);
            if (association is null)
            {
                if (snapshot.HasVersionPolicy) { return false; }
                throw new PublicationException("object_not_found", "", "The supplying Version has no Publication association.");
            }
            snapshot.CheckRetainedDocumentPolicy(xid, token);
            var retainedVersion = FindRetainedEntity(capturedRoot.RootElement, expectedVersion ?? version);
            if (expectedVersion is not null && retainedVersion.ValueKind != JsonValueKind.Object)
            {
                throw new PublicationException("document_version_mismatch", "",
                    "The supplying Version is absent from the captured Resource.");
            }
            VerifyDocumentMetadataIdentity(result, version, retainedVersion, backend.Limits.Json);
            var resources = JsonChild(JsonChild(JsonChild(exportModel, "groups"), version.GroupType!), "resources");
            var singular = DocumentSingular(result.ResourceDefinition, JsonChild(resources, version.ResourceType!));
            var retainedUrl = singular is null ? default : JsonChild(retainedVersion, singular + "url");
            var reportedUrl = singular is null ? default : JsonChild(result.Metadata?.RootElement ?? default, singular + "url");
            if (result.Kind == RegistryResultKind.SeeOther)
            {
                VerifyExternalDocumentRedirect(retainedUrl, reportedUrl, result);
            }
            else
            {
                if (retainedUrl.ValueKind != JsonValueKind.Undefined || reportedUrl.ValueKind != JsonValueKind.Undefined ||
                    result.Document is null || result.Location is not null)
                {
                    throw new PublicationException("document_redirect_mismatch", "",
                        "A projected local Document cannot replace a retained external reference or omit its body.");
                }
                PublicationIntegrity.Verify(response!.Body.Span, association.Content);
                PublicationIntegrity.VerifyMediaType(JsonChild(retainedVersion, "contenttype"), response.ContentType);
                token.ThrowIfCancellationRequested();
            }
            return true;
        }

        static void VerifyExportGraph(PublicationManifest manifest, JsonElement captured, JsonElement projected, JsonElement groups,
            RegistryJsonLimits limits, CancellationToken token)
        {
            var navigationBudget = new FederationReadBudget();
            var accountedAssociations = 0;
            var exportFields = ExcludedCollectionFields(groups, excludeCounts: false);
            exportFields.UnionWith(s_rootConfigurationFields);
            VerifyAttributes(captured, projected, exportFields);
            CheckXid(projected, "/");
            CheckPointer(projected, "self", "");
            foreach (var group in groups.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                var groupCollectionPointer = Child("", group.Name);
                CheckCollectionPointer(projected, group.Name, groupCollectionPointer);
                var resources = group.Value.ValueKind == JsonValueKind.Object &&
                    group.Value.TryGetProperty("resources", out var declared) && declared.ValueKind == JsonValueKind.Object
                    ? declared : default;
                var groupFields = ExcludedCollectionFields(resources, excludeCounts: false);
                var groupIdField = IdentifierField(group.Value);
                foreach (var (groupId, capturedGroup, projectedGroup) in MatchMembers(captured, projected, group.Name, token))
                {
                    VerifyAttributes(capturedGroup, projectedGroup, groupFields);
                    if (groupIdField is not null) { CheckIdentifier(projectedGroup, groupIdField, groupId); }
                    var groupXid = $"/{group.Name}/{Uri.EscapeDataString(groupId)}";
                    CheckXid(projectedGroup, groupXid);
                    var groupPointer = Child(groupCollectionPointer, groupId);
                    CheckPointer(projectedGroup, "self", groupPointer);
                    if (resources.ValueKind == JsonValueKind.Undefined) { continue; }
                    foreach (var resource in resources.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        var singular = DocumentSingular(null, resource.Value);
                        var inlineFields = singular is null ? null : new HashSet<string>(StringComparer.Ordinal)
                            { singular, singular + "base64" };
                        var resourceIdField = IdentifierField(resource.Value);
                        var resourceCollectionPointer = Child(groupPointer, resource.Name);
                        CheckCollectionPointer(projectedGroup, resource.Name, resourceCollectionPointer);
                        foreach (var (resourceId, capturedResource, projectedResource) in MatchMembers(
                            capturedGroup, projectedGroup, resource.Name, token))
                        {
                            if (!PublicationJson.HasValidExportDefaultVersion(capturedResource)) { throw AttributeMismatch(); }
                            VerifyAttributes(capturedResource, projectedResource, s_resourceExportFields);
                            if (resourceIdField is not null) { CheckIdentifier(projectedResource, resourceIdField, resourceId); }
                            var resourceXid = $"{groupXid}/{resource.Name}/{Uri.EscapeDataString(resourceId)}";
                            CheckXid(projectedResource, resourceXid);
                            var resourcePointer = Child(resourceCollectionPointer, resourceId);
                            var versionsPointer = Child(resourcePointer, "versions");
                            CheckPointer(projectedResource, "self", resourcePointer);
                            CheckCollectionPointer(projectedResource, "versions", versionsPointer);
                            CheckCollectionPointer(projectedResource, "meta", Child(resourcePointer, "meta"));
                            var hasCapturedMeta = capturedResource.TryGetProperty("meta", out var capturedMeta);
                            var hasProjectedMeta = projectedResource.TryGetProperty("meta", out var projectedMeta);
                            if (hasCapturedMeta != hasProjectedMeta) { throw AttributeMismatch(); }
                            var capturedDefault = JsonChild(capturedMeta, "defaultversionid");
                            if (hasCapturedMeta)
                            {
                                if (capturedMeta.ValueKind != JsonValueKind.Object ||
                                    projectedMeta.ValueKind != JsonValueKind.Object ||
                                    !PublicationJson.HasSameMetaSelectionFields(capturedMeta, projectedMeta))
                                {
                                    throw AttributeMismatch();
                                }
                                if (projectedMeta.TryGetProperty("xref", out _) &&
                                    (projectedMeta.EnumerateObject().Any(static attribute =>
                                        DocumentViewNavigation.IsAliasTargetState(attribute.Name)) ||
                                     JsonChild(projectedResource, "versions") is { ValueKind: JsonValueKind.Object } aliasVersions &&
                                     aliasVersions.EnumerateObject().MoveNext()))
                                {
                                    throw new PublicationException("attribute_mismatch", "",
                                        "A Publication export alias cannot expand its target's Meta or Versions.");
                                }
                                VerifyAttributes(capturedMeta, projectedMeta, s_metaExportFields);
                                if (resourceIdField is not null) { CheckIdentifier(projectedMeta, resourceIdField, resourceId); }
                                CheckXid(projectedMeta, resourceXid + "/meta");
                                CheckPointer(projectedMeta, "self", Child(resourcePointer, "meta"));
                                if (projectedMeta.TryGetProperty("defaultversionid", out var value) &&
                                    value.ValueKind == JsonValueKind.String && value.GetString() is { } id)
                                {
                                    var included = projectedResource.TryGetProperty("versions", out var versions) &&
                                        versions.ValueKind == JsonValueKind.Object && versions.TryGetProperty(id, out _);
                                    CheckPointer(projectedMeta, "defaultversionurl", included ? Child(versionsPointer, id) : null);
                                }
                            }
                            foreach (var (versionId, capturedVersion, projectedVersion) in MatchMembers(
                                capturedResource, projectedResource, "versions", token))
                            {
                                var xid = $"{resourceXid}/versions/{Uri.EscapeDataString(versionId)}";
                                CheckXid(projectedVersion, xid);
                                CheckIdentifier(projectedVersion, "versionid", versionId);
                                if (resourceIdField is not null) { CheckIdentifier(projectedVersion, resourceIdField, resourceId); }
                                if (capturedDefault.ValueKind == JsonValueKind.String)
                                {
                                    CheckDefaultMarker(JsonChild(projectedVersion, "isdefault"),
                                        capturedDefault.ValueEquals(versionId));
                                }
                                var hasAssociatedDocument = false;
                                if (singular is not null)
                                {
                                    _ = PublicationIntegrity.ReadDeclaredMediaType(JsonChild(capturedVersion, "contenttype"));
                                    PublicationIntegrity.VerifyDocumentReference(capturedVersion, projectedVersion, singular);
                                    hasAssociatedDocument = manifest.FindDocument(xid) is not null;
                                    if (hasAssociatedDocument)
                                    {
                                        accountedAssociations++;
                                        if (!projectedVersion.TryGetProperty(singular, out _) &&
                                            !projectedVersion.TryGetProperty(singular + "base64", out _) &&
                                            !projectedVersion.TryGetProperty(singular + "url", out _))
                                        {
                                            throw new PublicationException("invalid_inline_document", "",
                                                "The projected export omits an associated local Document.");
                                        }
                                    }
                                }
                                VerifyAttributes(capturedVersion, projectedVersion, hasAssociatedDocument ? inlineFields : null);
                                CheckPointer(projectedVersion, "self", Child(versionsPointer, versionId));
                            }
                        }
                    }
                }
            }

            if (accountedAssociations != manifest.Documents.Count)
            {
                throw new PublicationException("membership_mismatch", "",
                    "A Publication Document association has no document-bearing Version in the retained graph.");
            }

            static string Child(string parent, string name) =>
                parent + "/" + DocumentViewNavigation.PointerToken(name);

            static string? IdentifierField(JsonElement type) =>
                JsonChild(type, "singular") is { ValueKind: JsonValueKind.String } singular ? singular.GetString() + "id" : null;

            void CheckCollectionPointer(JsonElement owner, string collection, string expected) =>
                CheckPointer(owner, collection + "url", owner.TryGetProperty(collection, out _) ? expected : null);

            void CheckPointer(JsonElement owner, string name, string? expected)
            {
                if (!owner.TryGetProperty(name, out var value)) { return; }
                token.ThrowIfCancellationRequested();
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } link)
                {
                    throw NavigationMismatch();
                }
                if (expected is null && !link.StartsWith('#')) { return; }
                if (expected is null || !link.StartsWith('#')) { throw NavigationMismatch(); }
                if (link == "#" + expected) { return; }
                try
                {
                    if (DocumentViewNavigation.DecodeFragment(link, navigationBudget, token) == expected) { return; }
                }
                catch (FederationException)
                {
                    throw NavigationMismatch();
                }
                throw NavigationMismatch();
            }

            static PublicationException NavigationMismatch() =>
                new("navigation_mismatch", "", "The projected export has an invalid document-view navigation pointer.");

            void VerifyAttributes(JsonElement retained, JsonElement shown, HashSet<string>? excluded = null) =>
                VerifyRetainedAttributes(retained, shown, excluded, limits, token);
        }

        static IEnumerable<(string Id, JsonElement Captured, JsonElement Projected)> MatchMembers(
            JsonElement captured, JsonElement projected, string name, CancellationToken token)
        {
            var projectedMembers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var memberIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in Members(projected, name))
            {
                token.ThrowIfCancellationRequested();
                if (item.Value.ValueKind != JsonValueKind.Object ||
                    !FederationSyntax.Id(item.Name) || !memberIds.Add(item.Name)) { throw Mismatch(); }
                projectedMembers.Add(item.Name, item.Value);
            }
            if (projected.TryGetProperty(name, out _) && projected.TryGetProperty(name + "count", out var count) &&
                (count.ValueKind != JsonValueKind.Number || !count.TryGetUInt64(out var declared) ||
                 declared != (ulong)projectedMembers.Count))
            {
                throw Mismatch();
            }
            foreach (var item in Members(captured, name))
            {
                token.ThrowIfCancellationRequested();
                if (item.Value.ValueKind != JsonValueKind.Object || !projectedMembers.Remove(item.Name, out var member))
                {
                    throw Mismatch();
                }
                yield return (item.Name, item.Value, member);
            }
            if (projectedMembers.Count != 0) { throw Mismatch(); }

            static IEnumerable<JsonProperty> Members(JsonElement entity, string name)
            {
                if (!entity.TryGetProperty(name, out var collection)) { return []; }
                return collection.ValueKind == JsonValueKind.Object ? collection.EnumerateObject() : throw Mismatch();
            }

            static PublicationException Mismatch() =>
                new("membership_mismatch", "", "The projected export does not preserve captured collection membership.");
        }

        JsonElement ReadCapturedModel(string name)
        {
            if (!capturedRoot.RootElement.TryGetProperty(name, out var model)) { return default; }
            return model.ValueKind == JsonValueKind.Object ? model :
                throw new ArgumentException($"The captured Registry {name} must be an object.", nameof(snapshot));
        }

        JsonElement CompileLocalModelSource()
        {
            if (capturedModelSource.ValueKind == JsonValueKind.Undefined ||
                !capturedModelSource.EnumerateObject().MoveNext())
            {
                return default;
            }
            try
            {
                var limits = backend.Limits.Json;
                return RegistryModel.Compile(RegistryJson.FromElement(capturedModelSource, limits),
                    new RegistryModelCompilationOptions { JsonLimits = limits }).EffectiveModel.RootElement;
            }
            catch (RegistryException exception) when (exception.Diagnostic.Code == "model_resolution_required")
            {
                return default;
            }
        }

        void VerifyModel(JsonElement expected, JsonElement projected, CancellationToken token)
        {
            if (expected.ValueKind != JsonValueKind.Undefined &&
                !PublicationJson.Equal(expected, projected, backend.Limits.Json, token))
            {
                throw new PublicationException("model_mismatch", "", "The projected model differs from its retained counterpart.");
            }
        }
    }

    private static PublicationByteDescriptor CheckInlineDocumentRead(
        PublicationOpenedSnapshot snapshot, string xid, CancellationToken token)
    {
        var association = snapshot.Manifest.FindDocument(xid) ??
            throw new PublicationException(snapshot.HasVersionPolicy ? "policy_denied" : "object_not_found", "",
                "An inlined Document has no retained Publication association.");
        snapshot.CheckRetainedDocumentPolicy(xid, token);
        return association.Content;
    }

    private static void VerifyMetadataDocuments(PublicationOpenedSnapshot snapshot, JsonElement captured,
        JsonElement model, RegistryResult result, JsonElement metadata, bool verifyInlineBytes, CancellationToken token)
    {
        var path = result.Path;
        var groups = JsonChild(model, "groups");
        switch (path.Kind)
        {
            case RegistryPathKind.Registry:
            case RegistryPathKind.Export:
                foreach (var group in Members(groups))
                {
                    CheckGroups(group.Name, JsonChild(metadata, group.Name));
                }
                break;
            case RegistryPathKind.GroupCollection:
                CheckGroups(path.GroupType!, metadata);
                break;
            case RegistryPathKind.Group:
                CheckGroup(path.GroupType!, path.GroupId!.Value, metadata);
                break;
            case RegistryPathKind.ResourceCollection:
                CheckResources(path.GroupType!, path.GroupId!.Value, path.ResourceType!, metadata);
                break;
            case RegistryPathKind.Resource:
                CheckResource(path.GroupType!, path.GroupId!.Value, path.ResourceType!, path.ResourceId!.Value, metadata);
                break;
            case RegistryPathKind.VersionCollection:
                if (DocumentSingular(path.GroupType!, path.ResourceType!) is { } collectionSingular)
                {
                    CheckVersions(path.GroupType!, path.GroupId!.Value, path.ResourceType!, path.ResourceId!.Value,
                        collectionSingular, metadata);
                }
                break;
            case RegistryPathKind.Version:
                if (DocumentSingular(path.GroupType!, path.ResourceType!) is { } versionSingular)
                {
                    VerifyMetadataDocument(snapshot, captured, metadata, versionSingular, () => SupplyingVersion(path), verifyInlineBytes, token);
                }
                break;
        }

        void CheckGroups(string groupType, JsonElement collection)
        {
            foreach (var group in Members(collection)) { CheckGroup(groupType, group.Name, group.Value); }
        }

        void CheckGroup(string groupType, string groupId, JsonElement group)
        {
            foreach (var type in Members(JsonChild(JsonChild(groups, groupType), "resources")))
            {
                CheckResources(groupType, groupId, type.Name, JsonChild(group, type.Name));
            }
        }

        void CheckResources(string groupType, string groupId, string resourceType, JsonElement collection)
        {
            foreach (var resource in Members(collection))
            {
                CheckResource(groupType, groupId, resourceType, resource.Name, resource.Value);
            }
        }

        void CheckResource(string groupType, string groupId, string resourceType, string resourceId, JsonElement resource)
        {
            if (resource.ValueKind != JsonValueKind.Object ||
                DocumentSingular(groupType, resourceType) is not { } singular) { return; }
            VerifyMetadataDocument(snapshot, captured, resource, singular, () =>
            {
                var supplying = SupplyingVersion(RegistryPath.ForResource(groupType, RegistryId.Parse(groupId),
                    resourceType, RegistryId.Parse(resourceId)));
                if (resource.TryGetProperty("versionid", out var reported) &&
                    (reported.ValueKind != JsonValueKind.String || !reported.ValueEquals(supplying.VersionId!.Value)))
                {
                    throw new PublicationException("invalid_inline_document", "",
                        "A Resource inline Document must identify its captured default Version.");
                }
                return supplying;
            }, verifyInlineBytes, token);
            CheckVersions(groupType, groupId, resourceType, resourceId, singular, JsonChild(resource, "versions"));
        }

        void CheckVersions(string groupType, string groupId, string resourceType, string resourceId,
            string singular, JsonElement versions)
        {
            foreach (var member in Members(versions))
            {
                if (member.Value.ValueKind != JsonValueKind.Object) { continue; }
                VerifyMetadataDocument(snapshot, captured, member.Value, singular,
                    () => SupplyingVersion(VersionPath(groupType, groupId, resourceType, resourceId, member.Name)),
                    verifyInlineBytes, token);
            }
        }

        RegistryPath SupplyingVersion(RegistryPath requested)
        {
            if (FindRetainedSupplyingVersion(captured, requested) is { } supplying)
            {
                return supplying;
            }
            throw new PublicationException("invalid_inline_document", "",
                "An inline Document must be supplied by a captured Version.");
        }

        string? DocumentSingular(string groupType, string resourceType)
        {
            var type = JsonChild(JsonChild(JsonChild(groups, groupType), "resources"), resourceType);
            return PublicationEndpointRouteBuilderExtensions.DocumentSingular(
                path.GroupType == groupType && path.ResourceType == resourceType ? result.ResourceDefinition : null, type);
        }

        IEnumerable<JsonProperty> Members(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) { yield break; }
            foreach (var member in value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                yield return member;
            }
        }

        static RegistryPath VersionPath(string groupType, string groupId, string resourceType, string resourceId, string id) =>
            RegistryPath.ForVersion(groupType, RegistryId.Parse(groupId), resourceType, RegistryId.Parse(resourceId), RegistryId.Parse(id));
    }

    private static void VerifyMetadataDocument(PublicationOpenedSnapshot snapshot, JsonElement captured, JsonElement metadata,
        string singular, Func<RegistryPath> version, bool verifyInlineBytes, CancellationToken token)
    {
        var hasJson = metadata.TryGetProperty(singular, out var json);
        var hasBase64 = metadata.TryGetProperty(singular + "base64", out var encoded);
        var hasUrl = metadata.TryGetProperty(singular + "url", out _);
        if (!hasUrl && (!verifyInlineBytes || !hasJson && !hasBase64)) { return; }
        RegistryPath supplying;
        try { supplying = version(); }
        catch (RegistryException exception) when (exception.Diagnostic.Code is "malformed_id" or "malformed_path" or "malformed_xid")
        {
            throw new PublicationException("invalid_inline_document", "", "An inlined Document has an invalid supplying Version.");
        }
        var retained = FindRetainedEntity(captured, supplying);
        if (retained.ValueKind != JsonValueKind.Object)
        {
            throw new PublicationException("invalid_inline_document", "", "An inline Document must be supplied by a captured Version.");
        }
        if (!hasJson && !hasBase64)
        {
            PublicationIntegrity.VerifyDocumentReference(retained, metadata, singular);
            var xid = supplying.ToXid();
            if (snapshot.HasVersionPolicy && snapshot.Manifest.FindDocument(xid) is not null)
            {
                snapshot.CheckRetainedDocumentPolicy(xid, token);
            }
            return;
        }
        var descriptor = CheckInlineDocumentRead(snapshot, supplying.ToXid(), token);
        if (hasUrl || retained.TryGetProperty(singular + "url", out _))
        {
            throw new PublicationException("invalid_inline_document", "",
                "An inlined Document cannot replace or also declare an external URL.");
        }
        if (hasJson && (hasBase64 || json.ValueKind == JsonValueKind.Null) ||
            hasBase64 && encoded.ValueKind != JsonValueKind.String)
        {
            throw new PublicationException("invalid_inline_document", "",
                "A projected inline Document must have one non-null JSON or Base64 representation.");
        }
        if (hasBase64)
        {
            PublicationIntegrity.VerifyCanonicalBase64(encoded.GetString()!, descriptor, token);
        }
        else
        {
            PublicationIntegrity.VerifyUtf8Text(json.GetRawText(), descriptor, token);
        }
    }

    private static void VerifyCollectionMembers(JsonElement captured, JsonElement shown, JsonElement model,
        RegistryPath path, RegistryResourceDefinition? definition, RegistryJsonLimits limits, CancellationToken token)
    {
        var owner = captured;
        var collection = path.GroupType!;
        var aliasVersions = false;
        if (path.Kind != RegistryPathKind.GroupCollection)
        {
            owner = JsonChild(JsonChild(captured, collection), path.GroupId!.Value);
            collection = path.ResourceType!;
            if (path.Kind == RegistryPathKind.VersionCollection)
            {
                owner = JsonChild(JsonChild(owner, collection), path.ResourceId!.Value);
                aliasVersions = IsRetainedAlias(owner);
                if (aliasVersions)
                {
                    owner = TryFindRetainedAliasTarget(captured, owner, out var target) ? target.Resource : default;
                }
                collection = "versions";
            }
        }
        if (!aliasVersions && JsonChild(owner, collection).ValueKind == JsonValueKind.Undefined &&
            !HasCapturedGroupType(captured, JsonChild(model, "groups"), path.GroupType!))
        {
            return;
        }
        VerifyProjectedCollection(captured, owner, collection, shown, model, path, definition, limits, token, aliasVersions);
    }

    private static void VerifyProjectedCollection(JsonElement captured, JsonElement owner, string collection,
         JsonElement shown, JsonElement model,
        RegistryPath path, RegistryResourceDefinition? definition, RegistryJsonLimits limits, CancellationToken token,
        bool aliasVersions = false)
    {
        if (shown.ValueKind != JsonValueKind.Object) { throw AttributeMismatch(); }
        var retained = JsonChild(owner, collection);
        if (retained.ValueKind != JsonValueKind.Object)
        {
            if (shown.EnumerateObject().Any()) { throw CollectionMembershipMismatch(); }
            return;
        }
        var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in retained.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            var id = member.Name;
            if (member.Value.ValueKind != JsonValueKind.Object || !RegistryId.IsValid(id) || !ids.Add(id))
            {
                throw CollectionMembershipMismatch();
            }
            members.Add(id, member.Value);
        }
        VerifyCollectionCount(JsonChild(owner, collection + "count"), (ulong)members.Count);
        foreach (var member in shown.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!members.TryGetValue(member.Name, out var entity))
            {
                throw CollectionMembershipMismatch();
            }
            var id = RegistryId.Parse(member.Name);
            var memberPath = path.Kind switch
            {
                RegistryPathKind.GroupCollection => RegistryPath.ForGroup(path.GroupType!, id),
                RegistryPathKind.ResourceCollection => RegistryPath.ForResource(path.GroupType!, path.GroupId!, path.ResourceType!, id),
                _ => RegistryPath.ForVersion(path.GroupType!, path.GroupId!, path.ResourceType!, path.ResourceId!, id)
            };
            VerifyStandaloneEntity(captured, entity, member.Value, model, memberPath, definition, limits, token, aliasVersions);
        }
    }

    private static PublicationException CollectionMembershipMismatch() =>
        new("membership_mismatch", "", "The projected collection contains a member outside its captured collection.");

    private static void VerifyStandaloneEntity(JsonElement captured, JsonElement retained, JsonElement shown, JsonElement model,
        RegistryPath path, RegistryResourceDefinition? definition, RegistryJsonLimits limits, CancellationToken token,
        bool aliasVersion = false)
    {
        var groupType = JsonChild(JsonChild(model, "groups"), path.GroupType!);
        var resourceTypes = JsonChild(groupType, "resources");
        var retainedType = path.ResourceType is { } resourceType ? JsonChild(resourceTypes, resourceType) : default;
        var parentName = JsonChild(path.Kind == RegistryPathKind.Group ? groupType : retainedType, "singular");
        var parentIdField = (parentName.ValueKind == JsonValueKind.String ? parentName.GetString() :
            path.ResourceType is not null ? definition?.Singular : null)
            is { } typeName ? typeName + "id" : null;
        var parentId = (path.ResourceId ?? path.GroupId)!.Value;
        var singular = path.ResourceType is null ? null : DocumentSingular(definition, retainedType);
        var inlineFields = singular is null ? null : new HashSet<string>(StringComparer.Ordinal) { singular, singular + "base64" };
        var excluded = path.Kind switch
        {
            RegistryPathKind.Group => new HashSet<string>(StringComparer.Ordinal),
            RegistryPathKind.Resource => s_resourceStandaloneFields,
            RegistryPathKind.Meta => s_metaExportFields,
            _ => inlineFields
        };
        if (aliasVersion)
        {
            excluded ??= new(StringComparer.Ordinal);
            CheckAliasIdentity("xid", path.ToXid());
            if (parentIdField is not null)
            {
                CheckAliasIdentity(parentIdField, parentId);
            }
        }
        if (path.Kind == RegistryPathKind.Group && resourceTypes.ValueKind == JsonValueKind.Object)
        {
            foreach (var type in resourceTypes.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                excluded!.UnionWith([type.Name, type.Name + "url", type.Name + "count"]);
                if (JsonChild(shown, type.Name) is { ValueKind: not JsonValueKind.Undefined } collection)
                {
                    VerifyProjectedCollection(captured, retained, type.Name, collection, model,
                        RegistryPath.Parse(path.ToXid() + "/" + type.Name), null, limits, token);
                    VerifyInlineCollectionCount(shown, type.Name, collection, token);
                }
            }
        }
        VerifyRetainedAttributes(retained, shown, excluded, limits, token);
        CheckXid(shown, path.ToXid());
        if (parentIdField is not null) { CheckIdentifier(shown, parentIdField, parentId); }
        if (path.Kind == RegistryPathKind.Version)
        {
            CheckIdentifier(shown, "versionid", path.VersionId!.Value);
            if (singular is not null)
            {
                _ = PublicationIntegrity.ReadDeclaredMediaType(JsonChild(retained, "contenttype"));
                PublicationIntegrity.VerifyDocumentReference(retained, shown, singular);
            }
            if (shown.TryGetProperty("isdefault", out var marker))
            {
                var owner = FindRetainedResource(captured, path);
                if (aliasVersion)
                {
                    owner = TryFindRetainedAliasTarget(captured, owner, out var target) ? target.Resource : default;
                }
                var selected = JsonChild(JsonChild(owner, "meta"), "defaultversionid");
                if (selected.ValueKind == JsonValueKind.String)
                {
                    CheckDefaultMarker(marker, selected.ValueEquals(path.VersionId.Value));
                }
            }
        }
        if (path.Kind != RegistryPathKind.Resource)
        {
            return;
        }
        var meta = JsonChild(retained, "meta");
        var isAlias = IsRetainedAlias(retained);
        var versions = JsonChild(shown, "versions");
        var hasReportedDefault = shown.TryGetProperty("versionid", out var reported);
        var versionOwner = retained;
        if (isAlias && (versions.ValueKind != JsonValueKind.Undefined || hasReportedDefault))
        {
            versionOwner = TryFindRetainedAliasTarget(captured, retained, out var target) ? target.Resource : default;
        }
        if (versions.ValueKind != JsonValueKind.Undefined)
        {
            VerifyProjectedCollection(captured, versionOwner, "versions", versions, model,
                RegistryPath.Parse(path.ToXid() + "/versions"), definition, limits, token, isAlias);
            VerifyInlineCollectionCount(shown, "versions", versions, token);
        }
        if (shown.TryGetProperty("meta", out var projectedMeta))
        {
            CheckXid(projectedMeta, path.ToXid() + "/meta");
            if (parentIdField is not null) { CheckIdentifier(projectedMeta, parentIdField, parentId); }
            VerifyProjectedXref(meta, projectedMeta);
            if (!isAlias && meta.ValueKind == JsonValueKind.Object)
            {
                VerifyRetainedAttributes(meta, projectedMeta, s_metaExportFields, limits, token);
            }
        }
        if (hasReportedDefault)
        {
            var defaultId = JsonChild(JsonChild(versionOwner, "meta"), "defaultversionid");
            if (defaultId.ValueKind != JsonValueKind.String || defaultId.GetString() is not { } id)
            {
                if (isAlias) { throw AttributeMismatch(); }
                return;
            }
            if (reported.ValueKind != JsonValueKind.String || reported.GetString() != id) { throw AttributeMismatch(); }
            CheckDefaultMarker(JsonChild(shown, "isdefault"), true);
            var retainedVersions = JsonChild(versionOwner, "versions");
            if (JsonChild(retainedVersions, id) is { ValueKind: JsonValueKind.Object } version)
            {
                if (singular is not null)
                {
                    _ = PublicationIntegrity.ReadDeclaredMediaType(JsonChild(version, "contenttype"));
                    PublicationIntegrity.VerifyDocumentReference(version, shown, singular);
                }
                var versionExcluded = inlineFields ?? new(StringComparer.Ordinal);
                versionExcluded.Add("xid");
                if (isAlias && parentIdField is not null) { versionExcluded.Add(parentIdField); }
                VerifyRetainedAttributes(version, shown, versionExcluded, limits, token);
            }
            else if (isAlias || retainedVersions.ValueKind != JsonValueKind.Undefined) { throw AttributeMismatch(); }
        }

        void CheckAliasIdentity(string attribute, string expected)
        {
            excluded!.Add(attribute);
            var value = JsonChild(shown, attribute);
            if (value.ValueKind == JsonValueKind.Undefined &&
                JsonChild(retained, attribute).ValueKind == JsonValueKind.Undefined)
            {
                return;
            }
            if (value.ValueKind != JsonValueKind.String || !value.ValueEquals(expected))
            {
                throw AttributeMismatch();
            }
        }
    }

    private static string? DocumentSingular(RegistryResourceDefinition? definition, JsonElement retainedType)
    {
        if (definition is { HasDocument: false } ||
            JsonChild(retainedType, "hasdocument").ValueKind == JsonValueKind.False) { return null; }
        var retainedName = JsonChild(retainedType, "singular");
        return retainedName.ValueKind == JsonValueKind.String ? retainedName.GetString() : definition?.Singular;
    }

    private static void VerifyDocumentMetadataIdentity(RegistryResult result, RegistryPath version,
        JsonElement retainedVersion, RegistryJsonLimits limits)
    {
        if (result.Metadata?.RootElement is not { ValueKind: JsonValueKind.Object } metadata) { return; }
        bool matchesXid = true;
        if (metadata.TryGetProperty("xid", out var xid))
        {
            try
            {
                matchesXid = xid.ValueKind == JsonValueKind.String &&
                    FederationSyntax.SameXid(xid.GetString()!, result.Path.ToXid());
            }
            catch (FederationException exception) when (exception.Code is FederationErrorCode.InvalidPackage or FederationErrorCode.LimitExceeded)
            {
                matchesXid = false;
            }
        }
        if (!matchesXid ||
            metadata.TryGetProperty("versionid", out var versionId) &&
                (versionId.ValueKind != JsonValueKind.String || versionId.GetString() != version.VersionId!.Value) ||
            result.Path.Kind == RegistryPathKind.Resource && metadata.TryGetProperty("isdefault", out var isDefault) &&
                isDefault.ValueKind != JsonValueKind.True)
        {
            throw new PublicationException("document_version_mismatch", "",
                "The projected Document metadata does not identify its selected Resource or Version.");
        }
        var retainedEpoch = JsonChild(retainedVersion, "epoch");
        if (retainedEpoch.ValueKind != JsonValueKind.Undefined && metadata.TryGetProperty("epoch", out var epoch) &&
            (retainedEpoch.ValueKind != JsonValueKind.Number || epoch.ValueKind != JsonValueKind.Number ||
             RegistryNumber.FromElement(retainedEpoch, limits) is not { IsInteger: true, Significand.Sign: >= 0 } expected ||
             !expected.Equals(RegistryNumber.FromElement(epoch, limits))))
        {
            throw new PublicationException("document_version_mismatch", "",
                "The projected Document epoch does not match the retained Version.");
        }
    }

    private static void VerifyExternalDocumentRedirect(JsonElement retainedUrl, JsonElement reportedUrl, RegistryResult result)
    {
        var actual = result.AuthoredDocumentRedirect ?? result.Location?.AbsoluteUri;
        if (result.Document is not null || retainedUrl.ValueKind != JsonValueKind.String ||
            retainedUrl.GetString() is not { } expected ||
            !PublicationIntegrity.IsDocumentReference(expected, requireAbsolute: true) ||
            !string.Equals(expected, actual, StringComparison.Ordinal) ||
            (reportedUrl.ValueKind != JsonValueKind.Undefined &&
                (reportedUrl.ValueKind != JsonValueKind.String || reportedUrl.GetString() != expected)))
        {
            throw new PublicationException("document_redirect_mismatch", "",
                "The projected redirect does not match the retained external Document URL.");
        }
    }

    private static RegistryPath? FindRetainedSupplyingVersion(JsonElement root, RegistryPath path)
    {
        if (path.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version)) { return null; }
        var source = FindRetainedResource(root, path);
        if (source.ValueKind != JsonValueKind.Object) { return null; }
        var selected = path;
        var alias = IsRetainedAlias(source);
        if (alias)
        {
            if (!TryFindRetainedAliasTarget(root, source, out var target)) { throw UnresolvedAlias(); }
            (selected, source) = target;
        }
        var id = path.VersionId;
        if (id is null)
        {
            var defaultVersionId = JsonChild(JsonChild(source, "meta"), "defaultversionid");
            if (defaultVersionId.ValueKind != JsonValueKind.String || defaultVersionId.GetString() is not { } value)
            {
                if (alias) { throw UnresolvedAlias(); }
                return null;
            }
            id = RegistryId.Parse(value);
        }
        else if (alias && JsonChild(JsonChild(source, "versions"), id.Value).ValueKind != JsonValueKind.Object)
        {
            throw UnresolvedAlias();
        }
        return RegistryPath.ForVersion(selected.GroupType!, selected.GroupId!, selected.ResourceType!, selected.ResourceId!, id);

        static PublicationException UnresolvedAlias() => new("document_version_mismatch", "",
            "The retained alias does not identify a supplying Version through one hop.");
    }

    private static bool TryFindRetainedAliasTarget(JsonElement root, JsonElement source,
        out (RegistryPath Path, JsonElement Resource) target)
    {
        target = default;
        var reference = JsonChild(JsonChild(source, "meta"), "xref");
        if (reference.ValueKind != JsonValueKind.String || reference.GetString() is not { } xid ||
            RegistryPath.Parse(xid) is not { Kind: RegistryPathKind.Resource, HasView: false } path)
        {
            return false;
        }
        var resource = FindRetainedResource(root, path);
        if (resource.ValueKind != JsonValueKind.Object || IsRetainedAlias(resource)) { return false; }
        target = (path, resource);
        return true;
    }

    private static JsonElement FindRetainedEntity(JsonElement root, RegistryPath path)
    {
        var groups = JsonChild(root, path.GroupType!);
        var group = JsonChild(groups, path.GroupId!.Value);
        if (path.Kind == RegistryPathKind.Group) { return group; }
        var resource = FindRetainedResource(root, path);
        return path.Kind switch
        {
            RegistryPathKind.Resource => resource,
            RegistryPathKind.Meta => JsonChild(resource, "meta"),
            _ => JsonChild(JsonChild(resource, "versions"), path.VersionId!.Value)
        };
    }

    private static JsonElement FindRetainedResource(JsonElement root, RegistryPath path) =>
        JsonChild(JsonChild(JsonChild(JsonChild(root, path.GroupType!), path.GroupId!.Value), path.ResourceType!), path.ResourceId!.Value);

    private static bool IsRetainedAlias(JsonElement resource) =>
        JsonChild(JsonChild(resource, "meta"), "xref").ValueKind != JsonValueKind.Undefined;

    private static bool HasCapturedGroupType(JsonElement captured, JsonElement modelGroups, string groupType) =>
        JsonChild(modelGroups, groupType).ValueKind != JsonValueKind.Undefined ||
        JsonChild(captured, groupType).ValueKind == JsonValueKind.Object;

    private static JsonElement JsonChild(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) ? value : default;

    private static void VerifyRetainedAttributes(JsonElement retained, JsonElement shown,
        HashSet<string>? excluded, RegistryJsonLimits limits, CancellationToken token)
    {
        if (shown.ValueKind != JsonValueKind.Object) { throw AttributeMismatch(); }
        var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var member in shown.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            properties.Add(member.Name, member.Value);
        }
        foreach (var attribute in retained.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (attribute.Name is "self" or "shortself" || excluded?.Contains(attribute.Name) == true) { continue; }
            if (!properties.TryGetValue(attribute.Name, out var value) ||
                !PublicationJson.Equal(attribute.Value, value, limits, token))
            {
                throw AttributeMismatch();
            }
        }
    }

    private static PublicationException AttributeMismatch() =>
        new("attribute_mismatch", "", "The projected response does not preserve retained entity attributes.");

    private static void VerifyInlineCollectionCount(JsonElement parent, string name, JsonElement collection, CancellationToken token)
    {
        if (!parent.TryGetProperty(name + "count", out var count)) { return; }
        ulong actual = 0;
        foreach (var _ in collection.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            actual++;
        }
        VerifyCollectionCount(count, actual);
    }

    private static void VerifyCollectionCount(JsonElement count, ulong actual)
    {
        if (count.ValueKind != JsonValueKind.Undefined &&
            (count.ValueKind != JsonValueKind.Number || !count.TryGetUInt64(out var declared) || declared != actual))
        {
            throw AttributeMismatch();
        }
    }

    private static void CheckDefaultMarker(JsonElement marker, bool expected)
    {
        if (marker.ValueKind != JsonValueKind.Undefined &&
            marker.ValueKind != (expected ? JsonValueKind.True : JsonValueKind.False))
        {
            throw AttributeMismatch();
        }
    }

    private static void VerifyProjectedXref(JsonElement retainedMeta, JsonElement projectedMeta)
    {
        var expected = JsonChild(retainedMeta, "xref");
        var observed = JsonChild(projectedMeta, "xref");
        if (expected.ValueKind == JsonValueKind.Undefined && observed.ValueKind == JsonValueKind.Undefined) { return; }
        if (expected.ValueKind != JsonValueKind.String || observed.ValueKind != JsonValueKind.String ||
            !observed.ValueEquals(expected.GetString()))
        {
            throw AttributeMismatch();
        }
    }

    private static void CheckIdentifier(JsonElement owner, string field, string expected)
    {
        var value = JsonChild(owner, field);
        if (value.ValueKind != JsonValueKind.Undefined &&
            (value.ValueKind != JsonValueKind.String || !value.ValueEquals(expected)))
        {
            throw AttributeMismatch();
        }
    }

    private static void CheckXid(JsonElement owner, string expected)
    {
        var value = JsonChild(owner, "xid");
        if (value.ValueKind == JsonValueKind.Undefined) { return; }
        try
        {
            if (value.ValueKind == JsonValueKind.String &&
                FederationSyntax.SameXid(value.GetString()!, expected)) { return; }
        }
        catch (FederationException exception) when (exception.Code is FederationErrorCode.InvalidPackage or FederationErrorCode.LimitExceeded)
        {
            throw AttributeMismatch();
        }
        throw AttributeMismatch();
    }

    private static string? RegistryIdOf(RegistryJson? metadata) =>
        metadata?.RootElement is { ValueKind: JsonValueKind.Object } root &&
        root.TryGetProperty("registryid", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;

    private static bool HasRegistryRootXid(JsonElement root)
    {
        var xid = JsonChild(root, "xid");
        return xid.ValueKind == JsonValueKind.Undefined || xid.ValueKind == JsonValueKind.String && xid.ValueEquals("/");
    }

    private static HashSet<string> ExcludedCollectionFields(JsonElement types, bool excludeCounts)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        if (types.ValueKind != JsonValueKind.Object) { return fields; }
        foreach (var type in types.EnumerateObject())
        {
            fields.Add(type.Name);
            fields.Add(type.Name + "url");
            if (excludeCounts) { fields.Add(type.Name + "count"); }
        }
        return fields;
    }

    private static readonly string[] s_rootConfigurationFields = ["model", "modelsource", "capabilities",
        "capabilitiesoffered", "capabilitiesurl", "capabilitiesofferedurl", "modelurl", "modelsourceurl"];
    private static readonly HashSet<string> s_resourceExportFields = new(StringComparer.Ordinal)
        { "meta", "metaurl", "versions", "versionsurl" };
    private static readonly HashSet<string> s_resourceStandaloneFields = new(s_resourceExportFields, StringComparer.Ordinal)
        { "versionscount" };
    private static readonly HashSet<string> s_metaExportFields = new(StringComparer.Ordinal) { "defaultversionurl" };
}
