// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    [Flags]
    internal enum ContextContainer
    {
        None = 0, Graph = 1, Id = 2, Index = 4, Language = 8, List = 16, Set = 32, Type = 64
    }

    internal readonly record struct ContextIriMapping(string? Iri, bool Prefix = false, bool Reverse = false,
        ContextContainer Container = ContextContainer.None, string? Type = null, string? Index = null,
        ContextTextOverride Language = default, ContextTextOverride Direction = default, string? Nest = null,
        bool Protected = false, ContextScope? Scope = null);

    internal readonly record struct ContextScope(System.Text.Json.JsonElement Context, Uri Base);

    internal readonly record struct ContextTextOverride(bool IsSpecified, string? Value);

    internal static string? ExpandContextIri(string? value, IReadOnlyDictionary<string, ContextIriMapping> terms,
        string? vocabulary, Uri? documentBase, bool useVocabulary, bool documentRelative,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + (value?.Length ?? 0));
        if (value is null || IsContextKeyword(value)) { return value; }
        if (value.Length > 1 && value[0] == '@' && IsKeywordLike(value.AsSpan(1), cancellationToken)) { return null; }

        if (terms.TryGetValue(value, out var term) &&
            (useVocabulary || term.Iri is not null && IsContextKeyword(term.Iri)))
        {
            return term.Iri;
        }

        var colon = value.IndexOf(':');
        if (colon > 0)
        {
            var suffix = value.AsSpan(colon + 1);
            if (colon == 1 && value[0] == '_' || suffix.StartsWith("//", StringComparison.Ordinal)) { return value; }
            budget.ChargeWork(colon);
            if (terms.TryGetValue(value[..colon], out var prefix) && prefix is { Prefix: true, Iri: { } iri })
            {
                budget.ChargeWork(1L + iri.Length + suffix.Length);
                return string.Concat(iri, suffix);
            }
            if (UriSyntax.IsInternationalizedReference(value, out var absolute) && absolute) { return value; }
        }

        if (useVocabulary && vocabulary is not null)
        {
            budget.ChargeWork(1L + vocabulary.Length + value.Length);
            return string.Concat(vocabulary, value);
        }

        if (documentRelative && documentBase is not null)
        {
            return ResolveRelativeContextIri(value, documentBase, budget, cancellationToken);
        }
        return value;
    }

    private static bool IsContextKeyword(string value) => value is
        "@base" or "@container" or "@context" or "@direction" or "@graph" or "@id" or "@import" or "@included" or
        "@index" or "@json" or "@language" or "@list" or "@nest" or "@none" or "@prefix" or "@propagate" or
        "@protected" or "@reverse" or "@set" or "@type" or "@value" or "@version" or "@vocab";

    private static bool IsKeywordLike(ReadOnlySpan<char> suffix, CancellationToken cancellationToken)
    {
        foreach (var character in suffix)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!char.IsAsciiLetter(character)) { return false; }
        }
        return true;
    }
}
