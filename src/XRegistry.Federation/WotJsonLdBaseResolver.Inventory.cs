// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One external dependency and its captured identity, before exact-Version selection.</summary>
public sealed record WotCapturedDependencyOccurrence(WotAuthoredReferenceOccurrence Reference,
    WotCapturedResourceIdentity Target);

/// <summary>A source-derived inventory, not complete projection admission or verified publication closure.</summary>
public sealed class WotCapturedReferenceInventory
{
    internal WotCapturedReferenceInventory(List<WotCapturedDependencyOccurrence> dependencies,
        IReadOnlyList<WotProjectionSelectorOccurrence> selectors, List<WotCapturedDependencyOccurrence> descriptions,
        IReadOnlyList<WotAuthoredReferenceOccurrence> ordinaryReferences,
        IReadOnlyList<WotProjectionSourceOccurrence> projectionSources,
        IReadOnlyList<WotAuthoredReferenceOccurrence> links,
        Dictionary<string, WotProjectionSourceMembers> projectionMeanings, IReadOnlySet<(string SourcePointer, string Name)> floorMembers,
        IReadOnlyList<(string SourcePointer, string Name)> modelOptionalMembers, WotCapturedJsonLdReaders readers,
        Dictionary<(string Pointer, string Name), string>? expandedRequirementMeanings = null,
        Dictionary<string, List<WotNestedLinkRequirement>>? nestedLinkRequirements = null)
    {
        Dependencies = dependencies.AsReadOnly();
        ProjectionSelectors = selectors;
        SchemaDescriptions = descriptions.AsReadOnly();
        OrdinaryReferences = ordinaryReferences;
        ProjectionSources = projectionSources;
        Links = links;
        ProjectionMemberMeanings = projectionMeanings;
        FloorMembers = floorMembers;
        ModelOptionalMembers = modelOptionalMembers;
        Readers = readers;
        ExpandedRequirementMeanings = expandedRequirementMeanings;
        NestedLinkRequirements = nestedLinkRequirements;
    }

    internal IReadOnlyList<WotAuthoredReferenceOccurrence> OrdinaryReferences { get; }
    internal IReadOnlyList<WotProjectionSourceOccurrence> ProjectionSources { get; }
    internal IReadOnlyList<WotAuthoredReferenceOccurrence> Links { get; }
    internal IReadOnlySet<(string SourcePointer, string Name)> FloorMembers { get; }
    internal IReadOnlyList<(string SourcePointer, string Name)> ModelOptionalMembers { get; }
    internal WotCapturedJsonLdReaders Readers { get; }
    internal Dictionary<(string Pointer, string Name), string>? ExpandedRequirementMeanings { get; }
    internal Dictionary<string, List<WotNestedLinkRequirement>>? NestedLinkRequirements { get; }
    internal Dictionary<string, WotProjectionSourceMembers> ProjectionMemberMeanings { get; }

    /// <summary>Gets external canonical dependencies, excluding local references and ordinary Schema targets.</summary>
    public IReadOnlyList<WotCapturedDependencyOccurrence> Dependencies { get; }
    /// <summary>Gets selectors that reuse their manifest source's eventual binding.</summary>
    public IReadOnlyList<WotProjectionSelectorOccurrence> ProjectionSelectors { get; }
    /// <summary>Gets captured Schema describedby links excluded from WoT closure dependencies.</summary>
    public IReadOnlyList<WotCapturedDependencyOccurrence> SchemaDescriptions { get; }
}

internal sealed record WotCapturedJsonLdReaders(
    Func<FederationDocument, string, string, Uri, IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget,
        CancellationToken, ValueTask<string?>> ReadMember,
    Func<FederationDocument, string, Uri, IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget,
        CancellationToken, ValueTask<HashSet<string>>> ReadTypes,
    Func<FederationDocument, string, Uri, IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget,
        CancellationToken, ValueTask<(HashSet<string> Types, HashSet<string>? Operations, bool HasDefaultOperation)>> ReadFormShape,
    Func<FederationDocument, Uri, IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget,
        CancellationToken, Dictionary<(string Pointer, string Name), string>>? IndexMembers = null);

internal sealed record WotProjectionSourceMembers(Dictionary<string, string?> Direct,
    List<WotNestedLinkRequirement>? NestedRequirements,
    List<WotJsonLdBaseResolver.ExpandedAuthoredMember>? SelectionRules);

public static partial class WotJsonLdBaseResolver
{
    internal sealed class AuthoredInventoryByteCount
    {
        internal long RetainedBytes { get; set; }
    }

    private static string? ReadDiscoveredMemberMeaning(Dictionary<string, string?> meanings, string name,
        FederationReadBudget budget)
    {
        budget.ChargeWork(1L + name.Length);
        return meanings[name];
    }

    /// <summary>Combines authored discovery and captured target classification without consulting closure bindings.</summary>
    /// <remarks>
    /// Rejects competing external dependency members at one authored object pointer after local and Schema
    /// exclusions. Projection selectors reuse source-entry dependencies rather than creating duplicate bindings.
    /// Captured Schema describedby links are excluded; source requirements, pins, annotations, cycles,
    /// exact-Version selection and closure completeness remain unverified.
    /// </remarks>
    public static ValueTask<WotCapturedReferenceInventory> DiscoverCapturedReferenceInventoryAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        DiscoverExpandedReferenceInventoryAsync(document, documentUri, sourceKind, capturedContexts, capturedIdentities,
            budget ?? new(), cancellationToken);

    internal static async ValueTask<WotCapturedReferenceInventory> DiscoverExpandedReferenceInventoryAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        FederationReadBudget budget, CancellationToken token)
    {
        var contexts = PrepareInventoryContexts(document, documentUri, sourceKind, capturedContexts, capturedIdentities, budget, token);
        var floors = new HashSet<(string SourcePointer, string Name)>();
        var optional = new List<(string SourcePointer, string Name)>();
        var links = new List<WotAuthoredReferenceOccurrence>();
        var nestedLinkRequirements = new Dictionary<string, List<WotNestedLinkRequirement>>(StringComparer.Ordinal);
        var expandedMeanings = new Dictionary<(string Pointer, string Name), string?>();
        var requirementOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var inventoryBytes = new AuthoredInventoryByteCount();
        var references = DiscoverExpandedReferences(document, documentUri, contexts, budget, token, floors,
            sourceKind == WotReferenceTargetKind.ThingModel ? optional : null, expandedMeanings,
            links: (sourceKind, links), nestedLinkRequirements: nestedLinkRequirements, inventoryBytes: inventoryBytes,
            requirementOwners: requirementOwners);
        if (sourceKind == WotReferenceTargetKind.ThingDescription)
        {
            _ = CheckTypeLinks(links, budget, token);
        }
        var meanings = new Dictionary<string, WotProjectionSourceMembers>(StringComparer.Ordinal);
        var sources = DiscoverExpandedProjectionSources(document, documentUri, sourceKind, contexts, budget, meanings, token, inventoryBytes);
        var selectors = await AssociateExpandedProjectionSelectorsAsync(document, sources, references, expandedMeanings, budget, token, inventoryBytes)
            .ConfigureAwait(false);
        CheckRequirementPlacement(expandedMeanings, requirementOwners, references, links, sources, budget, token);
        return ClassifyInventory(sourceKind, capturedIdentities, references, links.AsReadOnly(), sources, selectors,
            meanings, floors, optional,
            new(static (document, pointer, name, uri, contexts, work, cancellation) =>
                    ValueTask.FromResult(ReadExpandedProjectionMemberIri(document, pointer, name, uri, contexts, work, cancellation)),
                ReadCandidateProjectionObjectTypesAsync, ReadCandidateAffordanceShapeAsync,
                static (document, uri, contexts, work, cancellation) =>
                    ReadExpandedProjectionMeanings(document, uri, contexts, work, cancellation)),
            expandedMeanings, nestedLinkRequirements, inventoryBytes.RetainedBytes, budget, token);
    }

    private static void CheckRequirementPlacement(Dictionary<(string Pointer, string Name), string?> expandedMeanings,
        Dictionary<string, string> requirementOwners, IReadOnlyList<WotAuthoredReferenceOccurrence> references,
        IReadOnlyList<WotAuthoredReferenceOccurrence> links, IReadOnlyList<WotProjectionSourceOccurrence> sources,
        FederationReadBudget budget, CancellationToken token)
    {
        HashSet<string>? locations = null;
        foreach (var ((pointer, _), iri) in expandedMeanings)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!IsMinimumVersionIri(iri) && iri != CompatibilityLineIri) { continue; }
            var owner = requirementOwners.GetValueOrDefault(pointer, pointer);
            if (owner.Length == 0 && iri == CompatibilityLineIri) { continue; }
            if (locations is null)
            {
                locations = new(StringComparer.Ordinal);
                foreach (var occurrence in references.Concat(links).Concat(sources.Select(static item => item.Reference)))
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + occurrence.SourcePointer.Length);
                    locations.Add(occurrence.SourcePointer);
                }
            }
            budget.ChargeWork(1L + pointer.Length + owner.Length);
            if (!locations.Contains(owner) && !locations.Contains(pointer))
            {
                throw new RegistryException(new(iri == CompatibilityLineIri ? "invalid-line" : "invalid-floor", pointer,
                    "A target requirement must belong to a reference occurrence."));
            }
        }
    }

    private static Dictionary<Uri, FederationDocument> PrepareInventoryContexts(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        if (!Enum.IsDefined(sourceKind)) { throw new ArgumentOutOfRangeException(nameof(sourceKind)); }
        cancellationToken.ThrowIfCancellationRequested();
        return ContextSnapshot(CaptureContextDocuments(capturedContexts, budget, cancellationToken), budget, cancellationToken);
    }

    private static WotCapturedReferenceInventory ClassifyInventory(WotReferenceTargetKind sourceKind,
        WotCapturedUriIdentityIndex capturedIdentities, IReadOnlyList<WotAuthoredReferenceOccurrence> references,
        IReadOnlyList<WotAuthoredReferenceOccurrence> links, IReadOnlyList<WotProjectionSourceOccurrence> sources,
        IReadOnlyList<WotProjectionSelectorOccurrence> selectors, Dictionary<string, WotProjectionSourceMembers> projectionMeanings,
        HashSet<(string SourcePointer, string Name)> floorMembers,
        List<(string SourcePointer, string Name)> modelOptionalMembers,
        WotCapturedJsonLdReaders readers,
        Dictionary<(string Pointer, string Name), string?>? expandedMeanings,
        Dictionary<string, List<WotNestedLinkRequirement>> nestedLinkRequirements,
        long retainedBytes, FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        var selectorKeys = new HashSet<(string Pointer, string Property)>();
        foreach (var selector in selectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            selectorKeys.Add((selector.Reference.SourcePointer, selector.Reference.PropertyName));
        }
        var pointers = new HashSet<string>(StringComparer.Ordinal);
        var dependencies = new List<WotCapturedDependencyOccurrence>();
        var descriptions = new List<WotCapturedDependencyOccurrence>();

        void Add(WotAuthoredReferenceOccurrence reference, WotCapturedResourceIdentity? target)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (target is null) { return; }
            if (!pointers.Add(reference.SourcePointer))
            {
                throw FederationJson.Invalid("One authored object contains competing external dependency occurrences.");
            }
            dependencies.Add(new(reference, target));
        }

        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (selectorKeys.Contains((reference.SourcePointer, reference.PropertyName))) { continue; }
            var target = capturedIdentities.ClassifyOrdinaryReference(reference, readBudget, cancellationToken);
            if (target?.ResourceKind == "schema") { continue; }
            Add(reference, target);
        }
        foreach (var reference in links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (reference.Operator == "describedby")
            {
                var schema = capturedIdentities.ClassifySchemaDescription(reference, readBudget, cancellationToken);
                if (schema is not null) { descriptions.Add(new(reference, schema)); }
                continue;
            }
            Add(reference, capturedIdentities.ClassifyDependencyLink(reference, sourceKind, readBudget, cancellationToken));
        }
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            Add(source.Reference, capturedIdentities.ClassifyProjectionSource(source, readBudget, cancellationToken));
        }
        Dictionary<(string Pointer, string Name), string>? requirementMeanings = null;
        if (expandedMeanings is not null)
        {
            requirementMeanings = new();
            foreach (var (member, iri) in expandedMeanings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (iri is not null && (IsMinimumVersionIri(iri) || iri == CompatibilityLineIri))
                {
                    readBudget.ChargeWork(1L + member.Pointer.Length + member.Name.Length);
                    retainedBytes += Encoding.UTF8.GetByteCount(iri);
                    if (!floorMembers.Contains(member))
                    {
                        retainedBytes += (long)Encoding.UTF8.GetByteCount(member.Pointer) +
                            Encoding.UTF8.GetByteCount(member.Name);
                    }
                    readBudget.CheckResultBytes(retainedBytes);
                    requirementMeanings.Add(member, iri);
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(dependencies, selectors, descriptions, references, sources, links, projectionMeanings, floorMembers,
            modelOptionalMembers.AsReadOnly(), readers, requirementMeanings, nestedLinkRequirements);
    }
}
