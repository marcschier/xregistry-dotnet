// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json.Linq;
using XRegistry.Federation;
using XRegistry.Models;
using static XRegistry.Federation.WotJsonLdBaseResolver;

namespace XRegistry.Federation.Tests;

internal static partial class LegacyWotJsonLdProbes
{

    internal static bool MatchesProjectionProbeConcatenation(string prefix, string suffix, string? actual,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (actual is null || (long)prefix.Length + suffix.Length != actual.Length) { return false; }
        budget.ChargeWork((long)prefix.Length + suffix.Length);
        var value = actual.AsSpan();
        var matches = value.StartsWith(prefix.AsSpan(), StringComparison.Ordinal) &&
            value[prefix.Length..].SequenceEqual(suffix.AsSpan());
        cancellationToken.ThrowIfCancellationRequested();
        return matches;
    }

    private static void MarkProjectionPrefixContexts(JToken token, string prefix, string markerTerm,
        string markerBase, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (token is JObject obj)
        {
            foreach (var property in SnapshotJsonProperties(obj, budget, cancellationToken))
            {
                if (property.Name == "@context")
                {
                    MarkProjectionPrefixContext(property.Value, prefix, markerTerm, markerBase, budget,
                        cancellationToken);
                }
                else
                {
                    MarkProjectionPrefixContexts(property.Value, prefix, markerTerm, markerBase, budget,
                        cancellationToken);
                }
            }
        }
        else if (token is JArray array)
        {
            foreach (var item in array)
            {
                MarkProjectionPrefixContexts(item, prefix, markerTerm, markerBase, budget, cancellationToken);
            }
        }
    }

    internal static void MarkProjectionPrefixContext(JToken context, string prefix, string markerTerm,
        string markerBase, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (context is JObject obj)
        {
            budget.ChargeWork(prefix.Length);
            var definition = obj.Property(prefix, StringComparison.Ordinal);
            if (definition is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(markerTerm.Length);
                if (obj.Property(markerTerm, StringComparison.Ordinal) is not null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "A captured context conflicts with a projection prefix-scope probe.");
                }
                bool bound;
                if (definition.Value is JValue { Type: JTokenType.String })
                {
                    budget.ChargeWork(prefix.Length);
                    bound = !prefix.Contains('/');
                }
                else
                {
                    bound = definition.Value is JObject term &&
                        term["@prefix"] is JValue { Type: JTokenType.Boolean } flag && flag.Value<bool>();
                }
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(markerTerm.Length);
                obj.Add(markerTerm, new JObject
                {
                    ["@id"] = markerBase + (bound ? "bound" : "unbound"),
                    ["@protected"] = false
                });
            }
            MarkProjectionPrefixContexts(obj, prefix, markerTerm, markerBase, budget, cancellationToken);
        }
        else if (context is JArray array)
        {
            foreach (var item in array)
            {
                MarkProjectionPrefixContext(item, prefix, markerTerm, markerBase, budget, cancellationToken);
            }
        }
    }

    internal static HashSet<string> ProjectionRootTypes(JObject expandedRoot, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        var invalidType = false;
        foreach (var value in expandedRoot["@type"] as JArray ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value is not JValue { Type: JTokenType.String, Value: string iri })
            {
                invalidType = true;
            }
            else
            {
                AddProjectionType(types, iri, budget);
            }
        }
        if (types.Contains(ProjectionVocabulary + "projection"))
        {
            if (invalidType)
            {
                throw FederationJson.Invalid("A projection root type did not expand to an IRI.");
            }
            foreach (var type in types)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + type.Length);
                _ = FederationJson.AbsoluteUri(type);
            }
        }
        return types;
    }

    internal static JObject? FindExpandedProjectionObject(JToken expanded, string predicate,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        JObject? selected = null;
        void Find(JToken token)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (token is JObject node)
            {
                if (node.Property("@value", StringComparison.Ordinal) is not null) { return; }
                budget.ChargeWork(predicate.Length);
                if (node.Property(predicate, StringComparison.Ordinal) is not null)
                {
                    if (selected is not null)
                    {
                        throw FederationJson.Invalid("The authored projection object has competing expanded identities.");
                    }
                    selected = node;
                }
                foreach (var member in node.Properties()) { Find(member.Value); }
            }
            else if (token is JArray array)
            {
                foreach (var item in array) { Find(item); }
            }
        }
        Find(expanded);
        cancellationToken.ThrowIfCancellationRequested();
        return selected;
    }
}
