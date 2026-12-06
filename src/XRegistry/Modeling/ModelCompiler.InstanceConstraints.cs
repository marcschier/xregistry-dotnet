// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Text.Json;

namespace XRegistry;

internal static partial class ModelCompiler
{
    internal static RegistryGroupDefinition ApplyInstanceConstraints(RegistryGroupDefinition group,
        JsonElement constraints, RegistryJsonLimits limits, Action<long>? chargeWork, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!HasValue(constraints)) { return group; }
        var bounded = RegistryJson.FromElement(constraints, limits);
        CheckObject(bounded.RootElement, "/constraints");
        long work = 0;
        void Charge(long count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count < 0 || count > limits.MaxNodes - work)
            {
                throw Diagnostics.Error("node_limit", "/constraints", "The Group constraint work budget was exceeded.");
            }
            chargeWork?.Invoke(count);
            work += count;
        }

        var merged = group.Constraints.ToDictionary(StringComparer.Ordinal);
        var typeConstraints = new Dictionary<string, KeyValuePair<string, RegistryConstraint>>(StringComparer.Ordinal);
        foreach (var pair in group.Constraints)
        {
            typeConstraints.TryAdd(ModelPaths.ConstraintIdentity(pair.Value.ResourceType, pair.Value.AttributePath), pair);
        }

        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in bounded.RootElement.EnumerateObject())
        {
            Charge(1L + entry.Name.Length);
            var path = Diagnostics.At("/constraints", entry.Name);
            CheckObject(entry.Value, path);
            CheckMembers(entry.Value, path, ["default", "enum", "equals"]);
            var parts = ModelPaths.ParseAttributePath(entry.Name, path);
            RegistryConstraint? original = null;
            if (parts.Count >= 2)
            {
                var identity = ModelPaths.ConstraintIdentity(parts[0], parts.Skip(1));
                if (!identities.Add(identity))
                {
                    throw Diagnostics.Error("model_error", path, "Another constraint already references this attribute.");
                }

                // An instance key replaces the Group type constraint that names the same attribute, whatever its spelling.
                if (typeConstraints.TryGetValue(identity, out var typeConstraint))
                {
                    original = typeConstraint.Value;
                    merged.Remove(typeConstraint.Key);
                }
            }

            var requestedDefault = Member(entry.Value, "default");
            var requestedEnum = Member(entry.Value, "enum");
            var requestedEquals = Member(entry.Value, "equals");
            var useEnum = HasValue(requestedEnum) &&
                (requestedEnum.ValueKind != JsonValueKind.Array || requestedEnum.GetArrayLength() != 0);
            var useEquals = HasValue(requestedEquals) &&
                (requestedEquals.ValueKind != JsonValueKind.String || requestedEquals.GetString()!.Length != 0);

            if (useEnum && requestedEnum.ValueKind == JsonValueKind.Array && original is { EnumValues.Count: > 0 })
            {
                foreach (var candidate in requestedEnum.EnumerateArray())
                {
                    var matched = false;
                    foreach (var allowed in original.EnumValues)
                    {
                        Charge(1L + candidate.GetRawText().Length + allowed.GetRawText().Length);
                        if (ScalarValues.Equal(candidate, allowed)) { matched = true; break; }
                    }
                    if (!matched)
                    {
                        throw Diagnostics.Error("model_error", path + "/enum",
                            "A Group instance enumeration cannot widen its Group type constraint.");
                    }
                }
            }
            if (useEquals && requestedEquals.ValueKind == JsonValueKind.String &&
                original?.EqualsAttribute is { } originalEquals && requestedEquals.GetString() != originalEquals)
            {
                throw Diagnostics.Error("model_error", path + "/equals",
                    "A Group instance cannot replace its Group type equals constraint.");
            }

            var definition = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WritePropertyName(entry.Name);
                writer.WriteStartObject();
                if (HasValue(requestedDefault))
                {
                    Charge(1L + requestedDefault.GetRawText().Length);
                    writer.WritePropertyName("default");
                    requestedDefault.WriteTo(writer);
                }
                else if (original is not null && HasValue(original.DefaultValue))
                {
                    Charge(1L + original.DefaultValue.GetRawText().Length);
                    writer.WritePropertyName("default");
                    original.DefaultValue.WriteTo(writer);
                }
                if (useEnum)
                {
                    Charge(1L + requestedEnum.GetRawText().Length);
                    writer.WritePropertyName("enum");
                    requestedEnum.WriteTo(writer);
                }
                else if (original is { EnumValues.Count: > 0 })
                {
                    writer.WritePropertyName("enum");
                    writer.WriteStartArray();
                    foreach (var value in original.EnumValues)
                    {
                        Charge(1L + value.GetRawText().Length);
                        value.WriteTo(writer);
                    }
                    writer.WriteEndArray();
                }
                if (useEquals)
                {
                    Charge(1L + requestedEquals.GetRawText().Length);
                    writer.WritePropertyName("equals");
                    requestedEquals.WriteTo(writer);
                }
                else if (original?.EqualsAttribute is { } equals)
                {
                    Charge(1L + equals.Length);
                    writer.WriteString("equals", equals);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }, limits);
            merged[entry.Name] = CompileConstraints(definition.RootElement, "/constraints", group.Resources,
                group.Attributes, Charge, cancellationToken)[entry.Name];
        }
        return group with { Constraints = merged.ToFrozenDictionary(StringComparer.Ordinal) };
    }
}
