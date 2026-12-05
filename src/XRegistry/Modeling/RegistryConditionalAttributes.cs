// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry;

internal static class RegistryConditionalAttributes
{
    internal static JsonElement EffectiveDefault(RegistryAttributeDefinition definition,
        RegistryGroupDefinition? group, RegistryResourceDefinition? resource)
    {
        if (group is not null && resource is not null &&
            Constraint(group, resource.Plural, definition.Name) is { } constraint &&
            ModelCompiler.HasValue(constraint.DefaultValue))
        {
            return constraint.DefaultValue;
        }

        return definition.DefaultValue;
    }

    private static RegistryConstraint? Constraint(RegistryGroupDefinition group, string resourceType, string name)
    {
        if (group.Constraints.TryGetValue(resourceType + "." + name, out var constraint) &&
            References(constraint, resourceType, name))
        {
            return constraint;
        }

        foreach (var candidate in group.Constraints.Values)
        {
            if (References(candidate, resourceType, name))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool References(RegistryConstraint constraint, string resourceType, string name) =>
        constraint.ResourceType == resourceType && constraint.AttributePath.Count == 1 &&
        constraint.AttributePath[0] == name;

    internal static Dictionary<string, RegistryAttributeDefinition> Resolve(
        IReadOnlyDictionary<string, RegistryAttributeDefinition> declared,
        Func<RegistryAttributeDefinition, int, JsonElement> runtimeValue, string path,
        Action<RegistryAttributeDefinition, int>? adding = null)
    {
        var traversal = new Traversal(declared, path, adding);
        while (traversal.TryDequeue(out var next))
        {
            traversal.Apply(next, runtimeValue(next.Definition, next.Depth));
        }

        return traversal.Definitions;
    }

    internal static async ValueTask<Dictionary<string, RegistryAttributeDefinition>> ResolveAsync(
        IReadOnlyDictionary<string, RegistryAttributeDefinition> declared,
        Func<RegistryAttributeDefinition, int, ValueTask<JsonElement>> runtimeValue, string path,
        Action<RegistryAttributeDefinition, int>? adding = null, CancellationToken cancellationToken = default)
    {
        var traversal = new Traversal(declared, path, adding);
        while (traversal.TryDequeue(out var next))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = await runtimeValue(next.Definition, next.Depth).ConfigureAwait(false);
            traversal.Apply(next, value);
        }

        return traversal.Definitions;
    }

    private sealed class Traversal
    {
        private readonly Queue<(RegistryAttributeDefinition Definition, int Depth)> pending;
        private readonly string path;
        private readonly Action<RegistryAttributeDefinition, int>? adding;

        internal Traversal(IReadOnlyDictionary<string, RegistryAttributeDefinition> declared,
            string path, Action<RegistryAttributeDefinition, int>? adding)
        {
            Definitions = new Dictionary<string, RegistryAttributeDefinition>(declared, StringComparer.Ordinal);
            pending = new(declared.Values.Select(static definition => (definition, 0)));
            this.path = path;
            this.adding = adding;
        }

        internal Dictionary<string, RegistryAttributeDefinition> Definitions { get; }

        internal bool TryDequeue(out (RegistryAttributeDefinition Definition, int Depth) next) =>
            pending.TryDequeue(out next);

        internal void Apply((RegistryAttributeDefinition Definition, int Depth) next, JsonElement value)
        {
            if (!ModelCompiler.HasValue(value) || next.Definition.IfValues.Count == 0)
            {
                return;
            }

            var discriminator = ScalarValues.Text(value);
            if (next.Definition.IfValues.TryGetValue(discriminator, out var branch))
            {
                foreach (var sibling in branch.Values)
                {
                    adding?.Invoke(sibling, next.Depth + 1);
                    if (!Definitions.TryAdd(sibling.Name, sibling))
                    {
                        throw Diagnostics.Error("invalid_attribute", Diagnostics.At(path, sibling.Name),
                            "Active conditional definitions conflict.");
                    }

                    pending.Enqueue((sibling, next.Depth + 1));
                }
            }
        }
    }
}
