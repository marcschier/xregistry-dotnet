// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

internal readonly record struct WotNestedLinkRequirement(string Iri, JsonElement Value);

public static partial class WotJsonLdBaseResolver
{
    private const string HasLinkIri = "https://www.w3.org/2019/wot/td#hasLink";
    private const string RelationTypeIri = "https://www.w3.org/2019/wot/hypermedia#hasRelationType";
    private const string LinkTargetIri = "https://www.w3.org/2019/wot/hypermedia#hasTarget";

    /// <summary>Discovers reference links using captured member meanings and literal relation values.</summary>
    /// <remarks>
    /// The caller supplies the source kind established by its captured model. Only TDs contribute type links.
    /// Results also include describedby candidates for subsequent Schema exclusion; describedby does not
    /// authorize a closure binding. This method does not classify targets or apply reference floors.
    /// </remarks>
    public static ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>> DiscoverLinkReferencesAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(DiscoverExpandedLinkReferences(document, documentUri, sourceKind, capturedContexts,
            budget ?? new(), cancellationToken));

    internal static IReadOnlyList<WotAuthoredReferenceOccurrence> DiscoverExpandedLinkReferences(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token,
        Dictionary<(string Pointer, string Name), string?>? meanings = null,
        Dictionary<string, List<WotNestedLinkRequirement>>? nestedLinkRequirements = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(contexts);
        if (!Enum.IsDefined(sourceKind)) { throw new ArgumentOutOfRangeException(nameof(sourceKind)); }

        var occurrences = new List<WotAuthoredReferenceOccurrence>();
        _ = DiscoverExpandedReferences(document, documentUri, contexts, budget, token, meanings: meanings,
            links: (sourceKind, occurrences), includeOrdinary: false, nestedLinkRequirements: nestedLinkRequirements);
        return occurrences.AsReadOnly();
    }

    private static bool IsReferenceRelation(string relation, WotReferenceTargetKind sourceKind) =>
        relation is "tm:extends" or "tm:submodel" or "td:extends" or "td:subthing" or "describedby" ||
        relation == "type" && sourceKind == WotReferenceTargetKind.ThingDescription;

    private static void AddExpandedLinkOccurrences(ExpandedAuthoredMember collection,
        Dictionary<string, List<ExpandedAuthoredMember>> members, WotReferenceTargetKind sourceKind,
        List<WotAuthoredReferenceOccurrence> occurrences, Dictionary<string, List<WotNestedLinkRequirement>>? nestedLinkRequirements,
        Uri documentUri, CapturedContextSource source,
        FederationReadBudget budget, CancellationToken cancellationToken, ref long occurrenceBytes)
    {
        if (collection.Value.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("A WoT links member must contain an authored array.");
        }
        var collectionPointer = AppendPointer(collection.ObjectPointer, collection.Name, budget, cancellationToken);
        var index = 0;
        foreach (var link in collection.Value.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(12);
            if (link.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A WoT links array must contain link objects.");
            }
            var linkPointer = AppendPointer(collectionPointer, index.ToString(CultureInfo.InvariantCulture),
                budget, cancellationToken);
            index++;
            if (!members.TryGetValue(linkPointer, out var fields)) { continue; }
            var relations = 0;
            var targets = 0;
            string? selected = null;
            ExpandedAuthoredMember? target = null;
            foreach (var member in fields)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + linkPointer.Length + member.Name.Length);
                if (member.ExpandedIri == RelationTypeIri)
                {
                    if (member.Value.ValueKind != JsonValueKind.String)
                    {
                        throw FederationJson.Invalid("A WoT link relation must be an authored string.");
                    }
                    var relation = member.Value.GetString()!;
                    budget.ChargeWork(1L + relation.Length);
                    if (IsReferenceRelation(relation, sourceKind)) { selected = relation; }
                    relations++;
                }
                else if (member.ExpandedIri == LinkTargetIri)
                {
                    target = member;
                    targets++;
                }
            }
            if (selected is null) { continue; }
            if (relations != 1 || targets != 1 || target is not { } targetMember)
            {
                throw FederationJson.Invalid("A reference link must have one relation member and one href member.");
            }
            if (targetMember.Value.ValueKind != JsonValueKind.String)
            {
                throw FederationJson.Invalid("A reference link href must be an authored string.");
            }
            var href = targetMember.Value.GetString()!;
            var resolved = ResolveExpandedReference(targetMember, href, documentUri, source, budget, cancellationToken);
            var nestedMember = targetMember.ObjectPointer == linkPointer ? null : targetMember.ObjectPointer;
            budget.ChargeWork(2L + linkPointer.Length + (nestedMember?.Length ?? 0));
            ReserveOccurrenceBytes(ref occurrenceBytes, linkPointer, targetMember.Name, selected, href, resolved, budget, nestedMember);
            if (nestedLinkRequirements is not null)
            {
                List<WotNestedLinkRequirement>? requirements = null;
                foreach (var member in fields)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (member.ExpandedIri is not { } iri || iri is RelationTypeIri or LinkTargetIri) { continue; }
                    ReserveAuthoredValueBytes(ref occurrenceBytes, iri, member.Value, budget);
                    (requirements ??= []).Add(new(iri, member.Value));
                }
                if (requirements is not null) { nestedLinkRequirements.Add(linkPointer, requirements); }
            }
            occurrences.Add(new(linkPointer, targetMember.Name, selected, href, resolved)
            {
                NestedMemberObjectPointer = nestedMember
            });
        }
    }
}
