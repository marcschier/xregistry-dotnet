// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed partial class Request
    {
        private readonly Dictionary<string, RegistryGroupDefinition> _constraintGroups = new(StringComparer.Ordinal);

        private void ScheduleGroupConstraintDependents(Entity group)
        {
            if (_modelChanged)
            {
                return;
            }

            var path = RegistryPath.Parse(group.Key);
            var definition = GroupForValidation(path);
            var changedConstraints = !ServerJson.Equal(group.Original["constraints"], group.Attributes["constraints"]);
            var affectedTypes = new HashSet<string>(StringComparer.Ordinal);
            if (changedConstraints)
            {
                affectedTypes.UnionWith(definition.Resources.Keys);
            }
            else
            {
                foreach (var constraint in definition.Constraints.Values)
                {
                    Work();
                    if (constraint.EqualsPath.Count != 0 &&
                        !ServerJson.Equal(At(group.Original, constraint.EqualsPath), At(group.Attributes, constraint.EqualsPath)))
                    {
                        affectedTypes.Add(constraint.ResourceType);
                    }
                }
            }

            if (!ServerJson.Equal(group.Original["envelope"], group.Attributes["envelope"]) ||
                !ServerJson.Equal(group.Original["protocol"], group.Attributes["protocol"]))
            {
                foreach (var resource in definition.Resources.Values)
                {
                    Work();
                    if (RegistryDomainRules.HasMessageGroupContract(definition, resource))
                    {
                        affectedTypes.Add(resource.Plural);
                    }
                }
            }

            if (definition.Singular == "apigroup" &&
                !ServerJson.Equal(group.Original["format"], group.Attributes["format"]))
            {
                foreach (var resource in definition.Resources.Values)
                {
                    Work();
                    if (RegistryMetadataValidator.IsApiResource(definition, resource))
                    {
                        affectedTypes.Add(resource.Plural);
                    }
                }
            }

            foreach (var type in affectedTypes)
            {
                foreach (var resource in Children(group.Key + "/" + type))
                {
                    Work();
                    _resources.Add(resource.Key);
                }
            }
        }

        private JsonNode? At(JsonObject metadata, IReadOnlyList<string> path)
        {
            JsonNode? value = metadata;
            foreach (var part in path)
            {
                Work();
                value = value is JsonObject obj ? obj[part] : null;
            }

            return value;
        }

        private RegistryGroupDefinition GroupForValidation(RegistryPath path)
        {
            var key = ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!));
            if (_constraintGroups.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var definition = _model.Groups[path.GroupType!];
            var group = Require(key);
            if (group.Attributes["constraints"] is not JsonObject constraints || constraints.Count == 0)
            {
                return definition;
            }

            foreach (var _ in constraints) { Work(); }
            try
            {
                var limits = _engine._options.ModelCompilation.JsonLimits;
                var input = ServerJson.Own(constraints, limits);
                definition = RegistryMetadataValidator.ApplyGroupInstanceConstraints(
                    definition, input.RootElement, limits, cancellationToken: _ct);
            }
            catch (RegistryException exception)
            {
                throw ServerErrors.Wrap(new RegistryException(new("invalid_attribute", key,
                    "The Group's constraints are invalid or widen its Resource model."), exception), "invalid_attribute", key, ("name", "constraints"));
            }

            _constraintGroups.Add(key, definition);
            return definition;
        }
    }
}
