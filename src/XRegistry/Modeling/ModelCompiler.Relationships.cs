// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;

namespace XRegistry;

internal static partial class ModelCompiler
{
    private sealed record ResourceImport(string Group, string Resource, string Path);

    private static void CompleteRelationships(
        Dictionary<string, RegistryGroupDefinition> groups, JsonElement nodes,
        RegistryModelCompilationOptions options, CancellationToken cancellationToken)
    {
        var imports = new Dictionary<string, Dictionary<string, ResourceImport>>(StringComparer.Ordinal);
        foreach (var group in groups.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var list = new Dictionary<string, ResourceImport>(StringComparer.Ordinal);
            imports.Add(group.Plural, list);
            var node = nodes.GetProperty(group.Plural);
            var imported = Member(node, "ximportresources");
            if (!HasValue(imported))
            {
                continue;
            }

            var path = Diagnostics.At("/groups", group.Plural) + "/ximportresources";
            if (imported.ValueKind != JsonValueKind.Array)
            {
                throw Diagnostics.Error("model_error", path, "Resource imports must be an array of local type references.");
            }

            var index = 0;
            foreach (var reference in imported.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var at = Diagnostics.At(path, (index++).ToString(CultureInfo.InvariantCulture));
                if (reference.ValueKind != JsonValueKind.String)
                {
                    throw Diagnostics.Error("model_error", at, "A Resource import must be a type reference string.");
                }

                var text = reference.GetString()!;
                ChargeCompilationWork(options.ChargeWork, cancellationToken, 1L + text.Length);
                var target = ModelPaths.ParseType(text, at);
                if (target.Group is null || target.Resource is null || target.Versions is not null ||
                    target.Group == group.Plural)
                {
                    throw Diagnostics.Error("model_error", at, "An import must name another Group's Resource type.");
                }

                if (group.Resources.ContainsKey(target.Resource) ||
                    !list.TryAdd(target.Resource, new ResourceImport(target.Group, target.Resource, at)))
                {
                    throw Diagnostics.Error("model_error", at, "Imported and local Resource names must be unique.");
                }
            }
        }

        var cache = new Dictionary<(string Group, string Resource), (RegistryResourceDefinition Definition, int Depth)>();
        foreach (var group in groups.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var resource in group.Resources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cache[(group.Plural, resource.Key)] = (resource.Value, 0);
            }
        }

        (RegistryResourceDefinition Definition, int Depth) Resolve(
            string group, string resource, HashSet<(string, string)> active, string path)
        {
            ChargeCompilationWork(options.ChargeWork, cancellationToken);
            if (cache.TryGetValue((group, resource), out var resolved))
            {
                CheckDepth(active.Count + resolved.Depth, path);
                return resolved;
            }

            if (!imports.TryGetValue(group, out var groupImports) || !groupImports.TryGetValue(resource, out var imported))
            {
                throw Diagnostics.Error("model_reference_not_found", path, "The imported Resource type does not exist.");
            }

            if (!active.Add((group, resource)))
            {
                throw Diagnostics.Error("model_import_cycle", path, "Resource imports contain a circular definition.");
            }

            CheckDepth(active.Count, path);

            var target = Resolve(imported.Group, imported.Resource, active, imported.Path);
            resolved = (target.Definition, target.Depth + 1);
            active.Remove((group, resource));
            cache.Add((group, resource), resolved);
            return resolved;
        }

        void CheckDepth(int depth, string path)
        {
            if (depth > options.MaxResourceImportDepth)
            {
                throw Diagnostics.Error("model_expansion_limit", path, "The Resource import chain exceeds its depth budget.");
            }
        }

        foreach (var name in groups.Keys.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var group = groups[name];
            var resources = new Dictionary<string, RegistryResourceDefinition>(group.Resources, StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var resource in resources.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                names.Add(resource.Plural);
                names.Add(resource.Singular);
            }

            foreach (var imported in imports[name].Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (resource, _) = Resolve(imported.Group, imported.Resource, [(name, imported.Resource)], imported.Path);
                if (!names.Add(resource.Plural) ||
                    resource.Plural != resource.Singular && !names.Add(resource.Singular))
                {
                    throw Diagnostics.Error("model_error", imported.Path,
                        "Imported and local Resource singular/plural names must be unique.");
                }

                resources.Add(resource.Plural, resource);
            }

            var node = nodes.GetProperty(name);
            var path = Diagnostics.At("/groups", name);
            var system = SystemAttributes.Group(group.Singular);
            foreach (var resource in resources.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SystemAttributes.AddCollection(system, resource.Plural);
            }

            var attributes = CompileAttributes(OptionalObject(node, "attributes", path), path + "/attributes", system,
                chargeWork: options.ChargeWork, cancellationToken: cancellationToken);
            groups[name] = group with
            {
                Resources = resources.ToFrozenDictionary(StringComparer.Ordinal),
                Attributes = attributes,
                Constraints = CompileConstraints(OptionalObject(node, "constraints", path),
                    path + "/constraints", resources, attributes, options.ChargeWork, cancellationToken)
            };
        }
    }

    internal static FrozenDictionary<string, RegistryConstraint> CompileConstraints(
        JsonElement node, string path,
        IReadOnlyDictionary<string, RegistryResourceDefinition> resources,
        IReadOnlyDictionary<string, RegistryAttributeDefinition> groupAttributes,
        Action<long>? chargeWork = null, CancellationToken cancellationToken = default)
    {
        var constraints = new Dictionary<string, RegistryConstraint>(StringComparer.Ordinal);
        if (!HasValue(node))
        {
            return constraints.ToFrozenDictionary(StringComparer.Ordinal);
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in node.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            chargeWork?.Invoke(1L + entry.Name.Length);
            cancellationToken.ThrowIfCancellationRequested();
            var at = Diagnostics.At(path, entry.Name);
            var parts = ModelPaths.ParseAttributePath(entry.Name, at);
            if (parts.Count < 2 || !resources.TryGetValue(parts[0], out var resource))
            {
                throw Diagnostics.Error("model_error", at, "A constraint must begin with a defined Resource plural name.");
            }

            var attributePath = Array.AsReadOnly(parts.Skip(1).ToArray());
            var definition = ModelPaths.ResolveAttribute(resource.Attributes, attributePath, at);
            if (!identities.Add(ModelPaths.ConstraintIdentity(resource.Plural, attributePath)))
            {
                throw Diagnostics.Error("model_error", at, "Another constraint already references this attribute.");
            }

            CheckObject(entry.Value, at);
            CheckMembers(entry.Value, at, ["default", "enum", "equals"]);
            var defaultValue = Member(entry.Value, "default");
            if (HasValue(defaultValue))
            {
                ChargeCompilationWork(chargeWork, cancellationToken,
                    chargeWork is null ? 1 : 1L + defaultValue.GetRawText().Length);
                CheckScalar(definition, defaultValue, at + "/default");
                if (!ConstraintAllows(definition, defaultValue, chargeWork, cancellationToken))
                {
                    throw Diagnostics.Error("model_error", at + "/default", "The constraint default widens the attribute enumeration.");
                }
            }

            JsonElement[] values = [];
            var enumeration = Member(entry.Value, "enum");
            if (HasValue(enumeration))
            {
                if (enumeration.ValueKind != JsonValueKind.Array)
                {
                    throw Diagnostics.Error("model_error", at + "/enum", "Constraint enum must be an array.");
                }

                var accepted = new List<JsonElement>();
                foreach (var value in enumeration.EnumerateArray())
                {
                    ChargeCompilationWork(chargeWork, cancellationToken,
                        chargeWork is null ? 1 : 1L + value.GetRawText().Length);
                    CheckScalar(definition, value, at + "/enum");
                    if (!ConstraintAllows(definition, value, chargeWork, cancellationToken))
                    {
                        throw Diagnostics.Error("model_error", at + "/enum", "A constraint cannot widen allowed attribute values.");
                    }
                    accepted.Add(value);
                }
                values = accepted.ToArray();
                if (definition.Strict && definition.EnumValues.Count > 0 &&
                    definition.EnumValues.All(value => ConstraintContains(values, value, chargeWork, cancellationToken)))
                {
                    throw Diagnostics.Error("model_error", at + "/enum", "A constraint must narrow the strict attribute enumeration.");
                }
            }

            var effectiveDefault = HasValue(defaultValue) ? defaultValue : definition.DefaultValue;
            if (values.Length > 0 && HasValue(effectiveDefault) &&
                !ConstraintContains(values, effectiveDefault, chargeWork, cancellationToken))
            {
                throw Diagnostics.Error("model_error", at + "/enum", "The effective default must belong to the constraint enumeration.");
            }

            var equals = Text(entry.Value, "equals", at);
            IReadOnlyList<string> equalsPath = [];
            if (!string.IsNullOrEmpty(equals))
            {
                equalsPath = ModelPaths.ParseAttributePath(equals, at + "/equals");
                var groupAttribute = ModelPaths.ResolveAttribute(groupAttributes, equalsPath, at + "/equals");
                if (groupAttribute.Type != definition.Type)
                {
                    throw Diagnostics.Error("model_error", at + "/equals", "The Group and Resource scalar types must match.");
                }
            }

            constraints.Add(entry.Name, new RegistryConstraint(entry.Name, resource.Plural, attributePath)
            {
                DefaultValue = HasValue(defaultValue) ? defaultValue : default,
                EnumValues = Array.AsReadOnly(values),
                EqualsAttribute = string.IsNullOrEmpty(equals) ? null : equals,
                EqualsPath = equalsPath
            });
        }

        return constraints.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static bool ConstraintAllows(RegistryAttributeDefinition definition, JsonElement candidate,
        Action<long>? chargeWork, CancellationToken cancellationToken) =>
        !definition.Strict || definition.EnumValues.Count == 0 ||
        ConstraintContains(definition.EnumValues, candidate, chargeWork, cancellationToken);

    private static bool ConstraintContains(IEnumerable<JsonElement> values, JsonElement candidate,
        Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        var candidateSize = chargeWork is null ? 0 : candidate.GetRawText().Length;
        foreach (var value in values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chargeWork is not null) { chargeWork(1L + candidateSize + value.GetRawText().Length); }
            cancellationToken.ThrowIfCancellationRequested();
            if (ScalarValues.Equal(value, candidate)) { return true; }
        }
        return false;
    }
}
