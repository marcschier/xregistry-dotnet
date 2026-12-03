// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    internal readonly record struct ExpandedContextValue(JsonElement Value, string? Id = null, string? Type = null,
        string? Language = null, string? Direction = null);

    internal static ExpandedContextValue ExpandContextValue(JsonElement value, ContextIriMapping term, ActiveContext context,
        FederationReadBudget budget, CancellationToken cancellationToken, bool formTarget = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (term.Type == "@json")
        {
            return new(value, Type: "@json");
        }
        if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
        {
            throw FederationJson.Invalid("JSON-LD value expansion requires a scalar unless the term uses @json.");
        }
        if (value.ValueKind == JsonValueKind.String && term.Type is "@id" or "@vocab")
        {
            var text = value.GetString()!;
            if (formTarget)
            {
                budget.ChargeWork(1L + text.Length);
                if (text.Contains('{'))
                {
                    if (DocumentUriReference.HasAuthoredUserInfo(text))
                    {
                        throw new FederationException(FederationErrorCode.PolicyDenied, "Embedded credentials are prohibited.");
                    }
                    if (!UriSyntax.IsTemplate(text))
                    {
                        throw FederationJson.Invalid("The form target is not a URI template.");
                    }
                    // A template has no concrete identifier until the routing owner supplies its variables.
                    return new(value);
                }
            }
            var id = ExpandContextIri(text, context.Terms.Mappings, context.Terms.Vocabulary,
                context.Defaults.Base, useVocabulary: term.Type == "@vocab", documentRelative: true, budget,
                cancellationToken);
            return new(default, Id: id);
        }
        if (term.Type is not (null or "@id" or "@vocab" or "@none"))
        {
            return new(value, Type: term.Type);
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            return new(value);
        }
        return new(value,
            Language: term.Language.IsSpecified ? term.Language.Value : context.Defaults.Language,
            Direction: term.Direction.IsSpecified ? term.Direction.Value : context.Defaults.Direction);
    }
}
