// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    internal static (ActiveContext Context, ActiveContext TypeContext) PrepareNodeContext(JsonElement node,
        string? activeProperty, Uri documentBase, ActiveContext context, CapturedContextSource source,
        FederationReadBudget budget, bool fromMap, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FederationJson.RequireObject(node);
        budget.ChargeWork(1L + (activeProperty?.Length ?? 0));
        ContextScope? propertyScope = activeProperty is not null &&
            context.Terms.Mappings.TryGetValue(activeProperty, out var property) ? property.Scope : null;
        if (!fromMap && context.Previous is { } previous && IsNewNode())
        {
            context = previous;
        }
        if (propertyScope is { } scope)
        {
            context = context.ApplyScope(scope, source, budget, propertyScope: true, cancellationToken);
        }

        JsonElement local = default;
        foreach (var member in node.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.NameEquals("@context"u8)) { local = member.Value; break; }
        }
        if (local.ValueKind != JsonValueKind.Undefined)
        {
            context = context.Apply(local, documentBase, source, budget, cancellationToken);
        }

        var typeContext = context;
        var typeOrder = Comparer<string>.Create((left, right) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + Math.Min(left.Length, right.Length));
            return string.CompareOrdinal(left, right);
        });
        var typeEntries = new SortedDictionary<string, JsonElement>(typeOrder);
        foreach (var member in node.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var name = member.Name;
            if (ExpandName(name, typeContext) == "@type" && !typeEntries.TryAdd(name, member.Value))
            {
                throw FederationJson.Invalid("A JSON-LD node repeats a type member.");
            }
        }
        foreach (var (_, value) in typeEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.ValueKind == JsonValueKind.Array)
            {
                var scopedTypes = new SortedDictionary<string, (ContextScope Scope, int Count)>(typeOrder);
                foreach (var item in value.EnumerateArray())
                {
                    if (GetScope(item) is not { } pair) { continue; }
                    var count = scopedTypes.TryGetValue(pair.Name, out var existing) ? existing.Count + 1 : 1;
                    scopedTypes[pair.Name] = (pair.Scope, count);
                }
                foreach (var (_, entry) in scopedTypes)
                {
                    for (var index = 0; index < entry.Count; index++)
                    {
                        ApplyType(entry.Scope);
                    }
                }
            }
            else if (GetScope(value) is { } pair)
            {
                ApplyType(pair.Scope);
            }
        }
        return (context, typeContext);

        bool IsNewNode()
        {
            var count = 0;
            var id = false;
            foreach (var member in node.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                switch (ExpandName(member.Name, context))
                {
                    case "@value": return false;
                    case "@id": id = true; break;
                }
                count++;
            }
            return count != 1 || !id;
        }

        (string Name, ContextScope Scope)? GetScope(JsonElement value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value.ValueKind != JsonValueKind.String) { return null; }
            var name = value.GetString()!;
            budget.ChargeWork(1L + name.Length);
            return typeContext.Terms.Mappings.TryGetValue(name, out var term) && term.Scope is { } scope
                ? (name, scope) : null;
        }

        void ApplyType(ContextScope scope) =>
            context = context.ApplyScope(scope, source, budget, propertyScope: false, cancellationToken);

        string? ExpandName(string name, ActiveContext active) =>
            ExpandContextIri(name, active.Terms.Mappings, active.Terms.Vocabulary, active.Defaults.Base,
                useVocabulary: true, documentRelative: false, budget, cancellationToken);
    }
}
