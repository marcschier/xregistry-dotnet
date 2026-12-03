// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One conjunctive filter; filters on the same source are disjunctive.</summary>
public sealed record WotProjectionSelectionFilter(string? AffordanceKind, IReadOnlyList<string> TypeIris);

/// <summary>An authored source's selection rules, before source acquisition or composition.</summary>
public sealed record WotProjectionSourceSelectionRule(WotProjectionSourceOccurrence Source,
    string Routing, bool SelectAll, string? NamePrefix, IReadOnlyList<WotProjectionSelectionFilter> Filters)
{
    /// <summary>Tests exact expanded class membership without inference or implicit whole-source selection.</summary>
    public bool Matches(string affordanceKind, IReadOnlySet<string> expandedTypes,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expandedTypes);
        if (affordanceKind is not ("property" or "action" or "event"))
        {
            throw new ArgumentException("Expected a property, action or event.", nameof(affordanceKind));
        }
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        readBudget.ChargeWork();
        if (SelectAll) { return true; }
        var typeSet = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var type in expandedTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + (type?.Length ?? 0));
            typeSet.Add(type);
        }
        foreach (var filter in Filters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (filter.AffordanceKind is not null && filter.AffordanceKind != affordanceKind) { continue; }
            var matches = true;
            foreach (var type in filter.TypeIris)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + (type?.Length ?? 0));
                if (!typeSet.Contains(type))
                {
                    matches = false;
                    break;
                }
            }
            if (matches) { return true; }
        }
        return false;
    }
}

public static partial class WotJsonLdBaseResolver
{
    /// <summary>Reads bounded bulk predicates and routing from a captured projection manifest.</summary>
    /// <remarks>
    /// Selection rules may be authored directly or under <c>@nest</c> on the same expanded source entry.
    /// Expanded type IRIs are exact membership constraints, not subclass queries. This validates the
    /// selection-rule grammar, not source requirements, selector annotations, the complete envelope,
    /// nested plans, routing security or a resolved ordinary document.
    /// </remarks>
    public static ValueTask<IReadOnlyList<WotProjectionSourceSelectionRule>> ReadProjectionSelectionRulesAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ReadStandaloneExpandedSelectionRulesAsync(document, documentUri, sourceKind, capturedContexts, budget ?? new(),
            cancellationToken);

    internal static ValueTask<IReadOnlyList<WotProjectionSourceSelectionRule>> ReadStandaloneExpandedSelectionRulesAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        var meanings = new Dictionary<string, WotProjectionSourceMembers>(StringComparer.Ordinal);
        var inventoryBytes = new AuthoredInventoryByteCount();
        var sources = DiscoverExpandedProjectionSources(document, documentUri, sourceKind, contexts, budget, meanings, token,
            inventoryBytes);
        return ReadExpandedProjectionSelectionRulesAsync(document, documentUri, contexts, sources, meanings, budget, token,
            inventoryBytes);
    }

    internal static async ValueTask<IReadOnlyList<WotProjectionSourceSelectionRule>> ReadExpandedProjectionSelectionRulesAsync(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        IReadOnlyList<WotProjectionSourceOccurrence> sources, Dictionary<string, WotProjectionSourceMembers> sourceMeanings,
        FederationReadBudget budget, CancellationToken token, AuthoredInventoryByteCount? inventoryBytes = null)
    {
        token.ThrowIfCancellationRequested();
        if (sources.Count == 0) { return []; }
        var root = ReadProjectionDocument(document, budget, token);
        Dictionary<string, JsonObject>? expandedNodes = null;
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var expandedMeanings = new Dictionary<(string Pointer, string Name), string?>();
        return await ReadProjectionSelectionGrammarAsync(sources, sourceMeanings, ReadMeaning, ReadTypes, budget, inventoryBytes, token)
            .ConfigureAwait(false);

        ValueTask<string?> ReadMeaning(string pointer, string name)
        {
            EnsureExpandedFilters();
            budget.ChargeWork(1L + pointer.Length + name.Length);
            return ValueTask.FromResult(expandedMeanings.GetValueOrDefault((pointer, name)));
        }

        IEnumerable<string> ReadTypes(string pointer)
        {
            EnsureExpandedFilters();
            var expanded = GetProjectionNodeWithResolvedTypes(expandedNodes!, unresolved, pointer, budget, token,
                InvalidProjectionPredicateType);
            return ExpandedProjectionTypeIris(expanded, budget, InvalidProjectionPredicateType, token);
        }

        void EnsureExpandedFilters()
        {
            if (expandedNodes is not null) { return; }
            var documentBase = JsonLdDocumentBase(document, documentUri, budget, token);
            var members = new List<ExpandedAuthoredMember>();
            expandedNodes = ExpandProjectionNodes(root, documentBase, contexts, budget, token, authoredMembers: members,
                unresolvedTypePointers: unresolved);
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + member.ObjectPointer.Length + member.Name.Length);
                expandedMeanings.TryAdd((member.ObjectPointer, member.Name), member.ExpandedIri);
            }
        }
    }

    private const string InvalidProjectionPredicateType = "A projection type predicate did not expand to an IRI.";

    private static bool IsProjectionSelectionRule(string? iri) => iri is ProjectionVocabulary + "routing" or
        ProjectionVocabulary + "namePrefix" or ProjectionVocabulary + "selectAll" or ProjectionVocabulary + "select";

    private static async ValueTask<System.Collections.ObjectModel.ReadOnlyCollection<WotProjectionSourceSelectionRule>>
        ReadProjectionSelectionGrammarAsync(
        IReadOnlyList<WotProjectionSourceOccurrence> sources,
        Dictionary<string, WotProjectionSourceMembers> sourceMeanings, Func<string, string, ValueTask<string?>> readMeaning,
        Func<string, IEnumerable<string>> readTypes, FederationReadBudget readBudget, AuthoredInventoryByteCount? inventoryBytes,
        CancellationToken cancellationToken)
    {
        var result = new List<WotProjectionSourceSelectionRule>();
        var retainedBytes = inventoryBytes?.RetainedBytes ?? 0;
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            var pointer = source.Reference.SourcePointer;
            readBudget.ChargeWork(1L + pointer.Length);
            var sourceMembers = sourceMeanings[pointer];
            var rules = new Dictionary<string, ExpandedAuthoredMember>(StringComparer.Ordinal);
            if (sourceMembers.SelectionRules is { } authoredRules)
            {
                foreach (var member in authoredRules)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var iri = member.ExpandedIri!;
                    readBudget.ChargeWork(1L + member.Name.Length + iri.Length);
                    if (member.Context.Terms.Mappings.TryGetValue(member.Name, out var term) && term.Reverse)
                    {
                        throw FederationJson.Invalid("A projection selection rule must be a forward property of its source entry.");
                    }
                    if (!rules.TryAdd(iri, member))
                    {
                        throw FederationJson.Invalid("A projection source has competing selection-rule aliases.");
                    }
                }
            }
            var routing = "source";
            if (rules.TryGetValue(ProjectionVocabulary + "routing", out var routingMember))
            {
                var route = routingMember.Value.ValueKind == JsonValueKind.String ? routingMember.Value.GetString() : null;
                if (route is not ("source" or "projection"))
                {
                    throw FederationJson.Invalid("Projection routing must be source or projection.");
                }
                routing = route;
                ReserveText(routing);
            }
            string? prefix = null;
            if (rules.TryGetValue(ProjectionVocabulary + "namePrefix", out var prefixMember))
            {
                if (prefixMember.Value.ValueKind != JsonValueKind.String)
                {
                    throw FederationJson.Invalid("A projection bulk namePrefix must be a string.");
                }
                prefix = prefixMember.Value.GetString();
                ReserveText(prefix!);
            }
            var selectAll = false;
            if (rules.TryGetValue(ProjectionVocabulary + "selectAll", out var allMember))
            {
                if (allMember.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw FederationJson.Invalid("Projection selectAll must be a boolean.");
                }
                selectAll = allMember.Value.GetBoolean();
            }
            var filters = new List<WotProjectionSelectionFilter>();
            if (rules.TryGetValue(ProjectionVocabulary + "select", out var selectMember))
            {
                if (selectMember.Value.ValueKind != JsonValueKind.Array)
                {
                    throw FederationJson.Invalid("Projection select must be an array of closed filter objects.");
                }
                var selectPointer = AppendPointer(selectMember.ObjectPointer, selectMember.Name, readBudget, cancellationToken);
                var index = 0;
                foreach (var filter in selectMember.Value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (filter.ValueKind != JsonValueKind.Object)
                    {
                        throw FederationJson.Invalid("A projection selection filter must be an object.");
                    }
                    var filterPointer = AppendPointer(selectPointer, index.ToString(CultureInfo.InvariantCulture),
                        readBudget, cancellationToken);
                    index++;
                    string? category = null;
                    var types = default(JsonElement);
                    foreach (var member in filter.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork();
                        var name = member.Name;
                        if (name == "@type")
                        {
                            SetType(member.Value);
                            continue;
                        }
                        if (name.StartsWith('@'))
                        {
                            throw FederationJson.Invalid("A projection filter admits only affordanceKind and @type.");
                        }
                        var iri = await readMeaning(filterPointer, name).ConfigureAwait(false);
                        if (iri == "@type")
                        {
                            SetType(member.Value);
                            continue;
                        }
                        var kind = member.Value.ValueKind == JsonValueKind.String ? member.Value.GetString() : null;
                        if (iri != ProjectionVocabulary + "affordanceKind" || category is not null ||
                            kind is not ("property" or "action" or "event"))
                        {
                            throw FederationJson.Invalid("A projection filter admits one bounded affordanceKind and @type.");
                        }
                        category = kind;
                        ReserveText(category);
                    }
                    IReadOnlyList<string> typeIris = Array.Empty<string>();
                    if (types.ValueKind != JsonValueKind.Undefined)
                    {
                        var scalar = types.ValueKind == JsonValueKind.String;
                        if (!scalar && types.ValueKind != JsonValueKind.Array)
                        {
                            throw FederationJson.Invalid("A projection type filter must be a string or an array of strings.");
                        }
                        if (!scalar)
                        {
                            foreach (var value in types.EnumerateArray())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork();
                                if (value.ValueKind != JsonValueKind.String)
                                {
                                    throw FederationJson.Invalid("A projection type filter must be a string or an array of strings.");
                                }
                            }
                        }
                        var names = new List<string>();
                        foreach (var type in readTypes(filterPointer))
                        {
                            ReserveText(type);
                            names.Add(type);
                        }
                        if (scalar ? names.Count != 1 : types.GetArrayLength() > 0 && names.Count == 0)
                        {
                            throw FederationJson.Invalid("A projection type predicate has no expanded IRI.");
                        }
                        typeIris = names.AsReadOnly();
                    }
                    filters.Add(new(category, typeIris));

                    void SetType(JsonElement value)
                    {
                        if (types.ValueKind != JsonValueKind.Undefined)
                        {
                            throw FederationJson.Invalid("A projection filter cannot repeat its type constraint.");
                        }
                        types = value;
                    }
                }
            }
            result.Add(new(source, routing, selectAll, prefix, filters.AsReadOnly()));

        }
        cancellationToken.ThrowIfCancellationRequested();
        if (inventoryBytes is not null) { inventoryBytes.RetainedBytes = retainedBytes; }
        return result.AsReadOnly();

        void ReserveText(string text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + text.Length);
            retainedBytes += Encoding.UTF8.GetByteCount(text);
            readBudget.CheckResultBytes(retainedBytes);
        }
    }

    internal static IReadOnlyDictionary<Uri, FederationDocument> SnapshotProjectionContexts(
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token) =>
        new System.Collections.ObjectModel.ReadOnlyDictionary<Uri, FederationDocument>(
            ContextSnapshot(CaptureContextDocuments(contexts, budget, token), budget, token));

    internal static void AddProjectionType(HashSet<string> types, string iri, FederationReadBudget budget)
    {
        budget.ChargeWork(iri.Length);
        types.Add(iri);
    }

    internal static ValueTask<HashSet<string>> ReadCandidateProjectionObjectTypesAsync(FederationDocument document,
        string pointer, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token) =>
        ValueTask.FromResult(ReadCandidateProjectionTypes(ReadCandidateProjectionObject(document, pointer, documentUri,
            contexts, budget, token), budget, token));

    private static JsonObject ReadCandidateProjectionObject(FederationDocument document, string pointer, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        var input = ReadProjectionDocument(document, budget, token);
        var documentBase = JsonLdDocumentBase(document, documentUri, budget, token);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        var nodes = ExpandProjectionNodes(input, documentBase, contexts, budget, token, authoredPointer: pointer,
            unresolvedTypePointers: unresolved);
        return GetProjectionNodeWithResolvedTypes(nodes, unresolved, pointer, budget, token);
    }

    internal static HashSet<string> ReadExpandedProjectionTypes(ExpandedProjectionIndex index, string pointer,
        FederationReadBudget budget, CancellationToken token) =>
        ReadCandidateProjectionTypes(GetProjectionNodeWithResolvedTypes(index.Nodes, index.UnresolvedTypePointers,
            pointer, budget, token), budget, token);

    private static JsonObject GetProjectionNodeWithResolvedTypes(Dictionary<string, JsonObject> nodes,
        HashSet<string> unresolvedTypePointers, string pointer, FederationReadBudget budget, CancellationToken token,
        string invalidMessage = "A projection type did not expand to an IRI.")
    {
        var node = GetExpandedProjectionNode(nodes, pointer, budget, token);
        budget.ChargeWork(1L + pointer.Length);
        if (unresolvedTypePointers.Contains(pointer))
        {
            throw FederationJson.Invalid(invalidMessage);
        }
        return node;
    }

    private static HashSet<string> ReadCandidateProjectionTypes(JsonObject node, FederationReadBudget budget, CancellationToken token)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var iri in ExpandedProjectionTypeIris(node, budget, "A projection type did not expand to an IRI.", token))
        {
            AddProjectionType(types, iri, budget);
        }
        return types;
    }

    private static IEnumerable<string> ExpandedProjectionTypeIris(JsonObject node, FederationReadBudget budget,
        string invalidMessage, CancellationToken token)
    {
        if (node["@type"] is not JsonArray types) { yield break; }
        foreach (var value in types)
        {
            token.ThrowIfCancellationRequested();
            if (value is not JsonValue scalar || !scalar.TryGetValue<string>(out var iri))
            {
                throw FederationJson.Invalid(invalidMessage);
            }
            budget.ChargeWork(1L + iri.Length);
            _ = FederationJson.AbsoluteUri(iri);
            yield return iri;
        }
    }

    internal static ValueTask<(HashSet<string> Types, HashSet<string>? Operations, bool HasDefaultOperation)>
        ReadCandidateAffordanceShapeAsync(FederationDocument document, string pointer, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        var expanded = ReadCandidateProjectionObject(document, pointer, documentUri, contexts, budget, token);
        return ValueTask.FromResult(ReadAffordanceShape(new(expanded), ReadCandidateProjectionTypes(expanded, budget, token),
            budget, token));
    }

    private static (HashSet<string> Types, HashSet<string>? Operations, bool HasDefaultOperation)
        ReadAffordanceShape(ProjectionProofObject expanded, HashSet<string> types, FederationReadBudget budget, CancellationToken token)
    {
        const string td = "https://www.w3.org/2019/wot/td#";
        const string operation = "https://www.w3.org/2019/wot/hypermedia#hasOperationType";
        const string target = "https://www.w3.org/2019/wot/hypermedia#hasTarget";
        var forms = expanded.Array(td + "hasForm");
        if (forms.Count <= 0) { return (types, null, false); }
        var operations = new HashSet<string>(StringComparer.Ordinal);
        var defaults = false;
        for (var index = 0; index < forms.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var form = forms[index];
            if (form.Count < 0) { return (types, null, false); }
            if (!form.Contains(operation))
            {
                var targets = form.Array(target);
                if (targets.Count != 1 || targets[0].Text("@id") is not { } href)
                {
                    return (types, null, false);
                }
                budget.ChargeWork(1L + href.Length);
                if (href.AsSpan().IndexOfAny('{', '}') >= 0 ||
                    href.Contains("%7B", StringComparison.OrdinalIgnoreCase) || href.Contains("%7D", StringComparison.OrdinalIgnoreCase) ||
                    !Uri.TryCreate(href, UriKind.Absolute, out _))
                {
                    return (types, null, false);
                }
                defaults = true;
                continue;
            }
            var declared = form.Array(operation);
            if (declared.Count <= 0) { return (types, null, false); }
            for (var op = 0; op < declared.Count; op++)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (declared[op].Text("@id") is not { } iri)
                {
                    return (types, null, false);
                }
                budget.ChargeWork(1L + iri.Length);
                if (iri is td + "readProperty" or td + "writeProperty" or td + "observeProperty" or td + "unobserveProperty" or
                    td + "invokeAction" or td + "queryAction" or td + "cancelAction" or td + "subscribeEvent" or td + "unsubscribeEvent")
                {
                    operations.Add(iri);
                }
            }
        }
        return (types, operations, defaults);
    }

    internal static HashSet<string> ReadAuthoredThingModelTypeMarkers(FederationDocument document,
        Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken token, bool allowMissing = false)
    {
        const string modelType = "https://www.w3.org/2019/wot/tm#ThingModel";
        const string missingType = "A Thing Model must declare its semantic root type before instance preparation.";
        const string missingMarker = "Partial Thing Description preparation requires an authored @type model marker.";
        const string scopedMarker = "A Thing Model type with a scoped JSON-LD context cannot be removed during partial Thing Description preparation.";
        {
            var input = ReadProjectionDocument(document, budget, token);
            var baseUri = JsonLdDocumentBase(document, documentUri, budget, token);
            var warned = false;
            var source = new CapturedContextSource(capturedContexts, budget, token, _ => warned = true);
            var nodes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            _ = ExpandContextNodes(input, baseUri, source, budget, token, authoredNodes: nodes, authoredPointer: "");
            if (warned) { throw FederationJson.Invalid("The projection document produced incomplete JSON-LD expansion."); }
            var authoredMarkers = new HashSet<string>(StringComparer.Ordinal);
            if (!nodes.TryGetValue("", out var expandedNode) ||
                !ExpandedProjectionTypeIris(expandedNode, budget, missingType, token).Contains(modelType, StringComparer.Ordinal))
            {
                if (allowMissing) { return authoredMarkers; }
                throw FederationJson.Invalid(missingType);
            }

            budget.ChargeWork(document.Length);
            var localContext = input.TryGetProperty("@context", out var local) ? local : default;
            var typeContext = new ActiveContext(baseUri);
            if (localContext.ValueKind != JsonValueKind.Undefined)
            {
                typeContext = typeContext.Apply(localContext, baseUri, source, budget, token);
            }
            if (input.TryGetProperty("@type", out var authored))
            {
                if (authored.ValueKind == JsonValueKind.Array)
                {
                    foreach (var value in authored.EnumerateArray()) { AddMarker(value); }
                }
                else { AddMarker(authored); }
            }
            if (authoredMarkers.Count == 0)
            {
                if (allowMissing) { return authoredMarkers; }
                throw FederationJson.Invalid(missingMarker);
            }
            if (ActivatesScope(localContext) || source.LoadedContexts.Any(ActivatesScope))
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation, scopedMarker);
            }
            return authoredMarkers;

            void AddMarker(JsonElement value)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw FederationJson.Invalid("A Thing Model @type must contain only strings.");
                }
                var name = value.GetString()!;
                if (ExpandContextIri(name, typeContext.Terms.Mappings, typeContext.Terms.Vocabulary, typeContext.Defaults.Base,
                    useVocabulary: true, documentRelative: true, budget, token) == modelType)
                {
                    budget.ChargeWork(1L + name.Length);
                    authoredMarkers.Add(name);
                }
            }

            bool ActivatesScope(JsonElement value)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray())
                    {
                        if (ActivatesScope(item)) { return true; }
                    }
                }
                else if (value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var term in value.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + term.Name.Length);
                        if (term.Value.ValueKind != JsonValueKind.Object) { continue; }
                        foreach (var member in term.Value.EnumerateObject())
                        {
                            token.ThrowIfCancellationRequested();
                            budget.ChargeWork();
                            if (member.NameEquals("@context"u8) &&
                                (authoredMarkers.Contains(term.Name) || term.NameEquals(modelType) || ActivatesScope(member.Value)))
                            {
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
        }
    }
}
