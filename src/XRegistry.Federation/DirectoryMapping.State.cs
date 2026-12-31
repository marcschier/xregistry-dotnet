// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Federation;

public sealed partial class DirectoryMapping
{
    private readonly Dictionary<string, VersionState> _versionStates = new(StringComparer.Ordinal);
    private readonly VersionMatchingConstraints _matchingAttributes = new();
    private readonly HashSet<string> _validatedApiAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _validatedAliasConstraints = new(StringComparer.Ordinal);

    private async ValueTask<VersionState> VersionStateAsync(
        TreeObject resource, TreeObject versions, CancellationToken cancellationToken)
    {
        var key = resource.Xid;
        if (_versionStates.TryGetValue(key, out var cached)) { return cached; }
        var meta = await GetMetaAsync(resource, cancellationToken).ConfigureAwait(false);
        var parts = FederationSyntax.Xid(resource.Xid);
        var group = DocumentTreeFormat.Group(_model, parts);
        var definition = DocumentTreeFormat.Resource(_model, parts);
        var sticky = CapturedVersionOrdering.Sticky(meta.Entity, definition);
        var entries = new Dictionary<string, TreeReference>(StringComparer.Ordinal);
        foreach (var reference in versions.Children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            entries.Add(FederationSyntax.Xid(reference.Xid)[^1], reference);
        }
        var defaultId = FederationJson.String(meta.Entity, "defaultversionid");
        if (entries.Count == 0 || !entries.ContainsKey(defaultId))
        {
            throw FederationJson.Invalid("The Resource default Version is missing from its complete index.");
        }
        if (definition.MaxVersions > 0 && entries.Count > definition.MaxVersions)
        {
            throw FederationJson.Invalid("The complete Version index exceeds the captured model's retention limit.");
        }
        var state = new VersionState(versions, meta, group, definition, entries, sticky);
        var inline = versions.Children.OfType<TreeInlineReference>().Select(entry => _inlineObjects[entry]).ToList();
        if (inline.Count == entries.Count)
        {
            await ValidateVersionSetAsync(state, inline, cancellationToken).ConfigureAwait(false);
        }
        else if (inline.Count != 0)
        {
            var ancestors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var version in inline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                CheckDefault(meta, version);
                ancestors.Add(FederationJson.String(version.Entity, "versionid"), FederationJson.String(version.Entity, "ancestorid"));
            }
            VersionAncestry.Validate(ancestors, false, _budget, cancellationToken,
                id => entries.TryGetValue(id, out var entry) && entry is TreeFileReference);
        }
        _versionStates.Add(key, state);
        return state;
    }

    private async ValueTask ValidateSelectedVersionAsync(TreeObject resource, TreeObject index, TreeObject version,
        CancellationToken cancellationToken)
    {
        var state = await VersionStateAsync(resource, index, cancellationToken).ConfigureAwait(false);
        if (state.Complete) { return; }
        if (state.Definition.SingleVersionRoot ||
            RegistryMetadataValidator.IsApiResource(state.Group, state.Definition) ||
            _matchingAttributes.Get(state.Definition, _budget, cancellationToken).Count != 0)
        {
            var versions = await CollectionMembersAsync(index, cancellationToken).ConfigureAwait(false);
            await ValidateVersionSetAsync(state, versions, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ValidateAncestryAsync(state, version, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask ValidateApiAliasAsync(TreeObject alias, TreeObject target, CancellationToken cancellationToken)
    {
        var parts = FederationSyntax.Xid(alias.Xid);
        var group = DocumentTreeFormat.Group(_model, parts);
        var resource = DocumentTreeFormat.Resource(_model, parts);
        if (!RegistryMetadataValidator.IsApiResource(group, resource) || _validatedApiAliases.Contains(alias.Xid))
        {
            return;
        }
        var targetMeta = await GetMetaAsync(target, cancellationToken).ConfigureAwait(false);
        if (targetMeta.Entity.TryGetProperty("xref", out _)) { return; }
        var index = await LoadAsync(target.Children[0], cancellationToken).ConfigureAwait(false);
        var versions = await CollectionMembersAsync(index, cancellationToken).ConfigureAwait(false);
        var state = await VersionStateAsync(target, index, cancellationToken).ConfigureAwait(false);
        await ValidateVersionSetAsync(state, versions, cancellationToken).ConfigureAwait(false);
        var groupItem = await LocateAsync(DocumentTreeFormat.XidPath(parts[..2]), cancellationToken).ConfigureAwait(false);
        var groupMetadata = _modelValidation.Metadata(groupItem);
        var firstFormat = default(JsonElement);
        var firstVersion = true;
        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            var metadata = _modelValidation.Metadata(version);
            try
            {
                FederationJson.ChargeDomainField(metadata, "format", _budget, cancellationToken);
                FederationJson.ChargeDomainField(groupMetadata, "format", _budget, cancellationToken);
                RegistryDomainRules.ValidateApiVersionMetadata(metadata, groupMetadata, cancellationToken);
            }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
            var format = metadata.GetProperty("format");
            if (!firstVersion && !RegistryMetadataValidator.ApiVersionFormatsEqual(firstFormat, format))
            {
                throw FederationJson.Invalid("Captured API alias Versions do not use one case-insensitively equal format identifier.");
            }
            firstFormat = format;
            firstVersion = false;
        }
        _validatedApiAliases.Add(alias.Xid);
    }

    private async ValueTask ValidateAliasConstraintsAsync(TreeObject alias, TreeObject target,
        CancellationToken cancellationToken)
    {
        if (_validatedAliasConstraints.Contains(alias.Xid)) { return; }
        var parts = FederationSyntax.Xid(alias.Xid);
        var groupXid = DocumentTreeFormat.XidPath(parts[..2]);
        var groupItem = await LocateAsync(groupXid, cancellationToken).ConfigureAwait(false);
        var group = _modelValidation.Group(groupXid);
        var resource = group.Resources[DocumentTreeFormat.Resource(_model, parts).Plural];
        if (!group.Constraints.Values.Any(constraint => constraint.ResourceType == resource.Plural))
        {
            _validatedAliasConstraints.Add(alias.Xid);
            return;
        }
        var targetMeta = await GetMetaAsync(target, cancellationToken).ConfigureAwait(false);
        if (targetMeta.Entity.TryGetProperty("xref", out _)) { return; }
        var index = await LoadAsync(target.Children[0], cancellationToken).ConfigureAwait(false);
        await VersionStateAsync(target, index, cancellationToken).ConfigureAwait(false);
        var versions = await CollectionMembersAsync(index, cancellationToken).ConfigureAwait(false);
        var groupMetadata = _modelValidation.Metadata(groupItem);
        var defaultId = FederationJson.String(targetMeta.Entity, "defaultversionid");
        var limits = new RegistryJsonLimits
        {
            MaxBytes = _budget.Limits.MaxObjectBytes,
            MaxDepth = _budget.Limits.MaxJsonDepth,
            MaxNodes = (int)Math.Min(int.MaxValue, Math.Max(1, _budget.Limits.MaxWork - _budget.Work)),
        };
        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            var id = FederationJson.String(version.Entity, "versionid");
            var projected = JsonObject.Create(_modelValidation.Metadata(version))!;
            projected[resource.Singular + "id"] = parts[3];
            projected["xid"] = alias.Xid + "/versions/" + Uri.EscapeDataString(id);
            projected["isdefault"] = id == defaultId;
            try
            {
                RegistryMetadataValidator.ValidateGroupConstraints(RegistryJson.Create(writer => projected.WriteTo(writer), limits),
                    group, resource, groupMetadata, limits, _budget.ChargeWork, cancellationToken);
            }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        }
        _validatedAliasConstraints.Add(alias.Xid);
    }

    private async ValueTask ValidateAncestryAsync(
        VersionState state, TreeObject version, CancellationToken cancellationToken)
    {
        var path = new List<string>();
        var active = new HashSet<string>(StringComparer.Ordinal);
        var current = version;
        var tailDepth = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            CheckDefault(state.Meta, current);
            var id = FederationJson.String(current.Entity, "versionid");
            if (state.Depths.TryGetValue(id, out tailDepth)) { break; }
            if (!active.Add(id)) { throw FederationJson.Invalid("Captured Version ancestry contains a cycle."); }
            path.Add(id);
            _budget.CheckDepth(path.Count);
            var ancestor = FederationJson.String(current.Entity, "ancestorid");
            if (ancestor == id) { break; }
            if (!state.Entries.TryGetValue(ancestor, out var reference))
            {
                throw FederationJson.Invalid("Captured Version ancestry names an absent Version.");
            }
            _budget.CheckDepth(path.Count + 1);
            current = await LoadAsync(reference, cancellationToken).ConfigureAwait(false);
        }
        for (var index = path.Count - 1; index >= 0; index--)
        {
            _budget.CheckDepth(++tailDepth);
            state.Depths.Add(path[index], tailDepth);
        }
    }

    private ValueTask ValidateVersionSetAsync(VersionState state, List<TreeObject> versions,
        CancellationToken cancellationToken)
    {
        if (state.Complete) { return ValueTask.CompletedTask; }
        if (versions.Count != state.Index.Children.Count)
        {
            throw FederationJson.Invalid("Version-state validation requires the complete index.");
        }
        var ancestors = new Dictionary<string, string>(versions.Count, StringComparer.Ordinal);
        var ordered = new List<CapturedVersionOrdering.Version>(versions.Count);
        foreach (var version in versions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            CheckDefault(state.Meta, version);
            var id = FederationJson.String(version.Entity, "versionid");
            var ancestor = FederationJson.String(version.Entity, "ancestorid");
            ancestors.Add(id, ancestor);
            ordered.Add(new(id, ancestor, version.Entity));
        }
        VersionAncestry.Validate(ancestors, state.Definition.SingleVersionRoot, _budget, cancellationToken);
        CapturedVersionOrdering.Validate(ordered, state.Definition,
            FederationJson.String(state.Meta.Entity, "defaultversionid"), state.Sticky, _budget, cancellationToken);
        var matching = _matchingAttributes.Get(state.Definition, _budget, cancellationToken);
        JsonObject[]? metadata = null;
        if (RegistryMetadataValidator.IsApiResource(state.Group, state.Definition) && versions.Count > 1)
        {
            var firstFormat = _modelValidation.Metadata(versions[0]).GetProperty("format");
            for (var index = 1; index < versions.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                var format = _modelValidation.Metadata(versions[index]).GetProperty("format");
                if (!RegistryMetadataValidator.ApiVersionFormatsEqual(firstFormat, format))
                {
                    throw FederationJson.Invalid("Captured API Versions do not use one case-insensitively equal format identifier.");
                }
            }
        }
        if (matching.Count != 0 && versions.Count > 1)
        {
            metadata ??= versions.Select(version => JsonObject.Create(_modelValidation.Metadata(version))!).ToArray();
            foreach (var attribute in matching)
            {
                var expected = At(metadata[0], attribute.Path);
                for (var index = 1; index < metadata.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _budget.ChargeWork();
                    if (!RegistryMetadataValidator.MatchVersionsEqual(state.Definition, attribute.Path,
                        attribute.Definition.Type, expected, At(metadata[index], attribute.Path)))
                    {
                        throw FederationJson.Invalid("Captured Versions violate a model matchversions constraint.");
                    }
                }
            }
        }
        state.Complete = true;
        return ValueTask.CompletedTask;
    }

    private JsonNode? At(JsonObject metadata, IReadOnlyList<string> path)
    {
        JsonNode? value = metadata;
        foreach (var name in path)
        {
            _budget.ChargeWork();
            value = value is JsonObject owner ? owner[name] : null;
        }
        return value;
    }

    private static void CheckDefault(TreeObject meta, TreeObject version)
    {
        if (DocumentTreeFormat.Boolean(version.Entity, "isdefault") !=
            (FederationJson.String(version.Entity, "versionid") == FederationJson.String(meta.Entity, "defaultversionid")))
        {
            throw FederationJson.Invalid("Version isdefault contradicts Resource Meta.");
        }
    }

    private sealed class VersionState(TreeObject index, TreeObject meta, RegistryGroupDefinition group,
        RegistryResourceDefinition definition,
        IReadOnlyDictionary<string, TreeReference> entries, bool? sticky)
    {
        internal TreeObject Index { get; } = index;
        internal TreeObject Meta { get; } = meta;
        internal RegistryGroupDefinition Group { get; } = group;
        internal RegistryResourceDefinition Definition { get; } = definition;
        internal IReadOnlyDictionary<string, TreeReference> Entries { get; } = entries;
        internal bool? Sticky { get; } = sticky;
        internal Dictionary<string, int> Depths { get; } = new(StringComparer.Ordinal);
        internal bool Complete { get; set; }
    }
}
