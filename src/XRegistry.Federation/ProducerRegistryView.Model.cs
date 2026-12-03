// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;

namespace XRegistry.Federation;

public sealed partial class ProducerRegistryView
{
    private readonly Dictionary<(string Group, string Resource), GroupContext> _groupContexts = [];
    private readonly Dictionary<(Slot Source, string Group), RegistryGroupDefinition> _instanceGroups = [];
    private readonly Dictionary<(Slot Source, string Owner), Dictionary<string, JsonObject>> _modelVersions = [];
    private readonly Dictionary<(Slot Source, string Owner), JsonObject> _modelMeta = [];
    private readonly Dictionary<RegistryResourceDefinition, IReadOnlyList<MatchingAttribute>> _matchingAttributes =
        new(ReferenceEqualityComparer.Instance);
    private sealed record MatchingAttribute(RegistryAttributeDefinition Definition, string[] Path);
    private sealed record GroupContext(JsonElement Metadata, RegistryGroupDefinition Definition);

    private async ValueTask<JsonObject> ModelMetaAsync(Slot source, string owner, CancellationToken token)
    {
        if (_modelMeta.TryGetValue((source, owner), out var cached)) { return cached; }
        var raw = await ReadUnitMetaAsync(source, owner, token).ConfigureAwait(false);
        var metadata = await NormalizeAsync(source, raw, PathFor(owner + "/meta"), token).ConfigureAwait(false);
        TrackModelDependency(source, PathFor(owner + "/meta"));
        _modelMeta.Add((source, owner), metadata);
        return metadata;
    }

    private async ValueTask ValidationEvidenceAsync(Slot source, JsonObject metadata, RegistryPath path, CancellationToken token)
    {
        var definition = Resource(path)!;
        if (source.Representation == FederationRepresentation.DocumentView)
        {
            foreach (var name in DocumentViewVersionFields.Validation) { metadata.Remove(name); }
        }
        if (metadata["format"] is null) { return; }
        if (definition.ValidateFormat && metadata["formatvalidated"] is null)
        {
            metadata["formatvalidated"] = false;
            metadata["formatvalidatedreason"] = "The read-only producer received no captured format validation outcome.";
        }
        if (definition.ValidateCompatibility && metadata["compatibilityvalidated"] is null)
        {
            var meta = await ModelMetaAsync(source, Owner(LogicalPath(path)), token).ConfigureAwait(false);
            if (meta["compatibility"] is not null)
            {
                metadata["compatibilityvalidated"] = false;
                metadata["compatibilityvalidatedreason"] = "The read-only producer received no captured compatibility validation outcome.";
            }
        }
    }

    private async ValueTask<GroupContext> GroupContextAsync(RegistryPath path, CancellationToken token)
    {
        var groupPath = RegistryPath.ForGroup(path.GroupType!, path.GroupId!);
        var target = LogicalPath(groupPath);
        var key = (target, path.ResourceType!);
        if (_groupContexts.TryGetValue(key, out var cached)) { return cached; }
        var first = await _slots[0].GetAsync(token).ConfigureAwait(false);
        var source = first.Owner == FederationResolutionOwner.Producer ? first :
            await SelectGroupAsync(target, token).ConfigureAwait(false);
        var raw = await source.ReadPolicyAsync(new(FederationOperation.Entity, target), token).ConfigureAwait(false);
        var entity = Entity(raw);
        CheckEntityIdentity(entity, groupPath);
        var definition = InstanceGroup(source, groupPath, EntityElement(raw), token);
        var equalsNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var constraint in definition.Constraints.Values)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (constraint.ResourceType == path.ResourceType && constraint.EqualsPath is [var name])
            {
                equalsNames.Add(name);
            }
        }
        foreach (var collectionName in definition.Resources.Keys)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            var countName = collectionName + "count";
            if (!equalsNames.Contains(countName)) { continue; }
            var collection = target + "/" + collectionName;
            var members = first.Owner == FederationResolutionOwner.Producer
                ? Complete(source, collection,
                    await source.ReadPolicyAsync(new(FederationOperation.Collection, collection), token).ConfigureAwait(false))
                : await CollectionAsync(collection, token).ConfigureAwait(false);
            entity[countName] = members.Count;
        }
        var normalized = await NormalizeAsync(source, entity, groupPath, token,
            requireCollectionCounts: false).ConfigureAwait(false);
        var metadata = Element(normalized);
        var context = new GroupContext(metadata, definition);
        TrackModelDependency(source, groupPath);
        _groupContexts.Add(key, context);
        return context;
    }

    private RegistryGroupDefinition InstanceGroup(Slot source, RegistryPath path, JsonElement metadata, CancellationToken token)
    {
        var key = (source, LogicalPath(path));
        if (_instanceGroups.TryGetValue(key, out var cached)) { return cached; }
        var constraints = metadata.TryGetProperty("constraints", out var value) ? value : default;
        try
        {
            var group = RegistryMetadataValidator.ApplyGroupInstanceConstraints(
                _model.Groups[path.GroupType!], constraints, ModelJsonLimits(), _budget.ChargeWork, token);
            _instanceGroups.Add(key, group);
            return group;
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }

    private void TrackModelDependency(Slot source, RegistryPath path)
    {
        var target = LogicalPath(path);
        _dependencies.TryAdd((source.Name, target), new(source.Name, PathFor(target)));
    }

    private RegistryJsonLimits ModelJsonLimits() => JsonLimits() with
    {
        MaxNodes = (int)Math.Min(int.MaxValue, Math.Max(1, _budget.Limits.MaxWork - _budget.Work)),
    };

    private IReadOnlyList<MatchingAttribute> MatchingAttributes(RegistryResourceDefinition resource, CancellationToken token)
    {
        if (_matchingAttributes.TryGetValue(resource, out var cached)) { return cached; }
        var result = new List<MatchingAttribute>();
        Visit(resource.Attributes, []);
        _matchingAttributes.Add(resource, result);
        return result;

        void Visit(IReadOnlyDictionary<string, RegistryAttributeDefinition> definitions, string[] prefix)
        {
            _budget.CheckDepth(prefix.Length + 1);
            foreach (var definition in definitions.Values)
            {
                token.ThrowIfCancellationRequested();
                _budget.ChargeWork();
                if (definition.MatchVersions) { result.Add(new(definition, [.. prefix, definition.Name])); }
                if (definition.Type == RegistryValueType.Object) { Visit(definition.Attributes, [.. prefix, definition.Name]); }
            }
        }
    }

    private void CheckMatchingSet(RegistryGroupDefinition group, RegistryResourceDefinition resource,
        IEnumerable<JsonObject> versions, CancellationToken token)
    {
        var attributes = MatchingAttributes(resource, token);
        JsonObject? first = null;
        foreach (var version in versions)
        {
            token.ThrowIfCancellationRequested();
            _budget.ChargeWork();
            if (first is null) { first = version; continue; }
            if (RegistryMetadataValidator.IsApiResource(group, resource) &&
                !RegistryMetadataValidator.ApiVersionFormatsEqual(ModelValueAt(first, ["format"]),
                    ModelValueAt(version, ["format"])))
            {
                throw new FederationException(FederationErrorCode.InvalidPackage,
                    "The selected API Resource's Versions do not use one case-insensitively equal format identifier.",
                    "api_format_mismatch");
            }
            foreach (var attribute in attributes)
            {
                var left = ModelValueAt(first, attribute.Path);
                var right = ModelValueAt(version, attribute.Path);
                _budget.ChargeWork();
                if (!RegistryMetadataValidator.MatchVersionsEqual(resource, attribute.Path,
                    attribute.Definition.Type, left, right))
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "The selected Resource's Versions violate a static matchversions rule.", "matchversions_failure");
                }
            }
        }
    }

    private JsonNode? ModelValueAt(JsonObject value, IReadOnlyList<string> path)
    {
        JsonNode? node = value;
        foreach (var part in path)
        {
            _budget.ChargeWork();
            node = node is JsonObject parent ? parent[part] : null;
        }
        return node;
    }

}
