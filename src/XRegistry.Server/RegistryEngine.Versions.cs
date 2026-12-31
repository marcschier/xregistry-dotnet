// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Numerics;
using System.Text.Json.Nodes;

namespace XRegistry.Server;

public sealed partial class RegistryEngine
{
    private sealed partial class Request
    {
        private string? SemverBatchDefault(Entity resource, RegistryResourceDefinition definition, JsonObject body,
            JsonObject versions)
        {
            if (definition.VersionMode != "semver" || IsWotResource(definition) || versions.Count == 0 ||
                body.ContainsKey("meta") ||
                !definition.Attributes.TryGetValue("isdefault", out var membership) || membership.IfValues.Count == 0)
            {
                return null;
            }

            if (_flags.SetDefault is { } flag && flag != "null")
            {
                return flag == "request" ? null : flag;
            }

            var previous = ServerJson.Text(resource.Attributes, "defaultversionid");
            if (_flags.SetDefault is null && previous is not null &&
                ServerJson.Boolean(resource.Attributes, "defaultversionsticky"))
            {
                return previous;
            }

            // Include the Version addressed by the Resource envelope when there is one.
            var envelope = previous ?? Identifier(body, "versionid", resource.Key);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var version in Children(resource.Key + "/versions"))
            {
                Work();
                ids.Add(Id(version));
            }
            foreach (var version in versions)
            {
                Work();
                ids.Add(version.Key);
            }
            if (envelope is not null)
            {
                ids.Add(envelope);
            }

            string? newest = null;
            SemanticVersion? highest = null;
            foreach (var id in ids)
            {
                Work();
                if (!SemanticVersion.TryParse(id, out var candidate))
                {
                    return null;
                }
                var comparison = highest is null ? 1 : candidate.CompareTo(highest);
                if (comparison > 0 || comparison == 0 && StringComparer.OrdinalIgnoreCase.Compare(id, newest) > 0)
                {
                    highest = candidate;
                    newest = id;
                }
            }
            return newest;
        }

        private bool? CandidateDefaultMembership(Entity? resource, RegistryResourceDefinition definition,
            string? versionId, Entity? version, JsonObject? orderingInput = null)
        {
            var requested = _flags.SetDefault;
            if (requested is not null and not ("null" or "request"))
            {
                return versionId is null ? null : requested == versionId;
            }

            var singleTarget = _operation.Path.Kind == RegistryPathKind.Version ||
                _operation.Path.Kind == RegistryPathKind.Resource && definition.HasDocument && !_operation.Path.HasView;
            if (!singleTarget)
            {
                return null;
            }

            if (requested == "request")
            {
                return version is null || version.IsNew ? true : null;
            }

            if (resource is null)
            {
                return true;
            }

            var selected = ServerJson.Text(resource.Attributes, "defaultversionid");
            if (requested is null && ServerJson.Boolean(resource.Attributes, "defaultversionsticky") && selected is not null)
            {
                return versionId is null ? null : selected == versionId;
            }
            var versions = Children(resource.Key + "/versions").ToList();
            if (version is null)
            {
                if (versionId is null)
                {
                    return versions.Count == 0 ? true : null;
                }
                versions.Add(new Entity(resource.Key + "/versions/" + Uri.EscapeDataString(versionId),
                    new JsonObject { ["versionid"] = versionId }, true, false)
                { Dirty = true });
            }
            if (versions.Count == 1)
            {
                return true;
            }
            if (definition.VersionMode == "semver" && versionId is not null && versions.Count != 0)
            {
                return Id(Newest(versions, definition)) == versionId;
            }

            return versionId is null || orderingInput is null
                ? null
                : OrderedCandidateMembership(versions, definition, versionId, version, orderingInput);
        }

        private bool? OrderedCandidateMembership(IReadOnlyList<Entity> versions, RegistryResourceDefinition definition,
            string versionId, Entity? target, JsonObject input)
        {
            var ordering = new JsonObject();
            foreach (var name in new[] { "createdat", "modifiedat", "ancestorid" })
            {
                var attribute = definition.Attributes[name];
                if (!attribute.ReadOnly &&
                    !(name == "ancestorid" && attribute.Immutable && target?.Original[name] is not null) &&
                    input.TryGetPropertyValue(name, out var value))
                {
                    ordering[name] = value?.DeepClone();
                }
            }

            if (!TryOrderingTimestamp(ordering, "createdat", out var created) ||
                !TryOrderingTimestamp(ordering, "modifiedat", out var modified))
            {
                return null;
            }

            var candidates = new List<Entity>(versions.Count);
            foreach (var version in versions)
            {
                Work();
                var attributes = new JsonObject
                {
                    ["versionid"] = Id(version),
                    ["ancestorid"] = version.Attributes["ancestorid"]?.DeepClone(),
                    ["createdat"] = version.Attributes["createdat"]?.DeepClone() ?? JsonValue.Create(_now),
                    ["modifiedat"] = version.Attributes["modifiedat"]?.DeepClone() ?? JsonValue.Create(_now),
                    ["epoch"] = version.Attributes["epoch"]?.DeepClone() ?? JsonValue.Create(0)
                };
                WorkingBytes(2L * System.Text.Encoding.UTF8.GetByteCount(attributes.ToJsonString()));
                candidates.Add(new Entity(version.Key, attributes, version.IsNew, version.Stored)
                {
                    Dirty = version.Dirty
                });
            }

            var candidate = candidates.Single(version => Id(version) == versionId);
            if (ordering.ContainsKey("createdat"))
            {
                candidate.Attributes["createdat"] = created ?? _now;
            }

            if (ordering.TryGetPropertyValue("ancestorid", out var ancestor))
            {
                if (ancestor is not null &&
                    (ancestor is not JsonValue value || !value.TryGetValue<string>(out _)))
                {
                    return null;
                }

                var ancestorId = ancestor?.GetValue<string>();
                candidate.Attributes["ancestorid"] = ancestorId == "request" ? versionId : ancestorId;
            }

            var originalModified = target?.Original["modifiedat"] ?? candidate.Original["modifiedat"];
            var nextModified = modified is not null &&
                !ServerJson.SameTimestamp(JsonValue.Create(modified), originalModified) ? modified : _now;
            Touch(candidate);
            candidate.Attributes["modifiedat"] = nextModified;
            if (candidate.IsNew && candidate.Attributes["ancestorid"] is null)
            {
                var existing = candidates.Where(version => version != candidate).ToList();
                candidate.Attributes["ancestorid"] = existing.Count == 0 ? versionId : Id(Newest(existing, definition));
            }

            RebuildAncestry(candidates, definition);
            var selected = Id(Newest(candidates, definition));
            var beforeRetention = selected;
            while (definition.MaxVersions > 0 && candidates.Count > definition.MaxVersions)
            {
                var oldest = OldestFirst(candidates, definition)[0];
                if (definition.MaxVersions != BigInteger.One && Id(oldest) == selected)
                {
                    oldest = OldestFirst(candidates, definition, selected)[0];
                }

                candidates.Remove(oldest);
                if (definition.VersionMode == "manual")
                {
                    foreach (var remaining in candidates)
                    {
                        if (ServerJson.Text(remaining.Attributes, "ancestorid") == Id(oldest))
                        {
                            SetAncestor(remaining, Id(remaining));
                        }
                    }
                }

                RebuildAncestry(candidates, definition);
                if (Id(oldest) == selected)
                {
                    selected = Id(Newest(candidates, definition));
                }
            }

            selected = Id(Newest(candidates, definition));
            return definition.VersionMode == "modifiedat" || selected == beforeRetention
                ? selected == versionId
                : null;
        }

        private static bool TryOrderingTimestamp(JsonObject input, string name, out string? normalized)
        {
            normalized = null;
            if (!input.TryGetPropertyValue(name, out var value) || value is null)
            {
                return true;
            }

            if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) &&
                ScalarValues.TryTimestamp(text, out var timestamp))
            {
                normalized = timestamp;
                return true;
            }

            return false;
        }

        private void FinalizeResource(Entity resource)
        {
            if (resource.Attributes["xref"] is not null)
            {
                return;
            }

            var path = RegistryPath.Parse(resource.Key);
            var definition = ResourceDefinition(path);
            var candidates = Children(resource.Key + "/versions");
            if (candidates.Count == 0)
            {
                if (_flags.SetDefault is { } requested && requested is not ("null" or "request"))
                {
                    throw ServerErrors.With("unknown_id", resource.Key, "The requested default Version does not exist.",
                        ("singular", "version"), ("id", requested));
                }
                DeleteEntity(resource, new JsonObject());
                return;
            }

            // Reverse Group constraints apply to all candidates, even those removed by retention.
            if (definition.MaxVersions > 0 && candidates.Count > definition.MaxVersions)
            {
                (_versionsBeforePruning ??= new(StringComparer.Ordinal))[resource.Key] = candidates;
            }
            var versions = candidates.ToList();
            RebuildAncestry(versions, definition);
            var requestedDefault = _flags.SetDefault;
            if (requestedDefault == "request")
            {
                if (_newVersions.Count != 1)
                {
                    throw ServerErrors.Create(_newVersions.Count == 0 ? "defaultversionid_request" : "too_many_versions",
                        resource.Key, "The request must create exactly one Version for this default selection.");
                }

                requestedDefault = Id(Require(_newVersions[0]));
            }

            if (requestedDefault is not null)
            {
                resource.Attributes["defaultversionsticky"] = requestedDefault != "null";
                if (requestedDefault != "null")
                {
                    resource.Attributes["defaultversionid"] = requestedDefault;
                }
            }

            var selected = ServerJson.Text(resource.Attributes, "defaultversionid");
            var sticky = ServerJson.Boolean(resource.Attributes, "defaultversionsticky");
            if (sticky && definition.MaxVersions == BigInteger.One)
            {
                throw ServerErrors.Create("setdefaultversionsticky_false", resource.Key, "A one-Version Resource cannot have a sticky default.");
            }

            if (sticky && selected is not null && versions.All(version => Id(version) != selected))
            {
                var deleted = WasDeleted(resource.Key + "/versions/" + Uri.EscapeDataString(selected));
                if (!deleted || requestedDefault is not null and not "null")
                {
                    throw ServerErrors.With("unknown_id", resource.Key, "The requested default Version does not exist.",
                        ("singular", "version"), ("id", selected));
                }

                sticky = false;
                resource.Attributes["defaultversionsticky"] = false;
            }

            if (!sticky || selected is null)
            {
                selected = Id(Newest(versions, definition));
            }

            if (ServerJson.Text(resource.Attributes, "defaultversionid") != selected ||
                !JsonNode.DeepEquals(resource.Original["defaultversionsticky"], resource.Attributes["defaultversionsticky"]))
            {
                Touch(resource);
            }

            resource.Attributes["defaultversionid"] = selected;
            resource.Attributes["defaultversionsticky"] = sticky;
            var group = Require(ServerJson.Key(RegistryPath.ForGroup(path.GroupType!, path.GroupId!)));
            var preserveUnchangedVersions = !_modelChanged &&
                ServerJson.Equal(group.Original["constraints"], group.Attributes["constraints"]);
            if (definition.VersionMode == "modifiedat" && definition.MaxVersions > 0 &&
                versions.Count > definition.MaxVersions &&
                definition.Attributes.TryGetValue("isdefault", out var membership) && membership.IfValues.Count != 0)
            {
                CompleteModifiedAtRetention(resource, definition, versions, selected, sticky, preserveUnchangedVersions);
                return;
            }
            var validationVersions = new List<ValidationVersion>(versions.Count);
            foreach (var version in versions)
            {
                var preserve = preserveUnchangedVersions && !version.Dirty && !version.IsNew;
                validationVersions.Add(new(version, Complete(version, preserve)));
            }
            CompleteResourceMetadata(resource);
            CheckMatchVersions(versions, definition.Attributes, includeDefaultMembership: false);
            _validationResources.Add(new(resource, ServerJson.Own(resource.Attributes, _engine.Limits.Json),
                validationVersions));
            resource.Attributes["defaultversionid"] = PruneVersions(versions, definition, selected);
            if (!sticky)
            {
                var newest = Id(Newest(versions, definition));
                if (ServerJson.Text(resource.Attributes, "defaultversionid") != newest)
                {
                    Touch(resource);
                    resource.Attributes["defaultversionid"] = newest;
                }
            }
        }

        private string PruneVersions(List<Entity> versions, RegistryResourceDefinition definition, string selected)
        {
            while (definition.MaxVersions > 0 && versions.Count > definition.MaxVersions)
            {
                var ordered = OldestFirst(versions, definition);
                var oldest = ordered[0];
                if (definition.MaxVersions != BigInteger.One && Id(oldest) == selected)
                {
                    foreach (var version in versions)
                    {
                        Work();
                    }
                    oldest = OldestFirst(versions, definition, selected)[0];
                }
                DeleteEntity(oldest, new JsonObject());
                versions.Remove(oldest);
                RebuildAncestry(versions, definition);
                if (Id(oldest) == selected)
                {
                    selected = Id(Newest(versions, definition));
                }
            }
            return selected;
        }

        private void CompleteModifiedAtRetention(Entity resource, RegistryResourceDefinition definition,
            List<Entity> versions, string selected, bool sticky, bool preserveUnchangedVersions)
        {
            var originalVersions = versions.ToArray();
            // Compatibility checks still need the original ancestry and the pruned candidates.
            var previousAncestors = definition.ValidateCompatibility
                ? originalVersions.ToDictionary(Id, version => version.Attributes["ancestorid"]?.DeepClone(), StringComparer.Ordinal)
                : null;
            selected = PruneVersions(versions, definition, selected);
            resource.Attributes["defaultversionid"] = sticky ? selected : Id(Newest(versions, definition));
            var validationVersions = new List<ValidationVersion>(originalVersions.Length);
            foreach (var version in originalVersions)
            {
                var metadata = Complete(version, preserveUnchangedVersions && !version.Dirty && !version.IsNew);
                if (previousAncestors?[Id(version)] is { } ancestor)
                {
                    var validationMetadata = ServerJson.Object(metadata);
                    validationMetadata["ancestorid"] = ancestor;
                    metadata = ServerJson.Own(validationMetadata, _engine.Limits.Json);
                }
                validationVersions.Add(new(version, metadata));
            }
            CompleteResourceMetadata(resource);
            CheckMatchVersions(originalVersions, definition.Attributes, includeDefaultMembership: false);
            _validationResources.Add(new(resource, ServerJson.Own(resource.Attributes, _engine.Limits.Json),
                validationVersions));
        }

        private void ReconcileValidatedOrdering()
        {
            foreach (var key in _resources)
            {
                var resource = Find(key);
                if (resource is null || resource.Attributes["xref"] is not null)
                {
                    continue;
                }

                var definition = ResourceDefinition(RegistryPath.Parse(key));
                var versions = Children(key + "/versions");
                RebuildAncestry(versions, definition);
                if (!ServerJson.Boolean(resource.Attributes, "defaultversionsticky"))
                {
                    var newest = Id(Newest(versions, definition));
                    if (ServerJson.Text(resource.Attributes, "defaultversionid") != newest)
                    {
                        Touch(resource);
                        resource.Attributes["defaultversionid"] = newest;
                    }
                }

                CompleteResourceMetadata(resource);
                foreach (var version in versions)
                {
                    Complete(version, preserveAttributes: !version.Dirty);
                }
                CheckMatchVersions(versions, definition.Attributes);
            }
        }

        private void CompleteResourceMetadata(Entity resource)
        {
            try
            {
                Complete(resource);
            }
            catch (RegistryException exception) when (_modelChanged && !resource.IsNew &&
                exception.Diagnostic.Code is "unknown_attribute" or "invalid_attribute" or "required_attribute_missing")
            {
                throw new RegistryException(new("model_compliance_error", "/model",
                    "Existing Resource metadata does not comply with the proposed model."), exception);
            }
        }

        private void RebuildAncestry(IReadOnlyList<Entity> versions, RegistryResourceDefinition definition)
        {
            if (definition.VersionMode != "manual")
            {
                var repeat = true;
                // Repairing ancestry can itself update modifiedat and change the next ordering.
                while (repeat)
                {
                    repeat = false;
                    var ordered = OldestFirst(versions, definition);
                    for (var index = 0; index < ordered.Count; index++)
                    {
                        Work();
                        var ancestor = Id(ordered[Math.Max(0, index - 1)]);
                        if (ServerJson.Text(ordered[index].Attributes, "ancestorid") != ancestor)
                        {
                            SetAncestor(ordered[index], ancestor);
                            repeat |= definition.VersionMode == "modifiedat";
                        }
                    }
                }
            }
            else
            {
                var ids = versions.ToDictionary(Id, StringComparer.Ordinal);
                foreach (var version in versions)
                {
                    Work();
                    var ancestor = ServerJson.Text(version.Attributes, "ancestorid");
                    if (ancestor is null)
                    {
                        SetAncestor(version, Id(version));
                    }
                    else if (!ids.ContainsKey(ancestor))
                    {
                        if (WasDeleted(Parent(version.Key) + "/" + Uri.EscapeDataString(ancestor)))
                        {
                            SetAncestor(version, Id(version));
                        }
                        else
                        {
                            throw ServerErrors.With("unknown_id", ResourceKey(RegistryPath.Parse(version.Key)), "The ancestor Version does not exist.",
                                ("singular", "version"), ("id", ancestor));
                        }
                    }
                }

                var visited = new Dictionary<string, bool>(StringComparer.Ordinal);
                var trail = new List<string>();
                foreach (var version in versions)
                {
                    trail.Clear();
                    var current = version;
                    while (true)
                    {
                        Work();
                        var currentId = Id(current);
                        if (visited.TryGetValue(currentId, out var complete))
                        {
                            if (!complete)
                            {
                                throw ServerErrors.With("ancestor_circular_reference", ResourceKey(RegistryPath.Parse(version.Key)),
                                    "The Version ancestry contains a cycle.", ("list", string.Join(", ", trail.Append(currentId))));
                            }

                            break;
                        }

                        visited.Add(currentId, false);
                        trail.Add(currentId);
                        var parent = ServerJson.Text(current.Attributes, "ancestorid")!;
                        if (parent == currentId)
                        {
                            break;
                        }

                        current = ids[parent];
                    }

                    foreach (var id in trail)
                    {
                        visited[id] = true;
                    }
                }
            }

            if (definition.SingleVersionRoot && versions.Count(version => Id(version) == ServerJson.Text(version.Attributes, "ancestorid")) > 1)
            {
                throw ServerErrors.With("multiple_roots", ResourceKey(RegistryPath.Parse(versions[0].Key)),
                    "This Resource type permits only one ancestry root.", ("plural", definition.Plural));
            }
        }

        private void SetAncestor(Entity entity, string ancestor)
        {
            if (ServerJson.Text(entity.Attributes, "ancestorid") != ancestor)
            {
                Touch(entity);
                entity.Attributes["ancestorid"] = ancestor;
            }
        }

        private static string Id(Entity version) => ServerJson.Text(version.Attributes, "versionid") ??
            Uri.UnescapeDataString(version.Key[(version.Key.LastIndexOf('/') + 1)..]);

        private static Entity Newest(IReadOnlyList<Entity> versions, RegistryResourceDefinition definition)
        {
            if (definition.VersionMode != "manual")
            {
                return OldestFirst(versions, definition)[^1];
            }

            var ancestors = versions.Where(version => Id(version) != ServerJson.Text(version.Attributes, "ancestorid"))
                .Select(version => ServerJson.Text(version.Attributes, "ancestorid")).ToHashSet(StringComparer.Ordinal);
            var leaves = versions.Where(version => !ancestors.Contains(Id(version))).ToList();
            if (leaves.Count == 0)
            {
                throw ServerErrors.With("ancestor_circular_reference", ResourceKey(RegistryPath.Parse(versions[0].Key)),
                    "The Version ancestry has no leaf.", ("list", string.Join(", ", versions.Select(Id))));
            }

            leaves.Sort((left, right) => CompareTime(left, right, "createdat"));
            return leaves[^1];
        }

        private static List<Entity> OldestFirst(IReadOnlyList<Entity> versions, RegistryResourceDefinition definition,
            string? excludedVersionId = null)
        {
            var ordered = versions.Where(version => Id(version) != excludedVersionId).ToList();
            if (definition.VersionMode == "manual")
            {
                var roots = ordered.Where(version =>
                    Id(version) == ServerJson.Text(version.Attributes, "ancestorid") ||
                    excludedVersionId is not null && ServerJson.Text(version.Attributes, "ancestorid") == excludedVersionId).ToList();
                if (roots.Count == 0)
                {
                    throw ServerErrors.With("ancestor_circular_reference", ResourceKey(RegistryPath.Parse(versions[0].Key)),
                        "The Version ancestry has no root.", ("list", string.Join(", ", versions.Select(Id))));
                }

                roots.Sort((left, right) => CompareTime(left, right, "createdat"));
                var nonRoots = ordered.Except(roots).OrderBy(Id, StringComparer.OrdinalIgnoreCase);
                return [.. roots, .. nonRoots];
            }

            if (definition.VersionMode == "semver")
            {
                var parsed = ordered.ToDictionary(Id, version =>
                    SemanticVersion.TryParse(Id(version), out var value) ? value :
                    throw ServerErrors.With("invalid_attribute", version.Key,
                        "The Version identifier is not a Semantic Version 2.0.0 value.", ("name", "versionid")),
                    StringComparer.Ordinal);
                ordered.Sort((left, right) =>
                {
                    var comparison = parsed[Id(left)].CompareTo(parsed[Id(right)]);
                    return comparison == 0 ? StringComparer.OrdinalIgnoreCase.Compare(Id(left), Id(right)) : comparison;
                });
            }
            else
            {
                ordered.Sort((left, right) => CompareTime(left, right, definition.VersionMode));
            }

            return ordered;
        }

        private static int CompareTime(Entity left, Entity right, string field)
        {
            var a = ServerJson.Text(left.Attributes, field)!;
            var b = ServerJson.Text(right.Attributes, field)!;
            var comparison = ServerJson.CompareTimestamps(a, b);

            return comparison == 0 ? StringComparer.OrdinalIgnoreCase.Compare(Id(left), Id(right)) : comparison;
        }

        private void CheckMatchVersions(IReadOnlyList<Entity> versions, IReadOnlyDictionary<string, RegistryAttributeDefinition> definitions,
            bool includeDefaultMembership = true)
        {
            if (versions.Count < 2)
            {
                return;
            }

            var versionPath = RegistryPath.Parse(versions[0].Key);
            var resourceDefinition = ResourceDefinition(versionPath);
            var groupDefinition = _model.Groups[versionPath.GroupType!];
            if (RegistryMetadataValidator.IsApiResource(groupDefinition, resourceDefinition))
            {
                var firstFormat = versions[0].Attributes["format"];
                for (var index = 1; index < versions.Count; index++)
                {
                    Work();
                    if (RegistryMetadataValidator.ApiVersionFormatsEqual(firstFormat, versions[index].Attributes["format"]))
                    {
                        continue;
                    }

                    if (_modelChanged)
                    {
                        throw ServerErrors.Create("model_compliance_error", "/model",
                            "Existing API Versions do not use one case-insensitively equal format identifier.");
                    }

                    throw ServerErrors.With("mismatched_version_attribute", ResourceKey(RegistryPath.Parse(versions[0].Key)),
                        "API Versions must use the same format identifier, compared case-insensitively.", ("name", "format"));
                }
            }

            var defaultId = ServerJson.Text(Require(ResourceKey(RegistryPath.Parse(versions[0].Key))).Attributes, "defaultversionid");
            CheckObject(versions.Select(static version => version.Attributes).ToList(), definitions, "");
            void CheckObject(List<JsonObject> values, IReadOnlyDictionary<string, RegistryAttributeDefinition> shape, string pointer)
            {
                foreach (var definition in shape.Values)
                {
                    Work();
                    var first = values[0][definition.Name];
                    var defaultMembership = pointer.Length == 0 && definition.Name == "isdefault";
                    if (definition.MatchVersions && (!defaultMembership || includeDefaultMembership))
                    {
                        for (var index = 1; index < values.Count; index++)
                        {
                            Work();
                            // Default membership is derived after final ordering/retention, not stored in the Version record.
                            var equal = defaultMembership
                                ? (Id(versions[0]) == defaultId) == (Id(versions[index]) == defaultId)
                                : RegistryMetadataValidator.MatchVersionsEqual(resourceDefinition,
                                    pointer.Length == 0 ? [definition.Name] : [.. pointer.Split('/'), definition.Name],
                                    definition.Type, first, values[index][definition.Name]);
                            if (!equal)
                            {
                                if (_modelChanged)
                                {
                                    throw ServerErrors.Create("model_compliance_error", "/model",
                                        "Existing Versions do not satisfy the proposed model's cross-Version equality rule.");
                                }

                                throw ServerErrors.With("mismatched_version_attribute", ResourceKey(RegistryPath.Parse(versions[0].Key)),
                                    "A matchversions attribute differs between Versions.",
                                    ("name", (pointer + "/" + definition.Name).TrimStart('/').Replace('/', '.')));
                            }
                        }
                    }

                    if (definition.Type == RegistryValueType.Object)
                    {
                        var nested = values.Select(value => value[definition.Name] as JsonObject ?? new JsonObject()).ToList();
                        CheckObject(nested, definition.Attributes, pointer + "/" + definition.Name);
                    }

                    foreach (var conditional in definition.IfValues.Values)
                    {
                        CheckObject(values, conditional, pointer);
                    }
                }
            }
        }
    }
}
