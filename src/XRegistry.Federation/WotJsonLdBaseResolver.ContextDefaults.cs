// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    internal readonly record struct ContextDefaults(Uri OriginalBase, Uri? Base, string? Language, string? Direction)
    {
        internal ContextDefaults(Uri originalBase) : this(originalBase, originalBase, null, null) { }

        internal ContextDefaults Apply(CapturedContextLayer layer, FederationReadBudget budget,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (layer.Definitions is not { } definitions)
            {
                return new(OriginalBase);
            }

            budget.ChargeWork(3);
            var result = this;
            if (!layer.IsRemote && definitions.TryGetValue("@base", out var baseValue))
            {
                var reference = ReadNullableString(baseValue, "@base", budget, cancellationToken);
                result = result with { Base = ResolveBase(reference, budget, cancellationToken) };
            }
            if (definitions.TryGetValue("@language", out var languageValue))
            {
                var language = ReadNullableString(languageValue, "@language", budget, cancellationToken);
                if (language is not null && !WotLanguageTag.IsWellFormed(language))
                {
                    throw FederationJson.Invalid("A captured JSON-LD @language is not a well-formed language tag.");
                }
                result = result with { Language = language };
            }
            if (definitions.TryGetValue("@direction", out var directionValue))
            {
                var direction = ReadNullableString(directionValue, "@direction", budget, cancellationToken);
                if (direction is not (null or "ltr" or "rtl"))
                {
                    throw InvalidJsonLd("invalid base direction", "A captured JSON-LD @direction must be ltr, rtl, or null.");
                }
                result = result with { Direction = direction };
            }
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        private Uri? ResolveBase(string? reference, FederationReadBudget budget, CancellationToken cancellationToken)
        {
            if (reference is null) { return null; }
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + reference.Length);
            if (UriSyntax.IsInternationalizedReference(reference, out var absolute) && absolute)
            {
                return RequireSupportedJsonLdUri(FederationJson.AbsoluteUri(reference));
            }
            if (Base is null)
            {
                throw InvalidJsonLd("invalid base IRI", "A relative JSON-LD @base requires an active base IRI.");
            }
            return FederationJson.AbsoluteUri(ResolveRelativeContextIri(reference, Base, budget, cancellationToken));
        }

        private static string? ReadNullableString(JsonElement value, string keyword, FederationReadBudget budget,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.ValueKind == JsonValueKind.Null) { return null; }
            if (value.ValueKind != JsonValueKind.String)
            {
                var diagnostic = keyword switch
                {
                    "@base" => "invalid base IRI",
                    "@language" => "invalid default language",
                    _ => "invalid base direction"
                };
                throw InvalidJsonLd(diagnostic, $"A captured JSON-LD {keyword} must be a string or null.");
            }
            var text = value.GetString()!;
            budget.ChargeWork(1L + text.Length);
            return text;
        }
    }
}
