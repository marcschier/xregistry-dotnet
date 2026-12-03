// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

internal sealed class VersionMatchingConstraints
{
    internal sealed record Attribute(RegistryAttributeDefinition Definition, string[] Path);

    private readonly Dictionary<RegistryResourceDefinition, IReadOnlyList<Attribute>> _attributes =
        new(ReferenceEqualityComparer.Instance);

    internal void Clear() => _attributes.Clear();

    internal IReadOnlyList<Attribute> Get(RegistryResourceDefinition resource, FederationReadBudget budget,
        CancellationToken token)
    {
        if (_attributes.TryGetValue(resource, out var cached)) { return cached; }
        var result = new List<Attribute>();
        Visit(resource.Attributes, []);
        _attributes.Add(resource, result);
        return result;

        void Visit(IReadOnlyDictionary<string, RegistryAttributeDefinition> definitions, string[] prefix)
        {
            budget.CheckDepth(prefix.Length + 1);
            foreach (var definition in definitions.Values)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (definition.MatchVersions) { result.Add(new(definition, [.. prefix, definition.Name])); }
                if (definition.Type == RegistryValueType.Object)
                {
                    Visit(definition.Attributes, [.. prefix, definition.Name]);
                }
            }
        }
    }

    internal void ValidateCaptured(RegistryResourceDefinition resource, RegistryGroupDefinition group,
        IReadOnlyList<CapturedVersionOrdering.Version> versions, FederationReadBudget budget, CancellationToken token)
    {
        var matching = Get(resource, budget, token);
        if (versions.Count < 2) { return; }
        if (RegistryMetadataValidator.IsApiResource(group, resource))
        {
            var format = new Attribute(resource.Attributes["format"], ["format"]);
            var hasDefault = HasDefault(resource, group, format, budget, token);
            ValidateApiFormats(format, versions, hasDefault, budget, token);
        }

        foreach (var attribute in matching)
        {
            // Core document view removes these values, so it cannot establish their equality.
            if (attribute.Path is ["formatvalidated" or "compatibilityvalidated"])
            {
                continue;
            }
            var hasDefault = HasDefault(resource, group, attribute, budget, token);
            var first = Value(versions[0].Value, attribute, hasDefault, budget, token);
            ValidateScalar(first, attribute.Definition.Type, budget);
            for (var index = 1; index < versions.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var next = Value(versions[index].Value, attribute, hasDefault, budget, token);
                ValidateScalar(next, attribute.Definition.Type, budget);
                if (!RegistryMetadataValidator.MatchVersionsEqual(resource, attribute.Path,
                    attribute.Definition.Type, first, next))
                {
                    throw FederationJson.Invalid("Captured Versions violate a model matchversions constraint.");
                }
            }
        }
    }

    internal static void ValidateCapturedApiAlias(RegistryResourceDefinition resource,
        IReadOnlyList<CapturedVersionOrdering.Version> versions, FederationReadBudget budget, CancellationToken token)
    {
        if (versions.Count < 2) { return; }
        var format = new Attribute(resource.Attributes["format"], ["format"]);
        var hasDefault = format.Definition.DefaultValue.ValueKind != JsonValueKind.Undefined;
        ValidateApiFormats(format, versions, hasDefault, budget, token);
    }

    private static void ValidateApiFormats(Attribute format, IReadOnlyList<CapturedVersionOrdering.Version> versions,
        bool hasDefault, FederationReadBudget budget, CancellationToken token)
    {
        var first = Value(versions[0].Value, format, hasDefault, budget, token);
        ValidateScalar(first, RegistryValueType.String, budget);
        for (var index = 1; index < versions.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var next = Value(versions[index].Value, format, hasDefault, budget, token);
            ValidateScalar(next, RegistryValueType.String, budget);
            if (!RegistryMetadataValidator.ApiVersionFormatsEqual(first, next))
            {
                throw FederationJson.Invalid("Captured API Versions do not use one case-insensitively equal format identifier.");
            }
        }
    }

    private static bool HasDefault(RegistryResourceDefinition resource, RegistryGroupDefinition group,
        Attribute attribute, FederationReadBudget budget, CancellationToken token)
    {
        foreach (var constraint in group.Constraints.Values)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + constraint.AttributePath.Count);
            if (constraint.ResourceType == resource.Plural &&
                constraint.DefaultValue.ValueKind != JsonValueKind.Undefined &&
                constraint.AttributePath.SequenceEqual(attribute.Path, StringComparer.Ordinal))
            {
                return true;
            }
        }
        return attribute.Definition.DefaultValue.ValueKind != JsonValueKind.Undefined;
    }

    private static JsonElement Value(JsonElement metadata, Attribute attribute, bool hasDefault,
        FederationReadBudget budget, CancellationToken token)
    {
        var owner = metadata;
        for (var index = 0; index + 1 < attribute.Path.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (owner.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) { return default; }
            if (owner.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A captured matchversions attribute has a non-object parent.");
            }
            if (!owner.TryGetProperty(attribute.Path[index], out owner)) { return default; }
        }
        budget.ChargeWork();
        if (owner.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) { return default; }
        if (owner.ValueKind != JsonValueKind.Object)
        {
            throw FederationJson.Invalid("A captured matchversions attribute has a non-object parent.");
        }
        if (owner.TryGetProperty(attribute.Path[^1], out var value) && value.ValueKind != JsonValueKind.Null)
        {
            return value;
        }
        if (attribute.Definition.Required || hasDefault)
        {
            throw FederationJson.Invalid("A required captured matchversions attribute is missing.");
        }
        return default;
    }

    private static void ValidateScalar(JsonElement value, RegistryValueType type, FederationReadBudget budget)
    {
        if (value.ValueKind == JsonValueKind.Undefined) { return; }
        budget.ChargeWork(value.GetRawText().Length + 1L);
        if (!ScalarValues.Matches(type, value))
        {
            throw FederationJson.Invalid("A captured matchversions attribute has an invalid scalar value.");
        }
    }
}
