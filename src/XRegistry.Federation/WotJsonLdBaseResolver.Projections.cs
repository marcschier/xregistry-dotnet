// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One ordered projection source entry, before target selection or requirement validation.</summary>
public sealed record WotProjectionSourceOccurrence(WotAuthoredReferenceOccurrence Reference,
    string SourceName, WotReferenceTargetKind TargetKind);

/// <summary>An authored selector associated with its manifest entry, before target-affordance validation.</summary>
public sealed record WotProjectionSelectorOccurrence(WotAuthoredReferenceOccurrence Reference,
    WotProjectionSourceOccurrence Source, string TargetPointer);

/// <summary>Validated immutable facts about a marked projection-plan envelope.</summary>
public sealed record WotProjectionPlanEnvelope(WotReferenceTargetKind Kind, string ScenarioIri);

/// <summary>A permitted selector annotation retained with its authored key and value.</summary>
public sealed record WotProjectionSelectorAnnotation(string MemberName, string Iri, JsonElement Value)
{
    internal IReadOnlyList<string> ExpandedTypes { get; init; } = [];

    /// <summary>The plan's prefix namespace for a vendor annotation, or null for a standard annotation.</summary>
    public string? VendorPrefixIri { get; init; }
}

public static partial class WotJsonLdBaseResolver
{
    /// <summary>The selected experimental projection vocabulary; earlier placeholder IRIs are not aliases.</summary>
    public const string ProjectionVocabulary =
        "https://raw.githubusercontent.com/marcschier/wot-thing-description/main/proposals/wot-projections/context.experimental-v1.jsonld#";

    /// <summary>Validates the marked envelope's absolute identity, scenario and single ordinary root kind.</summary>
    /// <remarks>Identity and scenario members under <c>@nest</c> count only when they belong to the expanded root.</remarks>
    public static ValueTask<WotProjectionPlanEnvelope> ReadProjectionPlanEnvelopeAsync(
        FederationDocument document, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ReadExpandedPlanEnvelope(document, documentUri, capturedContexts, new(), budget ?? new(),
            cancellationToken));

    internal static WotProjectionPlanEnvelope ReadExpandedPlanEnvelope(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        Dictionary<(string Pointer, string Name), string?> meanings, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        ReadExpandedPlanEnvelope(document, documentUri, contexts, meanings, budget, cancellationToken, out _);

    private static WotProjectionPlanEnvelope ReadExpandedPlanEnvelope(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        Dictionary<(string Pointer, string Name), string?> meanings, FederationReadBudget budget,
        CancellationToken cancellationToken, out ExpandedAuthoredMember? manifest)
    {
        const string scenarioTerm = ProjectionVocabulary + "scenario";
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(contexts);
        var root = ReadProjectionDocument(document, budget, cancellationToken);
        var documentBase = JsonLdDocumentBase(document, documentUri, budget, cancellationToken);
        var warned = false;
        var source = new CapturedContextSource(contexts, budget, cancellationToken, _ => warned = true);
        var members = new List<ExpandedAuthoredMember>();
        var nodes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        _ = ExpandContextNodes(root, documentBase, source, budget, cancellationToken, authoredMembers: members,
            authoredNodes: nodes, unresolvedTypePointers: unresolved);
        if (warned) { throw FederationJson.Invalid("The projection document produced incomplete JSON-LD expansion."); }

        JsonElement id = default;
        JsonElement scenario = default;
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.NodePointer.Length != 0) { continue; }
            budget.ChargeWork(1L + member.ObjectPointer.Length + member.Name.Length);
            if (!member.Name.StartsWith('@') || member.ExpandedIri == "@type")
            {
                meanings.TryAdd((member.ObjectPointer, member.Name), member.ExpandedIri);
            }
            if (member.ExpandedIri == "@id") { SetAbsolute(ref id, member.Value); }
            else if (member.ExpandedIri == scenarioTerm) { SetAbsolute(ref scenario, member.Value); }
        }
        if (id.ValueKind != JsonValueKind.String)
        {
            throw FederationJson.Invalid("A projection root must have an absolute id.");
        }
        if (scenario.ValueKind != JsonValueKind.String)
        {
            throw FederationJson.Invalid("A projection root must have exactly one IRI-valued scenario.");
        }
        var authoredScenario = scenario.GetString()!;
        ValidateAbsolute(id.GetString()!);
        ValidateAbsolute(authoredScenario);

        var expanded = GetProjectionNodeWithResolvedTypes(nodes, unresolved, "", budget, cancellationToken);
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (expanded["@type"] is JsonArray typeValues)
        {
            foreach (var item in typeValues)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (item is JsonValue scalar && scalar.TryGetValue<string>(out var type))
                {
                    AddProjectionType(types, type, budget);
                }
            }
        }
        var kind = ReadProjectionEnvelopeKind(types);
        manifest = FindProjectionSourceManifest(members, budget, cancellationToken);
        foreach (var type in types) { ValidateAbsolute(type); }
        if (expanded["@id"] is not JsonValue identifier ||
            !identifier.TryGetValue<string>(out var expandedId))
        {
            throw FederationJson.Invalid("A projection root must have an absolute id.");
        }
        ValidateAbsolute(expandedId);
        if (expanded[scenarioTerm] is not JsonArray { Count: 1 } values ||
            values[0] is not JsonObject value ||
            value["@id"] is not JsonValue scalarScenario ||
            !scalarScenario.TryGetValue<string>(out var expandedScenario))
        {
            throw FederationJson.Invalid("A projection root must have exactly one IRI-valued scenario.");
        }
        ValidateAbsolute(expandedScenario);
        if (expandedScenario != authoredScenario)
        {
            throw FederationJson.Invalid("A projection scenario must retain its authored absolute IRI.");
        }
        return new(kind, expandedScenario);

        void ValidateAbsolute(string text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + text.Length);
            _ = FederationJson.AbsoluteUri(text);
        }

        static void SetAbsolute(ref JsonElement field, JsonElement value)
        {
            if (field.ValueKind != JsonValueKind.Undefined)
            {
                throw FederationJson.Invalid("A projection root cannot declare competing identifier or scenario members.");
            }
            field = value;
        }
    }

    /// <summary>Reads permitted annotations and checks that forms and security follow projection routing.</summary>
    public static ValueTask<IReadOnlyList<WotProjectionSelectorAnnotation>> ReadProjectionSelectorAnnotationsAsync(
        FederationDocument document, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotProjectionSelectorOccurrence selector, string routing,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(ReadProjectionSelectorAnnotations(document, documentUri, capturedContexts, selector, routing,
            null, budget ?? new(), cancellationToken));

    internal static IReadOnlyList<WotProjectionSelectorAnnotation> ReadProjectionSelectorAnnotations(
        FederationDocument document, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotProjectionSelectorOccurrence selector, string routing,
        Dictionary<(string Pointer, string Name), string?>? discoveredMeanings, FederationReadBudget readBudget,
        CancellationToken cancellationToken, AuthoredInventoryByteCount? inventoryBytes = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(selector);
        if (routing is not ("source" or "projection"))
        {
            throw new ArgumentOutOfRangeException(nameof(routing));
        }

        var authoredRoot = ReadProjectionDocument(document, readBudget, cancellationToken);
        var pointer = selector.Reference.SourcePointer;
        var occurrence = AuthoredObjectAtPointer(authoredRoot, pointer, readBudget, cancellationToken);
        Dictionary<string, JsonObject>? expandedNodes = null;
        var unresolvedTypePointers = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, ActiveContext>? activeContexts = null;
        var annotations = new List<WotProjectionSelectorAnnotation>();
        var meanings = new HashSet<string>(StringComparer.Ordinal);
        var forms = 0;
        var security = 0;
        var retainedBytes = inventoryBytes?.RetainedBytes ?? 0;
        foreach (var member in occurrence.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (member.Name == selector.Reference.PropertyName) { continue; }
            string? vendorPrefixIri = null;
            IReadOnlyList<string> expandedTypes = [];
            var name = member.Name;
            var iri = name == "@type" ? "@type" :
                name.StartsWith('@')
                    ? throw FederationJson.Invalid("A projection selector cannot contain other JSON-LD keywords.")
                    : discoveredMeanings is null
                        ? ReadExpandedProjectionMemberIri(document, pointer, name, documentUri, capturedContexts,
                            readBudget, cancellationToken)
                        : ReadDiscoveredMemberMeaning(discoveredMeanings, pointer, name, readBudget);
            if (iri is null || !meanings.Add(iri))
            {
                throw FederationJson.Invalid("A projection selector annotation must have one unique expanded meaning.");
            }

            if (iri == "@type")
            {
                if (member.Value.ValueKind != JsonValueKind.String &&
                    (member.Value.ValueKind != JsonValueKind.Array || member.Value.GetArrayLength() == 0))
                {
                    throw FederationJson.Invalid("A projection selector @type annotation must be an IRI string or nonempty array of strings.");
                }
                if (member.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var type in member.Value.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork();
                        if (type.ValueKind != JsonValueKind.String)
                        {
                            throw FederationJson.Invalid("A projection selector @type annotation must be an IRI string or nonempty array of strings.");
                        }
                    }
                }
                EnsureExpansion();
                var node = GetProjectionNodeWithResolvedTypes(expandedNodes!, unresolvedTypePointers, pointer,
                    readBudget, cancellationToken);
                var typesInContext = ReadCandidateProjectionTypes(node, readBudget, cancellationToken);
                if (typesInContext.Count == 0)
                {
                    throw FederationJson.Invalid("A projection selector @type annotation must expand to at least one IRI.");
                }
                foreach (var type in typesInContext)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + type.Length);
                    var kindPath = type switch
                    {
                        "https://www.w3.org/2019/wot/td#PropertyAffordance" => "/properties/",
                        "https://www.w3.org/2019/wot/td#ActionAffordance" => "/actions/",
                        "https://www.w3.org/2019/wot/td#EventAffordance" => "/events/",
                        _ => null
                    };
                    if (kindPath is not null && !selector.TargetPointer.StartsWith(kindPath, StringComparison.Ordinal))
                    {
                        throw FederationJson.Invalid("A projection selector @type annotation cannot change the affordance kind.");
                    }
                }
                expandedTypes = Array.AsReadOnly(typesInContext.ToArray());
            }
            else if (IsProjectionStandardAnnotation(iri))
            {
                if (iri == "https://www.w3.org/2019/wot/td#hasForm") { forms++; }
                if (iri == "https://www.w3.org/2019/wot/td#hasSecurityConfiguration") { security++; }
            }
            else if (IsProjectionVendorAnnotation(name, iri))
            {
                var prefix = name[..name.IndexOf(':')];
                EnsureExpansion();
                vendorPrefixIri = ReadExpandedProjectionPrefixBinding(activeContexts!, pointer, prefix, readBudget, cancellationToken);
                if (vendorPrefixIri is null)
                {
                    throw FederationJson.Invalid("A projection vendor annotation requires a bound compact-IRI prefix.");
                }
                _ = FederationJson.AbsoluteUri(iri);
            }
            else
            {
                throw FederationJson.Invalid("A projection selector cannot override a standardized TD, TM or projection member.");
            }

            readBudget.ChargeWork(1L + name.Length + iri.Length);
            retainedBytes += (long)Encoding.UTF8.GetByteCount(name) +
                (vendorPrefixIri is null ? 0 : Encoding.UTF8.GetByteCount(vendorPrefixIri));
            ReserveAuthoredValueBytes(ref retainedBytes, iri, member.Value, readBudget);
            foreach (var type in expandedTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                retainedBytes += Encoding.UTF8.GetByteCount(type);
                readBudget.CheckResultBytes(retainedBytes);
            }
            annotations.Add(new(name, iri, member.Value)
            {
                VendorPrefixIri = vendorPrefixIri,
                ExpandedTypes = expandedTypes
            });
        }

        if (forms > 1 || security > 1 ||
            routing == "source" && (forms != 0 || security != 0) ||
            routing == "projection" && (forms != 1 || security != 1))
        {
            throw FederationJson.Invalid(routing == "source"
                ? "Source-routed projection selectors cannot override forms or security."
                : "Projection-routed selectors must provide exactly one forms and security annotation.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (inventoryBytes is not null) { inventoryBytes.RetainedBytes = retainedBytes; }
        return annotations.AsReadOnly();

        void EnsureExpansion()
        {
            if (expandedNodes is not null) { return; }
            activeContexts = new(StringComparer.Ordinal);
            var documentBase = JsonLdDocumentBase(document, documentUri, readBudget, cancellationToken);
            expandedNodes = ExpandProjectionNodes(authoredRoot, documentBase, capturedContexts, readBudget, cancellationToken,
                authoredContexts: activeContexts, unresolvedTypePointers: unresolvedTypePointers);
        }
    }

    internal static Dictionary<string, ActiveContext> ReadExpandedProjectionContexts(FederationDocument document, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        var input = ReadProjectionDocument(document, budget, token);
        var documentBase = JsonLdDocumentBase(document, documentUri, budget, token);
        var activeContexts = new Dictionary<string, ActiveContext>(StringComparer.Ordinal);
        _ = ExpandProjectionNodes(input, documentBase, contexts, budget, token, authoredContexts: activeContexts);
        return activeContexts;
    }

    internal static string? ReadExpandedProjectionPrefixBinding(Dictionary<string, ActiveContext> contexts, string pointer,
        string prefix, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + pointer.Length + prefix.Length);
        if (!contexts.TryGetValue(pointer, out var context))
        {
            throw FederationJson.Invalid("A projection definition does not identify a complete expanded node.");
        }
        if (!context.Terms.Mappings.TryGetValue(prefix, out var term) || term is not { Prefix: true, Iri: { } iri })
        {
            return null;
        }
        budget.ChargeWork(iri.Length);
        _ = FederationJson.AbsoluteUri(iri);
        return iri;
    }

    private static bool IsProjectionStandardAnnotation(string iri) =>
        IsWotPresentationAnnotation(iri) ||
        iri is "https://www.w3.org/2019/wot/td#hasForm" or "https://www.w3.org/2019/wot/td#hasSecurityConfiguration";

    internal static bool IsWotPresentationAnnotation(string iri) =>
        iri is "https://www.w3.org/2019/wot/td#title" or
            "https://www.w3.org/2019/wot/td#titles" or
            "https://www.w3.org/2019/wot/td#titleInLanguage" or
            "https://www.w3.org/2019/wot/td#description" or
            "https://www.w3.org/2019/wot/td#descriptions" or
            "https://www.w3.org/2019/wot/td#descriptionInLanguage";

    private static bool IsProjectionVendorAnnotation(string memberName, string iri)
    {
        var separator = memberName.IndexOf(':');
        return separator > 0 && separator < memberName.Length - 1 &&
            !iri.StartsWith("https://www.w3.org/2019/wot/td#", StringComparison.Ordinal) &&
            !iri.StartsWith("https://www.w3.org/2019/wot/tm#", StringComparison.Ordinal) &&
            !iri.StartsWith(ProjectionVocabulary, StringComparison.Ordinal);
    }

    /// <summary>Discovers ordered source entries only when the root has the selected expanded projection marker.</summary>
    /// <remarks>
    /// Reads each source name, href, and media type from the expanded entry, including members authored under <c>@nest</c>.
    /// The media type must name a TD or TM and cannot repeat parameters or omit their values.
    /// This validates root-kind and manifest shape, not complete projection admission, target metadata,
    /// version requirements, digest pins or affordance selection. It never acquires source documents.
    /// </remarks>
    public static ValueTask<IReadOnlyList<WotProjectionSourceOccurrence>> DiscoverProjectionSourceReferencesAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(DiscoverExpandedProjectionSources(document, documentUri, sourceKind, capturedContexts,
            budget ?? new(), null, cancellationToken));

    internal static IReadOnlyList<WotProjectionSourceOccurrence> DiscoverExpandedProjectionSources(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget,
        Dictionary<string, WotProjectionSourceMembers>? sourceMeanings, CancellationToken token,
        AuthoredInventoryByteCount? inventoryBytes = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(contexts);
        if (!Enum.IsDefined(sourceKind)) { throw new ArgumentOutOfRangeException(nameof(sourceKind)); }
        var root = ReadProjectionDocument(document, budget, token);
        var documentBase = ReferenceBase(document, root, sourceKind, ref documentUri, budget, token);
        var warned = false;
        var contextSource = new CapturedContextSource(contexts, budget, token, _ => warned = true);
        var authored = new List<ExpandedAuthoredMember>();
        var nodes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        _ = ExpandContextNodes(root, documentBase, contextSource, budget, token, authoredMembers: authored, authoredNodes: nodes,
            unresolvedTypePointers: unresolved, skipOpaqueWoTPayloads: true);
        if (warned) { throw FederationJson.Invalid("The projection document produced incomplete JSON-LD expansion."); }
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (nodes.TryGetValue("", out var expanded) && expanded["@type"] is JsonArray values)
        {
            foreach (var value in values)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var iri))
                {
                    AddProjectionType(types, iri, budget);
                }
            }
        }
        if (!types.Contains(ProjectionVocabulary + "projection")) { return Array.Empty<WotProjectionSourceOccurrence>(); }
        if (unresolved.Contains(""))
        {
            throw FederationJson.Invalid("A projection root type did not expand to an IRI.");
        }
        foreach (var type in types)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + type.Length);
            _ = FederationJson.AbsoluteUri(type);
        }
        CheckProjectionSourceRootKind(types, sourceKind);

        if (FindProjectionSourceManifest(authored, budget, token) is not { } projects ||
            projects.Value.ValueKind != JsonValueKind.Array ||
            projects.Value.GetArrayLength() == 0)
        {
            throw FederationJson.Invalid("A projection requires a nonempty authored source manifest array.");
        }
        var pointer = AppendPointer(projects.ObjectPointer, projects.Name, budget, token);
        var members = sourceMeanings is null ? null : new Dictionary<(string Pointer, string Name), ExpandedAuthoredMember>();
        var sourceIdentityMembers = new Dictionary<(string Pointer, string Field), ExpandedAuthoredMember?>();
        var nestedRequirements = sourceMeanings is null ? null :
            new Dictionary<string, List<WotNestedLinkRequirement>>(StringComparer.Ordinal);
        var selectionRules = sourceMeanings is null ? null :
            new Dictionary<string, List<ExpandedAuthoredMember>>(StringComparer.Ordinal);
        var occurrenceBytes = inventoryBytes?.RetainedBytes ?? 0;
        foreach (var member in authored)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(2L + member.NodePointer.Length + pointer.Length);
            if (!IsEntryPointer(member.NodePointer)) { continue; }
            budget.ChargeWork(1L + member.ObjectPointer.Length + member.Name.Length);
            if (member.ObjectPointer == member.NodePointer) { members?.Add((member.ObjectPointer, member.Name), member); }
            if (member.Name is "href" or "type") { IndexIdentityMember(member, member.Name); }
            if (member.ExpandedIri == ProjectionVocabulary + "sourceName") { IndexIdentityMember(member, "sourceName"); }
            if (nestedRequirements is not null && member.ExpandedIri is { } iri)
            {
                var rule = IsProjectionSelectionRule(iri);
                if (!rule && (member.ObjectPointer == member.NodePointer ||
                    !IsMinimumVersionIri(iri) && iri is not (CompatibilityLineIri or ProjectionVocabulary + "sourceDigest")))
                {
                    continue;
                }
                if (rule)
                {
                    occurrenceBytes += (long)Encoding.UTF8.GetByteCount(member.ObjectPointer) +
                        Encoding.UTF8.GetByteCount(member.Name);
                    ReserveAuthoredValueBytes(ref occurrenceBytes, iri, member.Value, budget);
                    if (!selectionRules!.TryGetValue(member.NodePointer, out var fields))
                    {
                        selectionRules.Add(member.NodePointer, fields = []);
                    }
                    fields.Add(member);
                }
                else
                {
                    ReserveAuthoredValueBytes(ref occurrenceBytes, iri, member.Value, budget);
                    if (!nestedRequirements.TryGetValue(member.NodePointer, out var fields))
                    {
                        nestedRequirements.Add(member.NodePointer, fields = []);
                    }
                    fields.Add(new(iri, member.Value));
                }
            }
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        var uris = new HashSet<string>(StringComparer.Ordinal);
        var occurrences = new List<WotProjectionSourceOccurrence>();
        const string operation = ProjectionVocabulary + "projects";
        var index = 0;
        foreach (var entry in projects.Value.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(12);
            if (entry.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A projection source manifest must contain source objects.");
            }
            var entryPointer = AppendPointer(pointer, index.ToString(CultureInfo.InvariantCulture), budget, token);
            index++;
            var sourceName = IdentityMember(entryPointer, "sourceName")?.Value ?? default;
            var alias = sourceName.ValueKind == JsonValueKind.String ? sourceName.GetString() : null;
            budget.ChargeWork(1L + (alias?.Length ?? 0));
            if (string.IsNullOrEmpty(alias) || !names.Add(alias))
            {
                throw FederationJson.Invalid("Projection source names must be nonempty and unique.");
            }
            if (IdentityMember(entryPointer, "href") is not { Value.ValueKind: JsonValueKind.String } hrefMember)
            {
                throw FederationJson.Invalid("A projection source must have an authored href string.");
            }
            var mediaType = IdentityMember(entryPointer, "type")?.Value ?? default;
            var media = mediaType.ValueKind == JsonValueKind.String ? mediaType.GetString() : null;
            budget.ChargeWork(1L + (media?.Length ?? 0));
            var kind = ReadProjectionSourceMediaKind(media);
            var href = hrefMember.Value.GetString()!;
            var target = ResolveExpandedReference(hrefMember, href, documentUri, contextSource, budget, token);
            budget.ChargeWork(1L + target.DocumentUri.AbsoluteUri.Length);
            if (target.Fragment is not null || !uris.Add(target.DocumentUri.AbsoluteUri))
            {
                throw FederationJson.Invalid("Projection source URIs must be fragment-free and unique.");
            }
            budget.ChargeWork();
            occurrenceBytes += Encoding.UTF8.GetByteCount(alias);
            var nestedHref = hrefMember.ObjectPointer == entryPointer ? null : hrefMember.ObjectPointer;
            ReserveOccurrenceBytes(ref occurrenceBytes, entryPointer, "href", operation, href, target, budget, nestedHref);
            if (sourceMeanings is not null)
            {
                budget.ChargeWork(1L + entryPointer.Length);
                var meanings = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var property in entry.EnumerateObject())
                {
                    var name = property.Name;
                    if (name.StartsWith('@')) { continue; }
                    var iri = Meaning(entryPointer, name);
                    budget.ChargeWork(1L + name.Length);
                    occurrenceBytes += (long)Encoding.UTF8.GetByteCount(name) + (iri is null ? 0 : Encoding.UTF8.GetByteCount(iri));
                    budget.CheckResultBytes(occurrenceBytes);
                    meanings.Add(name, iri);
                }
                sourceMeanings.Add(entryPointer, new(meanings, nestedRequirements!.GetValueOrDefault(entryPointer),
                    selectionRules!.GetValueOrDefault(entryPointer)));
            }
            occurrences.Add(new(new(entryPointer, "href", operation, href, target) { NestedMemberObjectPointer = nestedHref },
                alias, kind));
        }
        token.ThrowIfCancellationRequested();
        if (inventoryBytes is not null) { inventoryBytes.RetainedBytes = occurrenceBytes; }
        return occurrences.AsReadOnly();

        bool IsEntryPointer(string location) =>
            location.Length > pointer.Length && location[pointer.Length] == '/' &&
            location.StartsWith(pointer, StringComparison.Ordinal) && location.AsSpan(pointer.Length + 1).IndexOf('/') < 0;

        void IndexIdentityMember(ExpandedAuthoredMember member, string field)
        {
            budget.ChargeWork(1L + member.NodePointer.Length + pointer.Length);
            var key = (member.NodePointer, field);
            if (!sourceIdentityMembers.TryAdd(key, member))
            {
                sourceIdentityMembers[key] = null;
            }
        }

        ExpandedAuthoredMember? IdentityMember(string location, string field)
        {
            budget.ChargeWork(1L + location.Length + field.Length);
            if (!sourceIdentityMembers.TryGetValue((location, field), out var member)) { return null; }
            return member ?? throw FederationJson.Invalid($"A projection source has competing {field} members.");
        }

        string? Meaning(string location, string name)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + location.Length + name.Length);
            return members!.TryGetValue((location, name), out var member) &&
                member.ExpandedIri is { } iri && (iri.IndexOf(':') > 0 || IsContextKeyword(iri)) ? iri : null;
        }
    }

    private static ExpandedAuthoredMember? FindProjectionSourceManifest(List<ExpandedAuthoredMember> members,
        FederationReadBudget budget, CancellationToken token)
    {
        ExpandedAuthoredMember? manifest = null;
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.NodePointer.Length != 0) { continue; }
            if (member.ExpandedIri == ProjectionVocabulary + "projectionKind")
            {
                throw FederationJson.Invalid("A projection root cannot declare a separate projectionKind.");
            }
            if (member.ExpandedIri != ProjectionVocabulary + "projects") { continue; }
            budget.ChargeWork(1L + member.Name.Length);
            if (member.Context.Terms.Mappings.TryGetValue(member.Name, out var term) && term.Reverse)
            {
                throw FederationJson.Invalid("A projection source manifest must be a forward property of the root.");
            }
            if (manifest is not null)
            {
                throw FederationJson.Invalid("A projection root cannot declare competing source manifest members.");
            }
            manifest = member;
        }
        return manifest;
    }

    private static void CheckProjectionSourceRootKind(HashSet<string> types, WotReferenceTargetKind sourceKind)
    {
        var thing = types.Contains("https://www.w3.org/2019/wot/td#Thing");
        var model = types.Contains("https://www.w3.org/2019/wot/tm#ThingModel");
        if (thing == model || thing != (sourceKind == WotReferenceTargetKind.ThingDescription))
        {
            throw FederationJson.Invalid("A projection root must declare exactly its captured TD or TM kind.");
        }
    }

    private static WotReferenceTargetKind ReadProjectionSourceMediaKind(string? mediaType)
    {
        if (FederationJson.TryParseConcreteMediaType(mediaType, out var parsed))
        {
            if (string.Equals(parsed.MediaType, "application/td+json", StringComparison.OrdinalIgnoreCase))
            {
                return WotReferenceTargetKind.ThingDescription;
            }
            if (string.Equals(parsed.MediaType, "application/tm+json", StringComparison.OrdinalIgnoreCase))
            {
                return WotReferenceTargetKind.ThingModel;
            }
        }
        throw FederationJson.Invalid("A projection source must declare its expected TD or TM media type.");
    }

    private static WotReferenceTargetKind ReadProjectionEnvelopeKind(HashSet<string> types)
    {
        if (!types.Contains(ProjectionVocabulary + "projection"))
        {
            throw FederationJson.Invalid("The root is not marked as a projection plan.");
        }
        var thing = types.Contains("https://www.w3.org/2019/wot/td#Thing");
        var model = types.Contains("https://www.w3.org/2019/wot/tm#ThingModel");
        if (thing == model)
        {
            throw FederationJson.Invalid("A projection root must declare exactly one ordinary TD or TM kind.");
        }
        return thing ? WotReferenceTargetKind.ThingDescription : WotReferenceTargetKind.ThingModel;
    }

    /// <summary>Associates explicit affordance selectors with their declared source entries without acquiring targets.</summary>
    /// <remarks>
    /// Only authored tm:ref members of root affordance-map entries can be selectors.
    /// Each result uses its source entry's eventual binding rather than creating another dependency.
    /// Actual target kind, affordance existence, annotations, source requirements and composition remain unverified.
    /// </remarks>
    public static ValueTask<IReadOnlyList<WotProjectionSelectorOccurrence>> DiscoverProjectionSelectorReferencesAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        DiscoverExpandedProjectionSelectorsAsync(document, documentUri, sourceKind, capturedContexts, budget ?? new(),
            cancellationToken);

    internal static async ValueTask<IReadOnlyList<WotProjectionSelectorOccurrence>> DiscoverExpandedProjectionSelectorsAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        var sources = DiscoverExpandedProjectionSources(document, documentUri, sourceKind, contexts, budget, null, token);
        if (sources.Count == 0) { return []; }
        var meanings = new Dictionary<(string Pointer, string Name), string?>();
        var references = DiscoverExpandedReferences(document, documentUri, contexts, budget, token, meanings: meanings);
        return await AssociateExpandedProjectionSelectorsAsync(document, sources, references, meanings, budget, token)
            .ConfigureAwait(false);
    }

    internal static async ValueTask<IReadOnlyList<WotProjectionSelectorOccurrence>> AssociateExpandedProjectionSelectorsAsync(
        FederationDocument document, IReadOnlyList<WotProjectionSourceOccurrence> sources,
        IReadOnlyList<WotAuthoredReferenceOccurrence> references, Dictionary<(string Pointer, string Name), string?> meanings,
        FederationReadBudget budget, CancellationToken token, AuthoredInventoryByteCount? inventoryBytes = null)
    {
        if (sources.Count == 0) { return []; }
        var root = ReadProjectionDocument(document, budget, token);
        return await AssociateProjectionSelectorsCoreAsync(root, sources, references,
            (pointer, name) => ValueTask.FromResult(ReadDiscoveredMemberMeaning(meanings, pointer, name, budget)),
            budget, inventoryBytes, token).ConfigureAwait(false);
    }

    private static async ValueTask<System.Collections.ObjectModel.ReadOnlyCollection<WotProjectionSelectorOccurrence>>
        AssociateProjectionSelectorsCoreAsync(JsonElement root, IReadOnlyList<WotProjectionSourceOccurrence> sources,
        IReadOnlyList<WotAuthoredReferenceOccurrence> references, Func<string, string, ValueTask<string?>> readMeaning,
        FederationReadBudget readBudget, AuthoredInventoryByteCount? inventoryBytes, CancellationToken cancellationToken)
    {
        var byUri = sources.ToDictionary(source => source.Reference.Target.DocumentUri.AbsoluteUri,
            StringComparer.Ordinal);
        var categories = new Dictionary<string, string?>(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var selectors = new List<WotProjectionSelectorOccurrence>();
        var occurrenceBytes = inventoryBytes?.RetainedBytes ?? 0;
        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (reference.Operator != "tm:ref" || reference.Target.Fragment is null) { continue; }
            readBudget.ChargeWork(reference.SourcePointer.Length);
            var authoredPath = reference.SourcePointer.Split('/');
            if (authoredPath.Length != 3) { continue; }
            var member = DecodePointerToken(authoredPath[1], cancellationToken);
            if (!categories.TryGetValue(member, out var category))
            {
                var iri = await readMeaning("", member).ConfigureAwait(false);
                category = iri switch
                {
                    "https://www.w3.org/2019/wot/td#hasPropertyAffordance" => "properties",
                    "https://www.w3.org/2019/wot/td#hasActionAffordance" => "actions",
                    "https://www.w3.org/2019/wot/td#hasEventAffordance" => "events",
                    _ => null
                };
                categories.Add(member, category);
            }
            if (category is null) { continue; }
            string pointer;
            try
            {
                pointer = WotRegistryResolver.DecodeFragment(reference.Target.Fragment, readBudget,
                    cancellationToken, requirePointer: false);
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
            if (pointer.Length == 0 || pointer[0] != '/') { continue; }
            readBudget.ChargeWork(pointer.Length);
            readBudget.CheckDepth(FederationJson.CountPointerDepth(pointer, cancellationToken));
            var targetPath = pointer[1..].Split('/');
            if (targetPath.Length != 2) { continue; }
            var targetCategory = DecodePointerToken(targetPath[0], cancellationToken);
            if (targetCategory is not ("properties" or "actions" or "events")) { continue; }
            _ = DecodePointerToken(targetPath[1], cancellationToken);
            if (targetCategory != category)
            {
                throw FederationJson.Invalid("A projection selector must target its own affordance category.");
            }
            if (!byUri.TryGetValue(reference.Target.DocumentUri.AbsoluteUri, out var source))
            {
                throw FederationJson.Invalid("A projection selector must identify a declared source document.");
            }
            if (!selected.Add(reference.SourcePointer))
            {
                throw FederationJson.Invalid("One authored affordance cannot contain competing projection selectors.");
            }
            var authored = AuthoredObjectAtPointer(root, reference.SourcePointer, readBudget, cancellationToken);
            await CheckRequirementPlacementAsync(authored, reference.SourcePointer, reference.SourcePointer).ConfigureAwait(false);
            occurrenceBytes += Encoding.UTF8.GetByteCount(pointer);
            if (inventoryBytes is null)
            {
                ReserveOccurrenceBytes(ref occurrenceBytes, reference.SourcePointer, reference.PropertyName,
                    reference.Operator, reference.Href, reference.Target, readBudget, reference.NestedMemberObjectPointer);
            }
            else
            {
                // The captured inventory already counted the ordinary reference this selector reuses.
                readBudget.CheckResultBytes(occurrenceBytes);
            }
            selectors.Add(new(reference, source, pointer));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (inventoryBytes is not null) { inventoryBytes.RetainedBytes = occurrenceBytes; }
        return selectors.AsReadOnly();

        async ValueTask CheckRequirementPlacementAsync(JsonElement authored, string authoredPointer, string selectorPointer)
        {
            foreach (var memberValue in authored.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var name = memberValue.Name;
                var meaning = name.StartsWith('@') ? name : await readMeaning(authoredPointer, name).ConfigureAwait(false);
                if (IsMinimumVersionIri(meaning))
                {
                    throw new RegistryException(new("invalid-floor", selectorPointer,
                        "A projection source floor belongs on its manifest entry, not an affordance selector."));
                }
                if (meaning == CompatibilityLineIri)
                {
                    throw new RegistryException(new("invalid-line", selectorPointer,
                        "A projection source line belongs on its manifest entry, not an affordance selector."));
                }
                if (meaning == ProjectionVocabulary + "sourceDigest")
                {
                    throw FederationJson.Invalid("A projection source digest belongs on its manifest entry, not an affordance selector.");
                }
                if (meaning != "@nest") { continue; }
                var nestedPointer = AppendPointer(authoredPointer, name, readBudget, cancellationToken);
                if (memberValue.Value.ValueKind == JsonValueKind.Object)
                {
                    await CheckRequirementPlacementAsync(memberValue.Value, nestedPointer, selectorPointer).ConfigureAwait(false);
                }
                else if (memberValue.Value.ValueKind == JsonValueKind.Array)
                {
                    var index = 0;
                    foreach (var item in memberValue.Value.EnumerateArray())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(12);
                        var itemPointer = AppendPointer(nestedPointer, (index++).ToString(CultureInfo.InvariantCulture),
                            readBudget, cancellationToken);
                        await CheckRequirementPlacementAsync(item, itemPointer, selectorPointer).ConfigureAwait(false);
                    }
                }
            }
        }
    }
}
