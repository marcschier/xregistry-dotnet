// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>Annotations authored on one selector, with the context in which they were interpreted.</summary>
public sealed record WotProjectionAnnotationLayer(WotResolvedDocument Plan, Uri PlanDocumentUri,
    string SelectorPointer, IReadOnlyList<WotProjectionSelectorAnnotation> Annotations);

/// <summary>The document context that owns the selected affordance's routing.</summary>
/// <param name="Owner">The exact captured Version that owns routing.</param>
/// <param name="DocumentUri">The document URI to use with the owner's authored context and base.</param>
/// <param name="AuthoredPointer">The definition or selector that owns the forms and security,
/// or null when the projection host must supply them.</param>
public sealed record WotProjectionRoutingOrigin(WotResolvedDocument Owner, Uri DocumentUri, string? AuthoredPointer)
{
    internal bool IsSelector { get; init; }
    internal bool IsHostSelected { get; init; }
}

/// <summary>One winning definition with its original owner, before annotations, relocation or final validation.</summary>
public sealed record WotProjectionAffordanceSelection(WotResolvedDocument Owner, string SourcePointer,
    string Category, string Name, JsonElement Definition, WotProjectionSourceSelectionRule? Source,
    WotProjectionSelectorOccurrence? Selector, IReadOnlyList<WotProjectionSelectorAnnotation> Annotations)
{
    internal Uri? DefinitionDocumentUri { get; init; }

    /// <summary>Gets unapplied annotations in source-to-importer order, including the immediate selector if present.</summary>
    public IReadOnlyList<WotProjectionAnnotationLayer> AnnotationLayers { get; internal init; } = [];

    /// <summary>Gets routing ownership separately from the original affordance definition.</summary>
    public WotProjectionRoutingOrigin? RoutingOrigin { get; internal init; }
}

public static partial class WotRegistryResolver
{
    /// <summary>Reads or derives the original definition's provenance without opening the referenced document.</summary>
    /// <remarks>Existing provenance is interpreted in the definition's captured context. A local definition
    /// with no authored provenance returns null; importing it later can establish provenance.</remarks>
    public static async ValueTask<Uri?> ReadProjectionProvenanceAsync(WotProjectionAffordanceSelection selection,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        (await ReadProjectionProvenanceCoreAsync(selection, capturedContexts, budget ?? new(),
            cancellationToken).ConfigureAwait(false)).Target;

    internal static async ValueTask<(Uri? Target, string? AuthoredMember)> ReadProjectionProvenanceCoreAsync(
        WotProjectionAffordanceSelection selection, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget readBudget, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? expandedMeanings = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        var documentUri = DefinitionUri(selection);
        FederationJson.RequireObject(selection.Definition);
        string? reference = null;
        string? authoredMember = null;
        foreach (var member in selection.Definition.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + member.Name.Length);
            if (member.Name.StartsWith('@')) { continue; }
            var meaning = expandedMeanings is not null
                ? expandedMeanings.GetValueOrDefault(member.Name)
                : await WotJsonLdBaseResolver.ExpandMemberIriAsync(selection.Owner.Document, selection.SourcePointer,
                    member.Name, documentUri, capturedContexts, readBudget, cancellationToken).ConfigureAwait(false);
            if (meaning != WotJsonLdBaseResolver.ProjectionVocabulary + "resolvedFrom") { continue; }
            if (reference is not null || member.Value.ValueKind != JsonValueKind.String || member.Value.GetString() is not { Length: > 0 } text)
            {
                throw FederationJson.Invalid("A projected definition must have at most one nonempty provenance URI-reference.");
            }
            reference = text;
            authoredMember = member.Name;
        }

        if (reference is null)
        {
            if (selection.Source is null) { return (null, null); }
            readBudget.ChargeWork(1L + 12L * selection.SourcePointer.Length);
            reference = "#" + Uri.EscapeDataString(selection.SourcePointer).Replace("%2F", "/", StringComparison.Ordinal);
        }
        readBudget.ChargeWork(1L + reference.Length + documentUri.OriginalString.Length);
        var resolved = WotReferenceUriResolver.Resolve(reference, documentUri, documentUri);
        var result = DocumentUriReference.Serialize(resolved.DocumentUri) + resolved.Fragment;
        readBudget.CheckResultBytes(Encoding.UTF8.GetByteCount(result));
        return (FederationJson.AbsoluteUri(result), authoredMember);
    }

    /// <summary>Acquires constrained captured sources and determines explicit, bulk and local membership.</summary>
    /// <remarks>
    /// This returns a selection inventory, not a resolved TD/TM. Nested source plans are explicitly
    /// unsupported here. Annotations, envelope admission, dependency closure, contexts, forms, security,
    /// provenance serialization and final ordinary validation must precede exposing a resolved view.
    /// </remarks>
    public static ValueTask<IReadOnlyList<WotProjectionAffordanceSelection>> SelectCapturedProjectionAffordancesAsync(
        WotResolvedDocument containingRevision, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        bool allowPrerelease = false, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        return SelectProjectionAffordancesCoreAsync(containingRevision, documentUri, capturedContexts, capturedIdentities,
            null, null, allowPrerelease, budget ?? new(), cancellationToken);
    }

    /// <summary>Selects affordance membership using exact projection source Versions retained in a checked graph.</summary>
    /// <remarks>Validate any Publication graph against its closure and manifest before calling this method.
    /// A missing graph edge or a different captured context set is an error.
    /// Explicit selectors and bulk rules can use nested membership.
    /// Class filters use the original definition context. This retains but does not apply selector annotation layers,
    /// select substitute Versions, or compose a final document.</remarks>
    public static async ValueTask<IReadOnlyList<WotProjectionAffordanceSelection>> SelectGraphProjectionAffordancesAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode plan,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        readBudget.ChargeWork(graph.Nodes.Count);
        if (!graph.Nodes.Any(node => ReferenceEquals(node, plan)))
        {
            throw FederationJson.Invalid("A projection plan must be a node in the selected graph.");
        }
        var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        const string contextMismatch = "The projection must use the JSON-LD contexts retained by the captured graph.";
        if (contexts.Count != graph.Contexts.Count)
        {
            throw FederationJson.Invalid(contextMismatch);
        }
        foreach (var (uri, current) in contexts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + uri.AbsoluteUri.Length);
            if (!graph.Contexts.TryGetValue(uri, out var retained) || current.Base != retained.Base ||
                current.Length != retained.Length)
            {
                throw FederationJson.Invalid(contextMismatch);
            }
            if (!ReferenceEquals(current, retained))
            {
                readBudget.ChargeWork(current.Length);
                if (!current.ExactBytes.SequenceEqual(retained.ExactBytes))
                {
                    throw FederationJson.Invalid(contextMismatch);
                }
            }
        }
        var active = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var protectedNodes = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var result = await SelectPlanAsync(plan, 0).ConfigureAwait(false);
        foreach (var node in protectedNodes)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(node.Document, node.VersionXid, readBudget, cancellationToken);
        }
        return result;

        void CheckRetainedPolicy(WotCapturedDependencyNode node)
        {
            if (node.Document.RetainedPolicySource is not null && protectedNodes.Add(node))
            {
                WotPublicationClosure.RecheckGraphDocumentPolicy(node.Document, node.VersionXid, readBudget, cancellationToken);
            }
        }

        async ValueTask<IReadOnlyList<WotProjectionAffordanceSelection>> SelectPlanAsync(
            WotCapturedDependencyNode current, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckHops(depth);
            readBudget.CheckDepth(depth);
            if (depth > 64)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "Nested projection selection exceeds 64 levels.");
            }
            if (!active.Add(current)) { throw FederationJson.Invalid("The graph contains a projection source cycle."); }
            try
            {
                CheckRetainedPolicy(current);
                var pinned = new Dictionary<string, WotCapturedDependencyEdge>(StringComparer.Ordinal);
                foreach (var edge in graph.Edges)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (!ReferenceEquals(edge.Source, current) ||
                        edge.Reference.Operator != WotJsonLdBaseResolver.ProjectionVocabulary + "projects")
                    {
                        continue;
                    }
                    if (!pinned.TryAdd(edge.Reference.SourcePointer, edge))
                    {
                        throw FederationJson.Invalid("A projection source has more than one selected graph target.");
                    }
                    CheckRetainedPolicy(edge.Target);
                }
                return await SelectProjectionAffordancesCoreAsync(current.Document, current.DocumentUri, graph.Contexts, null,
                    pinned, node => SelectPlanAsync(node, depth + 1), false, readBudget, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                active.Remove(current);
            }
        }
    }

    private static async ValueTask<IReadOnlyList<WotProjectionAffordanceSelection>> SelectProjectionAffordancesCoreAsync(
        WotResolvedDocument containingRevision, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex? capturedIdentities,
        Dictionary<string, WotCapturedDependencyEdge>? pinned,
        Func<WotCapturedDependencyNode, ValueTask<IReadOnlyList<WotProjectionAffordanceSelection>>>? selectNested,
        bool allowPrerelease,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(containingRevision);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        cancellationToken.ThrowIfCancellationRequested();
        Dictionary<WotResolvedDocument, string>? protectedDocuments = null;
        if (pinned is null) { CheckDirectDocumentPolicy(containingRevision); }
        var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        var memberMeanings = new Dictionary<(string Pointer, string Name), string?>();
        var envelope = WotJsonLdBaseResolver.ReadExpandedPlanEnvelope(containingRevision.Document,
            documentUri, contexts, memberMeanings, readBudget, cancellationToken);
        if (envelope.Kind != containingRevision.Kind)
        {
            throw FederationJson.Invalid("A projection root kind must match its captured Registry model kind.");
        }
        var meanings = new Dictionary<string, WotProjectionSourceMembers>(StringComparer.Ordinal);
        var inventoryBytes = new WotJsonLdBaseResolver.AuthoredInventoryByteCount();
        var sources = WotJsonLdBaseResolver.DiscoverExpandedProjectionSources(containingRevision.Document,
            documentUri, containingRevision.Kind, contexts, readBudget, meanings, cancellationToken, inventoryBytes);
        var rules = await WotJsonLdBaseResolver.ReadExpandedProjectionSelectionRulesAsync(containingRevision.Document,
            documentUri, contexts, sources, meanings, readBudget, cancellationToken, inventoryBytes).ConfigureAwait(false);
        if (rules.Count == 0)
        {
            throw FederationJson.Invalid("A projection selection inventory requires a marked source manifest.");
        }
        var references = WotJsonLdBaseResolver.DiscoverExpandedReferences(containingRevision.Document, documentUri, contexts,
            readBudget, cancellationToken, meanings: memberMeanings, inventoryBytes: inventoryBytes);
        var selectors = await WotJsonLdBaseResolver.AssociateExpandedProjectionSelectorsAsync(
            containingRevision.Document, sources, references, memberMeanings, readBudget, cancellationToken, inventoryBytes)
            .ConfigureAwait(false);
        var selectorAnnotations = new Dictionary<string, IReadOnlyList<WotProjectionSelectorAnnotation>>(
            StringComparer.Ordinal);
        var selectorsBySource = new Dictionary<WotProjectionSourceOccurrence, List<WotProjectionSelectorOccurrence>>(
            ReferenceEqualityComparer.Instance);
        var rulesBySource = new Dictionary<WotProjectionSourceOccurrence, WotProjectionSourceSelectionRule>(
            ReferenceEqualityComparer.Instance);
        if (selectors.Count != 0)
        {
            foreach (var rule in rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (!rulesBySource.TryAdd(rule.Source, rule))
                {
                    throw FederationJson.Invalid("A projection selector must belong to exactly one source rule.");
                }
            }
        }
        foreach (var selector in selectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (!rulesBySource.TryGetValue(selector.Source, out var matchingRule))
            {
                throw FederationJson.Invalid("A projection selector must belong to exactly one source rule.");
            }
            var annotations = WotJsonLdBaseResolver.ReadProjectionSelectorAnnotations(containingRevision.Document,
                documentUri, contexts, selector, matchingRule.Routing, memberMeanings, readBudget, cancellationToken, inventoryBytes);
            selectorAnnotations.Add(selector.Reference.SourcePointer, annotations);
            if (!selectorsBySource.TryGetValue(selector.Source, out var sourceSelectors))
            {
                selectorsBySource.Add(selector.Source, sourceSelectors = []);
            }
            sourceSelectors.Add(selector);
        }
        var root = await ParseAcquiredDocumentAsync(containingRevision, readBudget, cancellationToken).ConfigureAwait(false);
        var planMaps = await ReadAffordanceMapsAsync(containingRevision, root, documentUri, contexts, readBudget,
            cancellationToken, memberMeanings).ConfigureAwait(false);
        var nameComparer = Comparer<string>.Create((left, right) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + left.Length + right.Length);
            return CompareProjectionNames(left, right, cancellationToken);
        });
        var rankComparer = Comparer<(int Category, string Name, string Original)>.Create((left, right) =>
        {
            var category = left.Category.CompareTo(right.Category);
            if (category != 0) { return category; }
            var name = nameComparer.Compare(left.Name, right.Name);
            return name != 0 ? name : nameComparer.Compare(left.Original, right.Original);
        });
        var winners = new Dictionary<(string Category, string Name), WotProjectionAffordanceSelection>();
        var selectorPointers = selectors.Select(selector => selector.Reference.SourcePointer)
            .ToHashSet(StringComparer.Ordinal);
        long resultBytes = 0;
        // Local definitions override imports, so reserve their output before admitting any source winners.
        foreach (var (category, map) in planMaps)
        {
            foreach (var local in map.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var pointer = ProjectionPointer(map.Name, local.Name, readBudget, cancellationToken);
                if (selectorPointers.Contains(pointer)) { continue; }
                var selection = new WotProjectionAffordanceSelection(containingRevision, pointer, category, local.Name,
                    local.Value, null, null, Array.Empty<WotProjectionSelectorAnnotation>())
                {
                    DefinitionDocumentUri = documentUri,
                    RoutingOrigin = new(containingRevision, documentUri, pointer)
                };
                ReserveSelectionBytes(selection);
                winners.Add((category, local.Name), selection);
            }
        }
        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            WotResolvedDocument selected;
            WotCapturedDependencyNode? graphTarget = null;
            if (capturedIdentities is { } identities)
            {
                var identity = identities.ClassifyProjectionSource(rule.Source, readBudget, cancellationToken) ??
                    throw FederationJson.Invalid("A projection source cannot identify its containing plan.");
                var requirement = await WotJsonLdBaseResolver.ReadDiscoveredProjectionRequirementsAsync(
                    containingRevision, rule.Source, identity, identities, meanings, readBudget, cancellationToken)
                    .ConfigureAwait(false);
                selected = await ResolveProjectionSourceAsync(rule.Source, identity,
                    requirement with { AllowPrerelease = allowPrerelease }, identities, readBudget,
                    cancellationToken).ConfigureAwait(false);
                CheckDirectDocumentPolicy(selected);
            }
            else
            {
                var reference = rule.Source.Reference;
                readBudget.ChargeWork(1L + reference.SourcePointer.Length + reference.Href.Length);
                if (!pinned!.Remove(reference.SourcePointer, out var edge) || edge.Reference != reference)
                {
                    throw FederationJson.Invalid("A projection source has no matching exact graph target.");
                }
                graphTarget = edge.Target;
                selected = graphTarget.Document;
            }
            var sourceUri = rule.Source.Reference.Target.DocumentUri;
            var nested = WotJsonLdBaseResolver.DiscoverExpandedProjectionSources(selected.Document,
                sourceUri, selected.Kind, contexts, readBudget, null, cancellationToken);
            Dictionary<(string Category, string Name), WotProjectionAffordanceSelection>? nestedMembers = null;
            Dictionary<string, JsonProperty>? sourceMaps = null;
            WotJsonLdBaseResolver.ExpandedProjectionIndex? expandedSource = null;
            JsonElement sourceRoot = default;
            if (nested.Count != 0)
            {
                if (graphTarget is null || selectNested is null)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "Nested projection membership requires a captured graph.");
                }
                nestedMembers = new();
                var membership = await selectNested(graphTarget).ConfigureAwait(false);
                foreach (var selection in membership)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + selection.Name.Length);
                    nestedMembers.Add((selection.Category, selection.Name), selection);
                }
            }
            else
            {
                sourceRoot = await ParseAcquiredDocumentAsync(selected, readBudget, cancellationToken).ConfigureAwait(false);
                expandedSource = WotJsonLdBaseResolver.ReadExpandedProjectionIndex(
                    selected.Document, sourceUri, contexts, readBudget, cancellationToken);
                sourceMaps = await ReadAffordanceMapsAsync(selected, sourceRoot, sourceUri, contexts, readBudget,
                    cancellationToken, expandedMeanings: expandedSource.Members).ConfigureAwait(false);
            }
            var explicitSelections = new SortedDictionary<(int Category, string Name, string Original),
                WotProjectionAffordanceSelection>(rankComparer);
            var bulk = new SortedDictionary<(int Category, string Name, string Original),
                WotProjectionAffordanceSelection>(rankComparer);
            long generatedNameBytes = 0;
            foreach (var selector in selectorsBySource.GetValueOrDefault(rule.Source) ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                readBudget.ChargeWork((long)selector.Reference.SourcePointer.Length + selector.TargetPointer.Length);
                var path = selector.Reference.SourcePointer.Split('/');
                var name = DecodePointerToken(path[2], readBudget, cancellationToken);
                var target = selector.TargetPointer.Split('/');
                var category = target[1];
                var original = DecodePointerToken(target[2], readBudget, cancellationToken);
                // Every selector is checked, even if an earlier source will displace it.
                var owner = selected;
                var pointer = selector.TargetPointer;
                var definitionUri = sourceUri;
                WotProjectionRoutingOrigin? inheritedRouting = null;
                IReadOnlyList<WotProjectionAnnotationLayer> layers = [];
                JsonElement definition;
                if (nestedMembers is not null)
                {
                    if (!nestedMembers.TryGetValue((category, original), out var member))
                    {
                        throw new RegistryException(new("not-found", "", "The nested plan has no selected affordance."));
                    }
                    owner = member.Owner;
                    pointer = member.SourcePointer;
                    definitionUri = DefinitionUri(member);
                    inheritedRouting = member.RoutingOrigin;
                    definition = member.Definition;
                    layers = member.AnnotationLayers;
                }
                else
                {
                    if (!sourceMaps!.TryGetValue(category, out var sourceMap) || sourceMap.Name != category)
                    {
                        throw new RegistryException(new("not-found", "", "The projection selector does not address a source affordance map."));
                    }
                    definition = SelectProjectionMapAffordance(sourceRoot, category, original, readBudget, cancellationToken);
                }
                var annotations = selectorAnnotations[selector.Reference.SourcePointer];
                if (annotations.Count != 0)
                {
                    readBudget.ChargeWork(1L + layers.Count);
                    WotProjectionAnnotationLayer[] orderedLayers = [.. layers,
                        new(containingRevision, documentUri, selector.Reference.SourcePointer, annotations)];
                    layers = Array.AsReadOnly(orderedLayers);
                }
                explicitSelections.Add((ProjectionCategory(category), name, original),
                    new(owner, pointer, category, name, definition, rule, selector,
                        annotations)
                    {
                        DefinitionDocumentUri = definitionUri,
                        AnnotationLayers = layers,
                        RoutingOrigin = rule.Routing == "projection"
                            ? new(containingRevision, documentUri, selector.Reference.SourcePointer) { IsSelector = true }
                            : inheritedRouting ?? new(owner, definitionUri, pointer)
                    });
            }
            var hasBulkRule = rule.SelectAll || rule.Filters.Count != 0;
            if (hasBulkRule && nestedMembers is not null)
            {
                foreach (var selection in nestedMembers.Values)
                {
                    await AddBulkAsync(selection.Owner, selection.SourcePointer, DefinitionUri(selection),
                        selection.Category, selection.Name, selection.Definition, selection.AnnotationLayers,
                        selection.RoutingOrigin).ConfigureAwait(false);
                }
            }
            else if (hasBulkRule)
            {
                foreach (var (category, map) in sourceMaps!)
                {
                    foreach (var affordance in map.Value.EnumerateObject())
                    {
                        var pointer = ProjectionPointer(map.Name, affordance.Name, readBudget, cancellationToken);
                        await AddBulkAsync(selected, pointer, sourceUri, category, affordance.Name, affordance.Value)
                            .ConfigureAwait(false);
                    }
                }
            }
            foreach (var selection in explicitSelections.Values.Concat(bulk.Values))
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var key = (selection.Category, selection.Name);
                if (winners.ContainsKey(key)) { continue; }
                ReserveSelectionBytes(selection);
                winners.Add(key, selection);
            }

            async ValueTask AddBulkAsync(WotResolvedDocument owner, string pointer, Uri definitionUri,
                string category, string original, JsonElement definition,
                IReadOnlyList<WotProjectionAnnotationLayer>? layers = null, WotProjectionRoutingOrigin? inheritedRouting = null)
            {
                if (!await MatchesBulkAsync(rule, owner, pointer, definitionUri, category, layers, expandedSource)
                    .ConfigureAwait(false)) { return; }
                readBudget.ChargeWork((long)(rule.NamePrefix?.Length ?? 0) + original.Length);
                var name = ProjectionBulkName(rule.NamePrefix, original, ref generatedNameBytes, readBudget);
                bulk.Add((ProjectionCategory(category), name, original), new(owner, pointer, category, name, definition,
                    rule, null, Array.Empty<WotProjectionSelectorAnnotation>())
                {
                    DefinitionDocumentUri = definitionUri,
                    AnnotationLayers = layers ?? [],
                    RoutingOrigin = rule.Routing == "projection"
                        ? new(containingRevision, documentUri, null)
                        : inheritedRouting ?? new(owner, definitionUri, pointer)
                });
            }
        }
        if (pinned is { Count: > 0 })
        {
            throw FederationJson.Invalid("A projection graph edge has no matching authored source.");
        }
        var ordered = new SortedDictionary<(int Category, string Name, string Original),
            WotProjectionAffordanceSelection>(rankComparer);
        foreach (var selection in winners.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            Dictionary<string, string>? effectivePrefixes = null;
            Dictionary<string, WotJsonLdBaseResolver.ActiveContext>? expandedContexts = null;
            foreach (var layer in selection.AnnotationLayers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                foreach (var annotation in layer.Annotations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (annotation.VendorPrefixIri is { } expected)
                    {
                        var prefix = annotation.MemberName[..annotation.MemberName.IndexOf(':')];
                        readBudget.ChargeWork(1L + prefix.Length + expected.Length);
                        effectivePrefixes ??= new(StringComparer.Ordinal);
                        if (!effectivePrefixes.TryGetValue(prefix, out var actual))
                        {
                            expandedContexts ??= WotJsonLdBaseResolver.ReadExpandedProjectionContexts(
                                selection.Owner.Document, DefinitionUri(selection), contexts, readBudget, cancellationToken);
                            actual = WotJsonLdBaseResolver.ReadExpandedProjectionPrefixBinding(
                                expandedContexts, selection.SourcePointer, prefix, readBudget, cancellationToken);
                            actual ??= expected;
                            effectivePrefixes.Add(prefix, actual);
                        }
                        if (!string.Equals(actual, expected, StringComparison.Ordinal))
                        {
                            throw FederationJson.Invalid(
                                $"Projection annotation prefix '{prefix}' conflicts with the selected source's context.");
                        }
                    }
                }
            }
            ordered.Add((ProjectionCategory(selection.Category), selection.Name, ""), selection);
        }
        if (ordered.Count == 0)
        {
            throw FederationJson.Invalid("A projection plan must resolve at least one imported or local affordance.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (protectedDocuments is not null)
        {
            foreach (var (document, xid) in protectedDocuments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WotPublicationClosure.RecheckGraphDocumentPolicy(document, xid, readBudget, cancellationToken);
            }
        }
        return ordered.Values.ToList().AsReadOnly();

        void ReserveSelectionBytes(WotProjectionAffordanceSelection selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            resultBytes += (long)Encoding.UTF8.GetByteCount(selection.Definition.GetRawText()) +
                Encoding.UTF8.GetByteCount(selection.Name) + Encoding.UTF8.GetByteCount(selection.SourcePointer);
            readBudget.CheckResultBytes(resultBytes);
            foreach (var layer in selection.AnnotationLayers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                resultBytes += (long)Encoding.UTF8.GetByteCount(layer.SelectorPointer) +
                    Encoding.UTF8.GetByteCount(layer.PlanDocumentUri.OriginalString);
                readBudget.CheckResultBytes(resultBytes);
                foreach (var annotation in layer.Annotations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    resultBytes += (long)Encoding.UTF8.GetByteCount(annotation.MemberName) +
                        Encoding.UTF8.GetByteCount(annotation.Iri) +
                        Encoding.UTF8.GetByteCount(annotation.Value.GetRawText()) +
                        Encoding.UTF8.GetByteCount(annotation.VendorPrefixIri ?? "");
                    readBudget.CheckResultBytes(resultBytes);
                    foreach (var type in annotation.ExpandedTypes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + type.Length);
                        resultBytes += Encoding.UTF8.GetByteCount(type);
                        readBudget.CheckResultBytes(resultBytes);
                    }
                }
            }
        }

        void CheckDirectDocumentPolicy(WotResolvedDocument document)
        {
            if (RetainedPublicationVersionXid(document) is not { } xid) { return; }
            WotPublicationClosure.RecheckGraphDocumentPolicy(document, xid, readBudget, cancellationToken);
            protectedDocuments ??= new(ReferenceEqualityComparer.Instance);
            protectedDocuments.TryAdd(document, xid);
        }

        async ValueTask<bool> MatchesBulkAsync(WotProjectionSourceSelectionRule rule, WotResolvedDocument owner,
            string definitionPointer, Uri definitionUri, string category, IReadOnlyList<WotProjectionAnnotationLayer>? layers,
            WotJsonLdBaseResolver.ExpandedProjectionIndex? expandedIndex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (rule.SelectAll || rule.Filters.Count == 0) { return rule.SelectAll; }
            var types = expandedIndex is not null
                ? WotJsonLdBaseResolver.ReadExpandedProjectionTypes(expandedIndex, definitionPointer, readBudget, cancellationToken)
                : await WotJsonLdBaseResolver.ReadCandidateProjectionObjectTypesAsync(owner.Document, definitionPointer,
                    definitionUri, contexts, readBudget, cancellationToken).ConfigureAwait(false);
            if (layers is not null)
            {
                foreach (var layer in layers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    foreach (var annotation in layer.Annotations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork();
                        foreach (var type in annotation.ExpandedTypes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + type.Length);
                            types.Add(type);
                        }
                    }
                }
            }
            var kind = category switch { "properties" => "property", "actions" => "action", _ => "event" };
            return rule.Matches(kind, types, readBudget, cancellationToken);
        }
    }

    private static Uri DefinitionUri(WotProjectionAffordanceSelection selection) => selection.DefinitionDocumentUri ??
        throw new InvalidOperationException("A projection selection must retain its definition URI.");

    private static ValueTask<Dictionary<string, JsonProperty>> ReadGraphAffordanceMapsAsync(WotCapturedDependencyNode owner,
        JsonElement root, IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        var readers = owner.Inventory.Readers;
        var meanings = readers.IndexMembers?.Invoke(owner.Document.Document, owner.DocumentUri, contexts, budget, token);
        return ReadAffordanceMapsCoreAsync(root, ReadMeaning, budget, token);

        ValueTask<string?> ReadMeaning(string name)
        {
            if (meanings is null)
            {
                return readers.ReadMember(owner.Document.Document, "", name, owner.DocumentUri, contexts, budget, token);
            }
            budget.ChargeWork(1L + name.Length);
            return ValueTask.FromResult(meanings.GetValueOrDefault(("", name)));
        }
    }

    private static ValueTask<Dictionary<string, JsonProperty>> ReadAffordanceMapsAsync(WotResolvedDocument owner,
        JsonElement root, Uri documentUri, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token,
        Dictionary<(string Pointer, string Name), string?>? memberMeanings = null,
        Dictionary<(string Pointer, string Name), string>? expandedMeanings = null)
    {
        return ReadAffordanceMapsCoreAsync(root, ReadMeaning, budget, token);

        ValueTask<string?> ReadMeaning(string name)
        {
            if (expandedMeanings is not null)
            {
                budget.ChargeWork(1L + name.Length);
                return ValueTask.FromResult(expandedMeanings.GetValueOrDefault(("", name)));
            }
            return memberMeanings is null
                ? WotJsonLdBaseResolver.ExpandMemberIriAsync(owner.Document, "", name, documentUri, contexts, budget, token)
                : ValueTask.FromResult(WotJsonLdBaseResolver.ReadDiscoveredMemberMeaning(memberMeanings, "", name, budget));
        }
    }

    private static async ValueTask<Dictionary<string, JsonProperty>> ReadAffordanceMapsCoreAsync(JsonElement root,
        Func<string, ValueTask<string?>> readMeaning, FederationReadBudget budget, CancellationToken token)
    {
        var maps = new Dictionary<string, JsonProperty>(StringComparer.Ordinal);
        foreach (var member in root.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.Name.StartsWith('@')) { continue; }
            var iri = await readMeaning(member.Name).ConfigureAwait(false);
            var category = iri switch
            {
                "https://www.w3.org/2019/wot/td#hasPropertyAffordance" => "properties",
                "https://www.w3.org/2019/wot/td#hasActionAffordance" => "actions",
                "https://www.w3.org/2019/wot/td#hasEventAffordance" => "events",
                _ => null
            };
            if (category is null) { continue; }
            if (member.Value.ValueKind != JsonValueKind.Object || !maps.TryAdd(category, member))
            {
                throw FederationJson.Invalid("A WoT document must have at most one object-valued map per affordance category.");
            }
            foreach (var affordance in member.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (affordance.Value.ValueKind != JsonValueKind.Object)
                {
                    throw FederationJson.Invalid("A WoT affordance map must contain object-valued definitions.");
                }
            }
        }
        return maps;
    }

    private static int ProjectionCategory(string category) =>
        category switch { "properties" => 0, "actions" => 1, "events" => 2, _ => throw new ArgumentException("Unknown affordance map.") };

    private static string ProjectionPointer(string category, string name, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(2L + 3L * category.Length + 3L * name.Length);
        var escapes = CountEscapes(category) + (long)CountEscapes(name);
        budget.CheckResultBytes(2L + escapes + Encoding.UTF8.GetByteCount(category) + Encoding.UTF8.GetByteCount(name));
        cancellationToken.ThrowIfCancellationRequested();
        return string.Create((int)(2L + escapes + category.Length + name.Length), (category, name), static (destination, state) =>
        {
            var written = 0;
            WriteToken(destination, ref written, state.category);
            WriteToken(destination, ref written, state.name);
        });

        static int CountEscapes(string token)
        {
            var count = 0;
            foreach (var character in token)
            {
                if (character is '~' or '/') { count++; }
            }
            return count;
        }

        static void WriteToken(Span<char> destination, ref int written, string token)
        {
            destination[written++] = '/';
            foreach (var character in token)
            {
                if (character is '~' or '/')
                {
                    destination[written++] = '~';
                    destination[written++] = character == '~' ? '0' : '1';
                }
                else
                {
                    destination[written++] = character;
                }
            }
        }
    }

    private static string ProjectionBulkName(string? prefix, string name, ref long generatedBytes,
        FederationReadBudget budget)
    {
        if (prefix is null || name.Length == 0)
        {
            var retained = prefix ?? name;
            budget.CheckResultBytes(Encoding.UTF8.GetByteCount(retained));
            return retained;
        }
        if (!Rune.TryGetRuneAt(name, 0, out var first))
        {
            throw FederationJson.Invalid("A projection affordance name contains an invalid Unicode code point.");
        }
        var upper = Rune.ToUpperInvariant(first);
        var suffix = name.AsSpan(first.Utf16SequenceLength);
        generatedBytes += (long)Encoding.UTF8.GetByteCount(prefix) + upper.Utf8SequenceLength +
            Encoding.UTF8.GetByteCount(suffix);
        budget.CheckResultBytes(generatedBytes);
        Span<char> initial = stackalloc char[2];
        return string.Concat(prefix.AsSpan(), initial[..upper.EncodeToUtf16(initial)], suffix);
    }

    private static int CompareProjectionNames(string left, string right, CancellationToken cancellationToken)
    {
        var leftRunes = left.EnumerateRunes();
        var rightRunes = right.EnumerateRunes();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasLeft = leftRunes.MoveNext();
            var hasRight = rightRunes.MoveNext();
            if (!hasLeft || !hasRight) { return hasLeft.CompareTo(hasRight); }
            var comparison = leftRunes.Current.Value.CompareTo(rightRunes.Current.Value);
            if (comparison != 0) { return comparison; }
        }
    }
}
