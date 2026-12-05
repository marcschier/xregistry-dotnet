// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    internal sealed class ContextTerms
    {
        private readonly Dictionary<string, ContextIriMapping> terms;

        internal ContextTerms() : this(null, new(StringComparer.Ordinal)) { }

        private ContextTerms(string? vocabulary, Dictionary<string, ContextIriMapping> terms)
        {
            Vocabulary = vocabulary;
            this.terms = terms;
        }

        internal string? Vocabulary { get; }
        internal IReadOnlyDictionary<string, ContextIriMapping> Mappings => terms;

        internal ContextTerms Apply(CapturedContextLayer layer, Uri? documentBase, FederationReadBudget budget,
            CancellationToken cancellationToken, bool overrideProtected = false, Action<string>? warning = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (layer.Definitions is not { } definitions)
            {
                if (!overrideProtected)
                {
                    foreach (var mapping in terms.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (mapping.Protected)
                        {
                            throw InvalidJsonLd("invalid context nullification", "A null JSON-LD context cannot clear protected terms.");
                        }
                    }
                }
                return new();
            }

            var defaultProtection = definitions.TryGetValue("@protected", out var protection) && ReadProtection(protection);

            var vocabulary = Vocabulary;
            if (definitions.TryGetValue("@vocab", out var vocabularyValue))
            {
                vocabulary = vocabularyValue.ValueKind switch
                {
                    JsonValueKind.Null => null,
                    JsonValueKind.String => ExpandContextIri(vocabularyValue.GetString(), terms, vocabulary, documentBase,
                        useVocabulary: true, documentRelative: true, budget, cancellationToken),
                    _ => throw InvalidJsonLd("invalid vocab mapping", "A JSON-LD @vocab must be a string or null.")
                };
                if (vocabularyValue.ValueKind != JsonValueKind.Null && !IsIri(vocabulary))
                {
                    throw InvalidJsonLd("invalid vocab mapping", "A JSON-LD @vocab must expand to an IRI or blank node identifier.");
                }
            }

            var mappings = new Dictionary<string, ContextIriMapping>(StringComparer.Ordinal);
            foreach (var (name, mapping) in terms)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                mappings.Add(name, mapping);
            }
            var states = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var (name, _) in definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                if (name is not ("@base" or "@direction" or "@import" or "@language" or "@propagate" or
                    "@protected" or "@version" or "@vocab"))
                {
                    Define(name, depth: 0);
                }
            }
            return new(vocabulary, mappings);

            void Define(string name, int depth)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                budget.CheckDepth(depth);
                if (depth > 256)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "JSON-LD term dependencies exceed 256 levels.");
                }
                if (states.TryGetValue(name, out var defined))
                {
                    if (!defined) { throw InvalidJsonLd("cyclic IRI mapping", "JSON-LD term definitions contain a dependency cycle."); }
                    return;
                }
                if (name.Length == 0) { throw InvalidJsonLd("invalid term definition", "A JSON-LD term must not be empty."); }
                if (IsUnknownKeyword(name))
                {
                    warning?.Invoke("A JSON-LD term uses a reserved keyword-like name.");
                    states.Add(name, true);
                    return;
                }
                states.Add(name, false);
                var previous = mappings.Remove(name, out var previousMapping) ? previousMapping : default;
                var authored = definitions[name];
                if (IsContextKeyword(name))
                {
                    if (name != "@type" || authored.ValueKind != JsonValueKind.Object)
                    {
                        throw InvalidJsonLd("keyword redefinition", "A JSON-LD keyword cannot be redefined.");
                    }
                    var entries = 0;
                    foreach (var entry in authored.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        entries++;
                        if (!entry.NameEquals("@protected"u8) &&
                            !(entry.NameEquals("@container"u8) && entry.Value.ValueKind == JsonValueKind.String &&
                                entry.Value.ValueEquals("@set"u8)))
                        {
                            throw InvalidJsonLd("keyword redefinition",
                                "A JSON-LD @type definition only allows @protected and an @set container.");
                        }
                    }
                    if (entries == 0)
                    {
                        throw InvalidJsonLd("keyword redefinition", "A JSON-LD @type definition cannot be empty.");
                    }
                }
                var simple = authored.ValueKind == JsonValueKind.String;
                var id = simple || authored.ValueKind == JsonValueKind.Null ? authored : default;
                JsonElement reverse = default;
                JsonElement container = default;
                JsonElement type = default;
                JsonElement index = default;
                JsonElement nest = default;
                JsonElement language = default;
                JsonElement direction = default;
                JsonElement scopedContext = default;
                bool? prefix = null;
                var isProtected = defaultProtection;
                if (authored.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in authored.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (property.NameEquals("@id"u8)) { id = property.Value; }
                        else if (property.NameEquals("@prefix"u8))
                        {
                            if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            {
                                throw InvalidJsonLd("invalid @prefix value", "A JSON-LD @prefix must be a boolean.");
                            }
                            prefix = property.Value.GetBoolean();
                        }
                        else if (property.NameEquals("@reverse"u8)) { reverse = property.Value; }
                        else if (property.NameEquals("@container"u8)) { container = property.Value; }
                        else if (property.NameEquals("@index"u8)) { index = property.Value; }
                        else if (property.NameEquals("@type"u8)) { type = property.Value; }
                        else if (property.NameEquals("@nest"u8)) { nest = property.Value; }
                        else if (property.NameEquals("@language"u8)) { language = property.Value; }
                        else if (property.NameEquals("@direction"u8)) { direction = property.Value; }
                        else if (property.NameEquals("@protected"u8)) { isProtected = ReadProtection(property.Value); }
                        else if (property.NameEquals("@context"u8)) { scopedContext = property.Value; }
                    }
                }
                else if (authored.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                {
                    throw InvalidJsonLd("invalid term definition", "A JSON-LD term definition must be a string, object, or null.");
                }

                string? typeMapping = null;
                if (type.ValueKind != JsonValueKind.Undefined)
                {
                    if (type.ValueKind != JsonValueKind.String)
                    {
                        throw InvalidJsonLd("invalid type mapping", "A JSON-LD term @type must be a string.");
                    }
                    typeMapping = Expand(type.GetString()!, resolveTerm: true);
                    if (typeMapping is not ("@id" or "@json" or "@none" or "@vocab") && !IsAbsoluteIri(typeMapping))
                    {
                        throw InvalidJsonLd("invalid type mapping", "A JSON-LD term @type must expand to an IRI or permitted keyword.");
                    }
                }

                if (reverse.ValueKind != JsonValueKind.Undefined)
                {
                    if (id.ValueKind != JsonValueKind.Undefined || nest.ValueKind != JsonValueKind.Undefined)
                    {
                        throw InvalidJsonLd("invalid reverse property", "A JSON-LD reverse term prohibits @id and @nest.");
                    }
                    if (reverse.ValueKind != JsonValueKind.String)
                    {
                        throw InvalidJsonLd("invalid IRI mapping", "A JSON-LD reverse term requires a string @reverse.");
                    }
                    var reverseValue = reverse.GetString()!;
                    if (IsUnknownKeyword(reverseValue))
                    {
                        warning?.Invoke("A JSON-LD @reverse mapping uses a reserved keyword-like value.");
                        states[name] = true;
                        return;
                    }
                    var reverseIri = Expand(reverseValue, resolveTerm: true);
                    if (!IsIri(reverseIri))
                    {
                        throw InvalidJsonLd("invalid IRI mapping", "A JSON-LD @reverse must expand to an IRI or blank node identifier.");
                    }
                    var reverseContainer = container.ValueKind switch
                    {
                        JsonValueKind.Undefined or JsonValueKind.Null => ContextContainer.None,
                        JsonValueKind.String when container.ValueEquals("@set"u8) => ContextContainer.Set,
                        JsonValueKind.String when container.ValueEquals("@index"u8) => ContextContainer.Index,
                        _ => throw InvalidJsonLd("invalid reverse property",
                            "A JSON-LD reverse term only supports @set, @index, or null as @container.")
                    };
                    Store(new(reverseIri, Reverse: true, Container: reverseContainer, Type: typeMapping,
                        Index: ReadIndex(reverseContainer)));
                    return;
                }

                var colon = name.IndexOf(':');
                var compound = colon >= 0 || name.Contains('/');
                var explicitIri = id.ValueKind == JsonValueKind.String ? id.GetString() : null;
                if (explicitIri is not null && IsUnknownKeyword(explicitIri))
                {
                    warning?.Invoke("A JSON-LD @id mapping uses a reserved keyword-like value.");
                    states[name] = true;
                    return;
                }
                if (id.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String or JsonValueKind.Null))
                {
                    throw InvalidJsonLd("invalid IRI mapping", "A JSON-LD term @id must be a string or null.");
                }
                var implicitMapping = id.ValueKind == JsonValueKind.Undefined ||
                    string.Equals(explicitIri, name, StringComparison.Ordinal);
                var iri = id.ValueKind == JsonValueKind.Null ? null :
                    implicitMapping ? Expand(name, resolveTerm: false, implicitTerm: true) : Expand(explicitIri!, resolveTerm: true);
                if (iri == "@context")
                {
                    throw InvalidJsonLd("invalid keyword alias", "A JSON-LD term cannot alias @context.");
                }
                if (id.ValueKind != JsonValueKind.Null && (iri is null ||
                    !IsContextKeyword(iri) && !IsIri(iri)))
                {
                    throw InvalidJsonLd("invalid IRI mapping",
                        "A JSON-LD term must map to an IRI, blank node identifier, or permitted keyword.");
                }
                if (!implicitMapping && iri is not null &&
                    (colon > 0 && colon < name.Length - 1 || name.Contains('/')) &&
                    !string.Equals(Expand(name, resolveTerm: false), iri, StringComparison.Ordinal))
                {
                    throw InvalidJsonLd("invalid IRI mapping", "A JSON-LD term written as an IRI must expand to its declared mapping.");
                }
                if (prefix == true && (compound || iri is null || IsContextKeyword(iri)))
                {
                    throw InvalidJsonLd("invalid term definition", "A JSON-LD @prefix requires a simple term with a non-keyword IRI mapping.");
                }
                var containers = ReadContainer(container, budget, cancellationToken);
                if ((containers & ContextContainer.Type) != 0)
                {
                    typeMapping ??= "@id";
                    if (typeMapping is not ("@id" or "@vocab"))
                    {
                        throw InvalidJsonLd("invalid type mapping", "A JSON-LD @type container requires an @id or @vocab type mapping.");
                    }
                }
                var indexMapping = ReadIndex(containers);
                var languageMapping = default(ContextTextOverride);
                var directionMapping = default(ContextTextOverride);
                if (type.ValueKind == JsonValueKind.Undefined)
                {
                    languageMapping = ReadTextOverride(language, "@language", budget, cancellationToken);
                    if (languageMapping.Value is { } tag && !WotLanguageTag.IsWellFormed(tag))
                    {
                        throw FederationJson.Invalid("A captured JSON-LD term @language is not a well-formed language tag.");
                    }
                    directionMapping = ReadTextOverride(direction, "@direction", budget, cancellationToken);
                    if (directionMapping.Value is not (null or "ltr" or "rtl"))
                    {
                        throw FederationJson.Invalid("A JSON-LD term @direction must be ltr, rtl, or null.");
                    }
                }
                string? nestMapping = null;
                if (nest.ValueKind != JsonValueKind.Undefined)
                {
                    if (nest.ValueKind != JsonValueKind.String)
                    {
                        throw InvalidJsonLd("invalid @nest value", "A JSON-LD term @nest must be a string.");
                    }
                    nestMapping = nest.GetString()!;
                    budget.ChargeWork(1L + nestMapping.Length);
                    if (nestMapping.StartsWith('@') && nestMapping != "@nest")
                    {
                        throw InvalidJsonLd("invalid @nest value", "A JSON-LD term @nest cannot be a reserved keyword other than @nest.");
                    }
                }
                ContextScope? scope = scopedContext.ValueKind switch
                {
                    JsonValueKind.Undefined => null,
                    JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object or JsonValueKind.String =>
                        new(scopedContext, layer.Base),
                    _ => throw InvalidJsonLd("invalid scoped context", "A JSON-LD term has an invalid scoped @context.")
                };
                Store(new(iri, prefix ?? (!compound && simple && iri is not null &&
                    (iri.StartsWith("_:", StringComparison.Ordinal) || ":/?#[]@".Contains(iri[^1]))),
                    Container: containers, Type: typeMapping, Index: indexMapping, Language: languageMapping,
                    Direction: directionMapping, Nest: nestMapping, Scope: scope));

                string? ReadIndex(ContextContainer containers)
                {
                    if (index.ValueKind == JsonValueKind.Undefined) { return null; }
                    if ((containers & ContextContainer.Index) == 0 || index.ValueKind != JsonValueKind.String)
                    {
                        throw InvalidJsonLd("invalid term definition", "A JSON-LD custom @index requires an @index container and a string.");
                    }
                    var indexTerm = index.GetString()!;
                    if (!IsAbsoluteIri(Expand(indexTerm, resolveTerm: true)))
                    {
                        throw InvalidJsonLd("invalid term definition", "A JSON-LD custom @index must expand to an IRI.");
                    }
                    return indexTerm;
                }

                void Store(ContextIriMapping mapping)
                {
                    if (previous.Protected && !overrideProtected)
                    {
                        budget.ChargeWork(1L + (previous.Iri?.Length ?? 0) + (previous.Type?.Length ?? 0) +
                            (previous.Index?.Length ?? 0) + (previous.Language.Value?.Length ?? 0) +
                            (previous.Direction.Value?.Length ?? 0) + (previous.Nest?.Length ?? 0));
                        if ((previous with { Protected = false, Scope = null }) != (mapping with { Scope = null }) ||
                            !EqualScopes(previous.Scope, mapping.Scope))
                        {
                            throw InvalidJsonLd("protected term redefinition", "A protected JSON-LD term cannot be redefined.");
                        }
                        mapping = previous;
                        isProtected = previous.Protected;
                    }
                    mappings.Add(name, mapping with { Protected = isProtected });
                    states[name] = true;
                }

                bool EqualScopes(ContextScope? left, ContextScope? right)
                {
                    if (left is not { } l) { return right is null; }
                    if (right is not { } r) { return false; }
                    budget.ChargeWork(1L + l.Base.OriginalString.Length + r.Base.OriginalString.Length);
                    return string.Equals(l.Base.AbsoluteUri, r.Base.AbsoluteUri, StringComparison.Ordinal) &&
                        FederationJson.EqualBounded(l.Context, r.Context, budget, cancellationToken);
                }

                string? Expand(string value, bool resolveTerm, bool implicitTerm = false)
                {
                    budget.ChargeWork(1L + value.Length);
                    if (resolveTerm && !IsContextKeyword(value) && definitions.ContainsKey(value))
                    {
                        Define(value, depth + 1);
                    }
                    var separator = value.IndexOf(':');
                    if (separator > 0 && !(separator == 1 && value[0] == '_') &&
                        !value.AsSpan(separator + 1).StartsWith("//", StringComparison.Ordinal))
                    {
                        budget.ChargeWork(separator);
                        var prefixName = value[..separator];
                        if (!IsContextKeyword(prefixName) && definitions.ContainsKey(prefixName))
                        {
                            Define(prefixName, depth + 1);
                        }
                        if (implicitTerm && mappings.TryGetValue(prefixName, out var prefixMapping)
                            && prefixMapping.Iri is { } stem)
                        {
                            budget.ChargeWork(1L + stem.Length + value.Length - separator - 1);
                            return string.Concat(stem, value.AsSpan(separator + 1));
                        }
                    }
                    return ExpandContextIri(value, mappings, vocabulary, documentBase,
                        useVocabulary: true, documentRelative: false, budget, cancellationToken);
                }
            }

            bool IsIri(string? value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + (value?.Length ?? 0));
                return value is not null && (value.StartsWith("_:", StringComparison.Ordinal) || IsAbsoluteIri(value));
            }

            bool IsAbsoluteIri(string? value)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + (value?.Length ?? 0));
                return value is not null && UriSyntax.IsInternationalizedReference(value, out var absolute) && absolute;
            }

            bool IsUnknownKeyword(string value)
            {
                budget.ChargeWork(1L + value.Length);
                return value.Length > 1 && value[0] == '@' && !IsContextKeyword(value) &&
                    IsKeywordLike(value.AsSpan(1), cancellationToken);
            }

            static ContextContainer ReadContainer(JsonElement value, FederationReadBudget budget,
                CancellationToken cancellationToken)
            {
                if (value.ValueKind == JsonValueKind.Undefined) { return ContextContainer.None; }
                if (value.ValueKind == JsonValueKind.String) { return ReadEntry(value); }
                if (value.ValueKind != JsonValueKind.Array)
                {
                    throw InvalidJsonLd("invalid container mapping", "A JSON-LD @container must be a string or an array.");
                }

                var result = ContextContainer.None;
                foreach (var item in value.EnumerateArray())
                {
                    var entry = ReadEntry(item);
                    if ((result & entry) != 0)
                    {
                        throw InvalidJsonLd("invalid container mapping", "A JSON-LD @container repeats an entry.");
                    }
                    result |= entry;
                }

                var withoutSet = result & ~ContextContainer.Set;
                if (result == ContextContainer.Set || result == ContextContainer.List ||
                    withoutSet is ContextContainer.Graph or ContextContainer.Id or ContextContainer.Index or
                        ContextContainer.Language or ContextContainer.Type or
                        (ContextContainer.Graph | ContextContainer.Id) or (ContextContainer.Graph | ContextContainer.Index))
                {
                    return result;
                }
                throw InvalidJsonLd("invalid container mapping", "A JSON-LD @container contains an invalid combination.");

                ContextContainer ReadEntry(JsonElement entry)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        if (entry.ValueEquals("@graph"u8)) { return ContextContainer.Graph; }
                        if (entry.ValueEquals("@id"u8)) { return ContextContainer.Id; }
                        if (entry.ValueEquals("@index"u8)) { return ContextContainer.Index; }
                        if (entry.ValueEquals("@language"u8)) { return ContextContainer.Language; }
                        if (entry.ValueEquals("@list"u8)) { return ContextContainer.List; }
                        if (entry.ValueEquals("@set"u8)) { return ContextContainer.Set; }
                        if (entry.ValueEquals("@type"u8)) { return ContextContainer.Type; }
                    }
                    throw InvalidJsonLd("invalid container mapping", "A JSON-LD @container entry must be a supported keyword.");
                }
            }
        }

        private static ContextTextOverride ReadTextOverride(JsonElement value, string keyword, FederationReadBudget budget,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.ValueKind == JsonValueKind.Undefined) { return default; }
            if (value.ValueKind == JsonValueKind.Null) { return new(true, null); }
            if (value.ValueKind != JsonValueKind.String)
            {
                throw InvalidJsonLd(keyword == "@language" ? "invalid language mapping" : "invalid base direction",
                    $"A JSON-LD term {keyword} must be a string or null.");
            }
            var text = value.GetString()!;
            budget.ChargeWork(1L + text.Length);
            return new(true, text);
        }

        private static bool ReadProtection(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw InvalidJsonLd("invalid @protected value", "A JSON-LD @protected must be a boolean.")
        };
    }
}
