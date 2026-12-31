// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Federation;
using XRegistry.Models;

namespace XRegistry.Bindings.Oci;

/// <summary>Evidence from an exhaustive walk of one selected descriptor closure, not from a selective lookup.</summary>
public sealed record OciValidationResult
{
    internal OciValidationResult(string rootDigest, string snapshotClass, int objects, int indexes,
        int manifests, int configs, int documents)
    {
        RootDigest = rootDigest;
        SnapshotClass = snapshotClass;
        Objects = objects;
        Indexes = indexes;
        Manifests = manifests;
        Configs = configs;
        Documents = documents;
    }
    /// <summary>The verified selected Registry root.</summary>
    public string RootDigest { get; }
    /// <summary>The verified linked or offline-complete claim.</summary>
    public string SnapshotClass { get; }
    /// <summary>The number of distinct content-addressed objects, excluding layout entrypoints and unrelated blobs.</summary>
    public int Objects { get; }
    /// <summary>The number of distinct structural indexes.</summary>
    public int Indexes { get; }
    /// <summary>The number of distinct metadata and Version manifests.</summary>
    public int Manifests { get; }
    /// <summary>The number of distinct verified config blobs.</summary>
    public int Configs { get; }
    /// <summary>The number of distinct embedded domain-document blobs; placeholders are not documents.</summary>
    public int Documents { get; }
}

public sealed partial class OciSnapshot
{
    /// <summary>Captures the validated containment closure for byte-preserving publication elsewhere.</summary>
    /// <remarks>The copy excludes layout entrypoints, unrelated roots and referrers. It never follows
    /// external document locators. Publish the returned package using a separately authorized destination.</remarks>
    public async ValueTask<OciSnapshotPackage> CreateCopyAsync(CancellationToken cancellationToken = default)
    {
        var validation = await ValidateAsync(cancellationToken).ConfigureAwait(false);
        Enter(cancellationToken);
        try
        {
            var objects = new List<OciSnapshotObject>(validation.Objects);
            var seen = new HashSet<(bool Manifest, string Digest)>();
            var pending = new Stack<(OciDescriptor Descriptor, bool Expanded)>();
            pending.Push((rootDescriptor, false));
            while (pending.TryPop(out var item))
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.Budget.ChargeWork();
                var descriptor = item.Descriptor;
                var manifest = descriptor.MediaType is OciFormat.Index or OciFormat.Manifest;
                if (!item.Expanded && !seen.Add((manifest, descriptor.Digest))) { continue; }
                var node = manifest ? session.CachedNode(descriptor.Digest) : null;
                if (node is not null && !item.Expanded)
                {
                    pending.Push((descriptor, true));
                    foreach (var entry in node.Entries) { pending.Push((entry, false)); }
                    if (node.Config is not null) { pending.Push((node.Config, false)); }
                    if (node.Layer is not null) { pending.Push((node.Layer, false)); }
                    continue;
                }
                var bytes = await session.BytesAsync(descriptor, cancellationToken).ConfigureAwait(false);
                var copy = new OciSnapshotObject(bytes, descriptor.MediaType, node?.ArtifactType);
                if (copy.Digest != descriptor.Digest) { throw OciObjectSession.Integrity(); }
                objects.Add(copy);
            }
            session.CheckContext();
            cancellationToken.ThrowIfCancellationRequested();
            return new OciSnapshotPackage(objects[^1], objects.ToArray(), validation, Context.RegistryUri);
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    /// <summary>Exhaustively verifies every required object, routing partition, model collection and Resource state.</summary>
    /// <remarks>Unrelated stored blobs and other advertised roots are outside this closure. Budget failure is never partial success.</remarks>
    public async ValueTask<OciValidationResult> ValidateAsync(CancellationToken cancellationToken = default)
    {
        Enter(cancellationToken);
        try
        {
            var documents = new HashSet<string>(StringComparer.Ordinal);
            var groups = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var resources = new Dictionary<string, OciResourceState>(StringComparer.Ordinal);
            var versionSets = new Dictionary<string, OciRecord[]>(StringComparer.Ordinal);
            var aliases = new List<OciResourceState>();
            var checkApiAliases = false;
            foreach (var group in Model.Groups.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.Budget.ChargeWork();
                if (group.Singular != "apigroup") { continue; }
                foreach (var resource in group.Resources.Values)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    session.Budget.ChargeWork();
                    if (RegistryMetadataValidator.IsApiResource(group, resource))
                    {
                        checkApiAliases = true;
                        break;
                    }
                }
                if (checkApiAliases) { break; }
            }
            await WalkAsync(rootDescriptor, "registry", null, 1, new HashSet<string>(StringComparer.Ordinal)).ConfigureAwait(false);
            foreach (var alias in aliases)
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.Budget.ChargeWork();
                var target = OciFormat.CanonicalXid(OciJson.Text(alias.Meta.Entity, "xref"));
                if (!resources.TryGetValue(target, out var targetState) || targetState.Meta.IsAlias) { continue; }
                var group = OciFormat.CanonicalXid(OciFormat.SerializedPrefix(alias.Resource.Xid, 2));
                CheckAliasConstraints(alias, targetState, instanceGroups[group], groups[group], versionSets[target],
                    cancellationToken);
                var parts = OciFormat.Xid(alias.Resource.Xid);
                if (checkApiAliases && RegistryMetadataValidator.IsApiResource(
                    OciRecords.Group(Model, parts), OciRecords.Resource(Model, parts)))
                {
                    CheckApiAliasVersions(groups[group], versionSets[target], cancellationToken);
                }
            }
            session.CheckContext();
            cancellationToken.ThrowIfCancellationRequested();
            return new(RootDigest, SnapshotClass, session.ObjectCount,
                session.Nodes.Count(n => n.MediaType == OciFormat.Index),
                session.Nodes.Count(n => n.MediaType == OciFormat.Manifest), records.Count, documents.Count);

            async ValueTask WalkAsync(OciDescriptor descriptor, string kind, OciResourceState? owner,
                int depth, HashSet<string> active)
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.Budget.CheckDepth(depth);
                session.Budget.ChargeWork();
                if (!active.Add(descriptor.Digest)) { throw OciJson.Invalid("An entity containment cycle was detected."); }
                try
                {
                    var node = await session.NodeAsync(descriptor, kind, descriptor.Xid, cancellationToken).ConfigureAwait(false);
                    if (kind == "version")
                    {
                        var record = await RecordAsync(descriptor, kind, descriptor.Xid, cancellationToken).ConfigureAwait(false);
                        CheckDefault(owner!.Meta, record);
                        await session.BytesAsync(node.Layer!, cancellationToken).ConfigureAwait(false);
                        if (node.Layer!.Role == "document") { documents.Add(node.Layer.Digest); }
                        return;
                    }
                    var entity = await RecordAsync(node.Entries[0], kind, node.Xid, cancellationToken).ConfigureAwait(false);
                    var metadata = await session.NodeAsync(node.Entries[0], kind, node.Xid, cancellationToken).ConfigureAwait(false);
                    await session.BytesAsync(metadata.Layer!, cancellationToken).ConfigureAwait(false);
                    if (kind == "group")
                    {
                        groups.Add(OciFormat.CanonicalXid(node.Xid), entity.SemanticEntity);
                    }
                    OciResourceState? state = null;
                    if (kind == "resource")
                    {
                        var meta = await RecordAsync(node.Entries[1], "meta", node.Xid + "/meta", cancellationToken).ConfigureAwait(false);
                        var manifest = await session.NodeAsync(node.Entries[1], "meta", node.Xid + "/meta", cancellationToken).ConfigureAwait(false);
                        await session.BytesAsync(manifest.Layer!, cancellationToken).ConfigureAwait(false);
                        state = new(node, entity, meta);
                        resources.Add(OciFormat.CanonicalXid(node.Xid), state);
                        if (meta.IsAlias) { aliases.Add(state); }
                    }
                    foreach (var collection in await DirectoryAsync(node, state?.Meta.IsAlias == true, cancellationToken).ConfigureAwait(false))
                    {
                        var entries = await EntriesAsync(collection, "collection", collection.Xid, cancellationToken).ConfigureAwait(false);
                        var childKind = kind == "registry" ? "group" : kind == "group" ? "resource" : "version";
                        foreach (var entry in entries)
                        {
                            await WalkAsync(entry, childKind, state, depth + 1, active).ConfigureAwait(false);
                        }
                        if (state is not null)
                        {
                            var versions = entries.Select(e => records[GetNode(e).Config!.Digest]).ToArray();
                            CheckVersionSet(state, versions, cancellationToken);
                            versionSets.Add(OciFormat.CanonicalXid(state.Resource.Xid), versions);
                        }
                    }
                }
                finally { active.Remove(descriptor.Digest); }
            }
        }
        finally { Volatile.Write(ref reading, 0); }
    }

    private async ValueTask ValidateSelectedApiAliasVersionAsync(OciResourceState alias, OciResourceState target,
        OciRecord version, CancellationToken cancellationToken)
    {
        var parts = OciFormat.Xid(alias.Resource.Xid);
        var groupXid = OciFormat.SerializedPrefix(alias.Resource.Xid, 2);
        var (_, node) = await EntityNodeAsync(groupXid, cancellationToken).ConfigureAwait(false);
        var group = await RecordAsync(node.Entries[0], "group", groupXid, cancellationToken).ConfigureAwait(false);
        CheckAliasConstraints(alias, target, instanceGroups[OciFormat.CanonicalXid(groupXid)], group.SemanticEntity,
            [version], cancellationToken);
        if (!RegistryMetadataValidator.IsApiResource(OciRecords.Group(Model, parts), OciRecords.Resource(Model, parts)))
        {
            return;
        }
        CheckApiAliasVersions(group.SemanticEntity, [version], cancellationToken);
    }

    private void CheckAliasConstraints(OciResourceState alias, OciResourceState target, RegistryGroupDefinition group,
        JsonElement groupMetadata, IEnumerable<OciRecord> versions, CancellationToken cancellationToken)
    {
        var parts = OciFormat.Xid(alias.Resource.Xid);
        var resource = group.Resources[OciRecords.Resource(Model, parts).Plural];
        if (!group.Constraints.Values.Any(constraint => constraint.ResourceType == resource.Plural)) { return; }
        var defaultId = OciJson.Text(target.Meta.Entity, "defaultversionid");
        var limits = new RegistryJsonLimits
        {
            MaxBytes = session.Budget.Limits.MaxObjectBytes,
            MaxDepth = session.Budget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Min(int.MaxValue, Math.Max(1, session.Budget.Limits.MaxWork - session.Budget.Work)),
        };
        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Budget.ChargeWork();
            var id = OciJson.Text(version.Entity, "versionid");
            var projected = System.Text.Json.Nodes.JsonNode.Parse(version.SemanticEntity.GetRawText())!.AsObject();
            projected[resource.Singular + "id"] = parts[3];
            projected["xid"] = alias.Resource.Xid + "/versions/" + Uri.EscapeDataString(id);
            projected["isdefault"] = id == defaultId;
            try
            {
                RegistryMetadataValidator.ValidateGroupConstraints(RegistryJson.Parse(projected.ToJsonString(), limits),
                    group, resource, groupMetadata, limits, session.Budget.ChargeWork, cancellationToken);
            }
            catch (RegistryException exception) { throw OciJson.CoreError(exception); }
        }
    }

    private void CheckApiAliasVersions(JsonElement group, IEnumerable<OciRecord> versions,
        CancellationToken cancellationToken)
    {
        var firstFormat = default(JsonElement);
        var firstVersion = true;
        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Budget.ChargeWork();
            var metadata = version.SemanticEntity;
            try
            {
                FederationJson.ChargeDomainField(metadata, "format", session.Budget, cancellationToken);
                FederationJson.ChargeDomainField(group, "format", session.Budget, cancellationToken);
                RegistryDomainRules.ValidateApiVersionMetadata(metadata, group, cancellationToken);
            }
            catch (RegistryException exception) { throw OciJson.CoreError(exception); }
            var format = metadata.GetProperty("format");
            if (!firstVersion && !RegistryMetadataValidator.ApiVersionFormatsEqual(firstFormat, format))
            {
                throw OciJson.Invalid("Captured API alias Versions do not use one case-insensitively equal format identifier.");
            }
            firstFormat = format;
            firstVersion = false;
        }
    }

    private void CheckVersionSet(OciResourceState state, OciRecord[] versions, CancellationToken cancellationToken)
    {
        var byId = versions.ToDictionary(v => OciJson.Text(v.Entity, "versionid"), StringComparer.Ordinal);
        var defaultId = OciJson.Text(state.Meta.Entity, "defaultversionid");
        if (!byId.ContainsKey(defaultId)) { throw OciJson.Invalid("Resource Meta names a missing default Version."); }
        var parts = OciFormat.Xid(state.Resource.Xid);
        var group = OciRecords.Group(Model, parts);
        var resource = OciRecords.Resource(Model, parts);
        if (resource.MaxVersions > 0 && versions.Length > resource.MaxVersions)
        {
            throw OciJson.Invalid("Captured Version count exceeds the model's retention limit.");
        }
        if (resource.SingleVersionRoot && versions.Count(v => OciJson.Text(v.Entity, "ancestorid") == OciJson.Text(v.Entity, "versionid")) != 1)
        {
            throw OciJson.Invalid("The captured Resource requires exactly one ancestry root.");
        }
        var resolved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CheckDefault(state.Meta, version);
            var active = new HashSet<string>(StringComparer.Ordinal);
            var id = OciJson.Text(version.Entity, "versionid");
            while (!resolved.Contains(id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.Budget.ChargeWork();
                if (!active.Add(id) || !byId.TryGetValue(id, out var current))
                {
                    throw OciJson.Invalid("Captured Version ancestry is missing or cyclic.");
                }
                var ancestor = OciJson.Text(current.Entity, "ancestorid");
                if (ancestor == id) { break; }
                id = ancestor;
            }
            resolved.UnionWith(active);
        }
        var metadata = versions.Select(v => v.SemanticEntity).ToArray();
        if (RegistryMetadataValidator.IsApiResource(group, resource) && metadata.Length > 1)
        {
            var firstFormat = metadata[0].GetProperty("format");
            for (var index = 1; index < metadata.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                session.Budget.ChargeWork();
                if (!RegistryMetadataValidator.ApiVersionFormatsEqual(firstFormat, metadata[index].GetProperty("format")))
                {
                    throw OciJson.Invalid("Captured API Versions do not use one case-insensitively equal format identifier.");
                }
            }
        }
        foreach (var attribute in resource.Attributes.Values) { Match(attribute, metadata, []); }

        void Match(RegistryAttributeDefinition definition, JsonElement[] values, IReadOnlyList<string> parentPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Budget.ChargeWork(values.Length);
            var path = parentPath.Append(definition.Name).ToArray();
            var projected = values.Select(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty(definition.Name, out var value)
                ? value : default).ToArray();
            if (definition.MatchVersions && projected.Skip(1).Any(v =>
                !RegistryMetadataValidator.MatchVersionsEqual(resource, path, definition.Type, projected[0], v)))
            {
                throw OciJson.Invalid("Captured Versions violate a model matchversions constraint.");
            }
            foreach (var child in definition.Attributes.Values.Where(a => a.Name != "*")) { Match(child, projected, path); }
        }
    }
}
