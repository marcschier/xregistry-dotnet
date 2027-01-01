// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One exact retained entry document and its captured document URI.</summary>
public sealed record WotCapturedGraphEntry(WotResolvedDocument Document, Uri DocumentUri);

/// <summary>One discovered graph node retaining exact bytes and authored occurrence evidence.</summary>
public sealed record WotCapturedDependencyNode(string VersionXid, WotResolvedDocument Document, Uri DocumentUri,
    WotCapturedReferenceInventory Inventory);

/// <summary>One authored external occurrence and its captured exact target node.</summary>
public sealed record WotCapturedDependencyEdge(WotCapturedDependencyNode Source,
    WotAuthoredReferenceOccurrence Reference, WotCapturedDependencyNode Target);

/// <summary>One authored Thing Model composition link and its exact child model.</summary>
public sealed record WotCapturedSubmodel(string SourcePointer, string Href, string? InstanceName,
    WotCapturedDependencyNode Model, WotCapturedDependencyNode DeclaringModel);

/// <summary>One derived partial Thing Description and the separately derived submodel occurrences.</summary>
public sealed record WotCapturedPartialDescription(WotCapturedDependencyNode Model, RegistryJson Description,
    IReadOnlyList<WotCapturedPartialSubmodel> Submodels)
{
    /// <summary>Gets the caller-assigned address used for generated composition links, if supplied.</summary>
    public Uri? DescriptionUri { get; internal init; }
}

/// <summary>One authored submodel occurrence and its derived partial Thing Description.</summary>
public sealed record WotCapturedPartialSubmodel(WotCapturedSubmodel Occurrence, WotCapturedPartialDescription Instance);

/// <summary>Placeholder values, optional affordance omissions, and an optional deployment address for one instance.</summary>
public sealed record WotPartialDescriptionInputs(RegistryJson InstanceValues, IReadOnlyList<string> OmittedOptionalAffordances,
    Uri? DescriptionUri = null);

/// <summary>One authored affordance definition with its exact declaring model and JSON Pointer.</summary>
public sealed record WotCapturedThingModelAffordance(string Category, string Name, string DefinitionPointer,
    WotCapturedDependencyNode Model, JsonElement Value);

/// <summary>Whether a Thing Description instance must include a named affordance of a captured Thing Model.</summary>
public sealed record WotCapturedAffordanceRequirement(string Category, string Name, bool IsOptional);

/// <summary>An exact authored definition used to build a Thing Model reference overlay.</summary>
/// <param name="Node">The retained node, including the document URI and exact Version.</param>
/// <param name="DefinitionPointer">The decoded JSON Pointer in that node's document.</param>
/// <param name="Definition">The selected value before any merge patches were applied.</param>
/// <param name="ReferencePropertyName">The authored reference member omitted from the patch; null for the terminal definition.</param>
public sealed record WotThingModelOverlayDefinition(WotCapturedDependencyNode Node, string DefinitionPointer,
    WotResolvedFragment Definition, string? ReferencePropertyName);

/// <summary>A Thing Model reference's JSON overlay and its exact immediate target.</summary>
public sealed record WotThingModelReferenceOverlay(RegistryJson Value, WotResolvedFragment Target)
{
    /// <summary>Gets the authored definitions in reference order, from the source patch to the terminal target.</summary>
    public IReadOnlyList<WotThingModelOverlayDefinition> Definitions { get; internal init; } = [];
}

/// <summary>A bounded authored dependency graph, not ordinary WoT composition or required-extension acceptance.</summary>
public sealed class WotCapturedDependencyGraph
{
    internal WotCapturedDependencyGraph(List<WotCapturedDependencyNode> entries,
        List<WotCapturedDependencyNode> nodes, List<WotCapturedDependencyEdge> edges,
        IReadOnlyDictionary<Uri, FederationDocument> contexts)
    {
        Entries = entries.AsReadOnly();
        Nodes = nodes.AsReadOnly();
        Edges = edges.AsReadOnly();
        Contexts = contexts;
    }

    /// <summary>Gets the distinct caller-selected entry revisions in supplied order.</summary>
    public IReadOnlyList<WotCapturedDependencyNode> Entries { get; }
    /// <summary>Gets exact reachable revisions in first-discovery order.</summary>
    public IReadOnlyList<WotCapturedDependencyNode> Nodes { get; }
    /// <summary>Gets one edge per discovered external occurrence, including repeated targets and cycles.</summary>
    public IReadOnlyList<WotCapturedDependencyEdge> Edges { get; }

    internal IReadOnlyDictionary<Uri, FederationDocument> Contexts { get; }
    internal WotCapturedUriIdentityIndex? CapturedIdentities { get; init; }
}

public static partial class WotRegistryResolver
{
    internal delegate ValueTask<WotResolvedDocument> CapturedDependencyTargetResolver(
        WotCapturedDependencyNode source, WotCapturedDependencyOccurrence dependency,
        WotProjectionSourceOccurrence? projectionSource, FederationReadBudget budget,
        CancellationToken cancellationToken);

    /// <summary>Returns the exact parent models in a captured Thing Model's extension chain, nearest first.</summary>
    /// <remarks>An extension selects one whole parent model per step. No live lookup, definition merge, or context relocation occurs.</remarks>
    public static IReadOnlyList<WotCapturedDependencyNode> ReadCapturedThingModelAncestors(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(model);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        RequireCapturedThingModel(graph, model, budget);
        WotPublicationClosure.RecheckGraphDocumentPolicy(model.Document, model.VersionXid, budget, cancellationToken);
        var targets = IndexCapturedLinkTargets(graph, "tm:extends", budget, cancellationToken);
        var ancestors = new List<WotCapturedDependencyNode>();
        var visited = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance) { model };
        var current = model;
        while (ReadCapturedParent(current, targets, budget, cancellationToken) is { } parent)
        {
            if (!visited.Add(parent))
            {
                throw CompositionCycle("The captured Thing Model extension chain contains a cycle.");
            }
            budget.CheckDepth(ancestors.Count + 1);
            budget.CheckHops(ancestors.Count + 1);
            budget.ChargeObject();
            WotPublicationClosure.RecheckGraphDocumentPolicy(parent.Document, parent.VersionXid, budget, cancellationToken);
            ancestors.Add(parent);
            current = parent;
        }
        cancellationToken.ThrowIfCancellationRequested();
        RecheckThingModelChainPolicies(model, ancestors, budget, cancellationToken);
        return ancestors.AsReadOnly();
    }

    internal static void ValidateCapturedThingModelExtensions(WotCapturedDependencyGraph graph,
        FederationReadBudget budget, CancellationToken token)
    {
        var targets = IndexCapturedLinkTargets(graph, "tm:extends", budget, token);
        var depths = new Dictionary<WotCapturedDependencyNode, int>(ReferenceEqualityComparer.Instance);
        foreach (var model in graph.Nodes)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (model.Document.Kind != WotReferenceTargetKind.ThingModel || depths.ContainsKey(model)) { continue; }
            var chain = new List<WotCapturedDependencyNode>();
            var visited = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
            var current = model;
            while (!depths.ContainsKey(current))
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (!visited.Add(current))
                {
                    throw CompositionCycle("The captured Thing Model extension chain contains a cycle.");
                }
                if (ReadCapturedParent(current, targets, budget, token) is not { } parent)
                {
                    depths.Add(current, 0);
                    break;
                }
                chain.Add(current);
                budget.CheckDepth(chain.Count);
                budget.CheckHops(chain.Count);
                current = parent;
            }
            var depth = depths[current];
            for (var index = chain.Count - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                budget.CheckDepth(++depth);
                budget.CheckHops(depth);
                depths.Add(chain[index], depth);
            }
        }
    }

    private static WotCapturedDependencyNode? ReadCapturedParent(WotCapturedDependencyNode model,
        Dictionary<WotAuthoredReferenceOccurrence, WotCapturedDependencyNode> targets, FederationReadBudget budget,
        CancellationToken token)
    {
        WotAuthoredReferenceOccurrence? extension = null;
        foreach (var link in model.Inventory.Links)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (link.Operator != "tm:extends") { continue; }
            if (extension is not null)
            {
                throw FederationJson.Invalid("A Thing Model must not extend more than one parent model.");
            }
            extension = link;
        }
        return extension is null ? null : ReadWholeLinkedThingModel(extension, targets);
    }

    /// <summary>Reads authored affordances from the captured extension chain in base-to-derived order.</summary>
    /// <remarks>Retains the declaring model and all repeated definitions so that a caller can check overrides.
    /// It does not merge definitions or relocate their contexts or references.</remarks>
    public static ValueTask<IReadOnlyList<WotCapturedThingModelAffordance>> ReadCapturedThingModelAffordanceLayersAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        ReadCapturedThingModelAffordanceLayersCoreAsync(graph, model, budget ?? new(), cancellationToken);

    private static async ValueTask<IReadOnlyList<WotCapturedThingModelAffordance>> ReadCapturedThingModelAffordanceLayersCoreAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, FederationReadBudget budget,
        CancellationToken cancellationToken, HashSet<WotCapturedDependencyNode>? protectedModels = null)
    {
        var ancestors = ReadCapturedThingModelAncestors(graph, model, budget, cancellationToken);
        var affordances = new List<WotCapturedThingModelAffordance>();
        long bytes = 0;
        for (var index = ancestors.Count - 1; index >= -1; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = index < 0 ? model : ancestors[index];
            WotPublicationClosure.RecheckGraphDocumentPolicy(owner.Document, owner.VersionXid, budget, cancellationToken);
            if (owner.Document.RetainedPolicySource is not null) { protectedModels?.Add(owner); }
            var root = await ParseAcquiredDocumentAsync(owner.Document, budget, cancellationToken).ConfigureAwait(false);
            var maps = await ReadGraphAffordanceMapsAsync(owner, root, graph.Contexts, budget, cancellationToken)
                .ConfigureAwait(false);
            foreach (var (category, map) in maps)
            {
                foreach (var entry in map.Value.EnumerateObject())
                {
                    var pointer = ProjectionPointer(map.Name, entry.Name, budget, cancellationToken);
                    budget.ChargeObject();
                    bytes += (long)Encoding.UTF8.GetByteCount(pointer) + Encoding.UTF8.GetByteCount(entry.Value.GetRawText());
                    budget.CheckResultBytes(bytes);
                    affordances.Add(new(category, entry.Name, pointer, owner, entry.Value));
                }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        RecheckThingModelChainPolicies(model, ancestors, budget, cancellationToken);
        return affordances.AsReadOnly();
    }

    private static void RecheckThingModelChainPolicies(WotCapturedDependencyNode model,
        IReadOnlyList<WotCapturedDependencyNode> ancestors, FederationReadBudget budget, CancellationToken token)
    {
        WotPublicationClosure.RecheckGraphDocumentPolicy(model.Document, model.VersionXid, budget, token);
        foreach (var ancestor in ancestors)
        {
            token.ThrowIfCancellationRequested();
            WotPublicationClosure.RecheckGraphDocumentPolicy(ancestor.Document, ancestor.VersionXid, budget, token);
        }
    }

    /// <summary>Prepares a partial Thing Description from a captured Thing Model.</summary>
    /// <remarks>Retains optional affordances, applies supplied placeholder values, and removes Thing Model markers.
    /// Supports same-document imports of scalar properties and restricted overrides of plain
    /// object, array, or alternative DataSchemas in the same authored property map. Also supports
    /// presentation-only imports of plain actions and events from the same affordance category. Imports
    /// across standalone captured models require matching context entries and type terms.
    /// Supports extensions with matching ordered context entries and type terms, inherited context-free affordances,
    /// bounded scalar, array, and object Property overrides, and presentation-only overrides of other affordances.
    /// Other imports, extensions, submodels and projections require composition first.
    /// The caller still supplies communication and security metadata and validates the resulting Thing Description.</remarks>
    public static ValueTask<RegistryJson> PrepareCapturedPartialThingDescriptionAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, RegistryJson instanceValues,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        PrepareCapturedPartialThingDescriptionAsync(graph, model, instanceValues, [], budget, cancellationToken);

    /// <summary>Prepares a partial Thing Description, omitting explicitly selected optional affordances.</summary>
    /// <remarks>Each omission must exactly match an effective whole-affordance optional pointer.
    /// Omitted definitions are not evaluated for instance placeholders.</remarks>
    public static async ValueTask<RegistryJson> PrepareCapturedPartialThingDescriptionAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, RegistryJson instanceValues,
        IReadOnlyList<string> omittedOptionalAffordances, FederationReadBudget? budget, CancellationToken cancellationToken = default)
    {
        var readBudget = budget ?? new();
        var protectedModels = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var description = await PreparePartialDescriptionAsync(graph, model, instanceValues, omittedOptionalAffordances,
            readBudget, null, protectedModels, readBudget.Limits.MaxResultBytes, cancellationToken).ConfigureAwait(false);
        RecheckThingModelPolicies(protectedModels, readBudget, cancellationToken);
        return description;
    }

    /// <summary>Derives separate partial Thing Descriptions for a captured model and each submodel occurrence.</summary>
    /// <remarks>Includes inherited submodel occurrences in base-to-derived order.
    /// The callback supplies placeholder values per occurrence path, empty for the root.
    /// Does not assign addresses, generate deployment links, or flatten affordances.</remarks>
    public static ValueTask<WotCapturedPartialDescription> PrepareCapturedPartialThingDescriptionTreeAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model,
        Func<IReadOnlyList<WotCapturedSubmodel>, RegistryJson> instanceValues,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instanceValues);
        return PrepareCapturedPartialThingDescriptionTreeAsync(graph, model,
            path => new WotPartialDescriptionInputs(instanceValues(path), []), budget, cancellationToken);
    }

    /// <summary>Derives partial Thing Descriptions with per-occurrence values and optional affordance omissions.</summary>
    /// <remarks>The callback receives the captured occurrence path, empty for the root.
    /// Omission pointers are checked against the effective optional affordances of that occurrence's model.
    /// Supply distinct absolute deployment addresses for every occurrence to generate item and collection links,
    /// or omit all addresses to derive unlinked descriptions.
    /// The result byte limit covers all descriptions in the tree, including generated links.</remarks>
    public static async ValueTask<WotCapturedPartialDescription> PrepareCapturedPartialThingDescriptionTreeAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model,
        Func<IReadOnlyList<WotCapturedSubmodel>, WotPartialDescriptionInputs> describeInstance,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(describeInstance);
        budget ??= new();
        var path = new List<WotCapturedSubmodel>();
        var active = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var protectedModels = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var addresses = new HashSet<Uri>();
        long resultBytes = 0;
        var tree = await PrepareAsync(model, null).ConfigureAwait(false);
        RecheckThingModelPolicies(protectedModels, budget, cancellationToken);
        return tree;

        async ValueTask<WotCapturedPartialDescription> PrepareAsync(WotCapturedDependencyNode current, Uri? parentAddress)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckResultBytes(resultBytes + 2); // Each description is at least an empty JSON object.
            budget.CheckDepth(path.Count + 1);
            budget.CheckHops(path.Count);
            budget.ChargeObject();
            budget.ChargeWork(1L + path.Count);
            if (!active.Add(current))
            {
                throw CompositionCycle("The captured Thing Model submodel composition contains a cycle.");
            }
            var ancestors = ReadCapturedThingModelAncestors(graph, current, budget, cancellationToken);
            var occurrences = new List<WotCapturedSubmodel>();
            for (var index = ancestors.Count - 1; index >= -1; index--)
            {
                var owner = index < 0 ? current : ancestors[index];
                var declared = await ReadCapturedSubmodelsAsync(graph, owner, budget, cancellationToken).ConfigureAwait(false);
                budget.ChargeWork(1L + declared.Count);
                occurrences.AddRange(declared);
            }
            var input = describeInstance(path.ToList().AsReadOnly());
            ArgumentNullException.ThrowIfNull(input);
            var address = input.DescriptionUri;
            if (path.Count != 0 && (address is null) != (parentAddress is null))
            {
                throw FederationJson.Invalid("A Thing Description tree must supply deployment addresses for every occurrence or none.");
            }
            if (address is not null)
            {
                var authored = address.OriginalString;
                budget.ChargeWork(1L + authored.Length);
                if (!address.IsAbsoluteUri || !UriSyntax.IsReference(authored, out var absolute) || !absolute ||
                    authored.Contains('#') || DocumentUriReference.HasAuthoredUserInfo(authored) || !addresses.Add(address))
                {
                    throw FederationJson.Invalid("Each Thing Description deployment address must be a distinct absolute URI without a fragment or user information.");
                }
            }
            var description = await PreparePartialDescriptionAsync(graph, current, input.InstanceValues,
                input.OmittedOptionalAffordances, budget, occurrences, protectedModels, RemainingDescriptionBytes(),
                cancellationToken).ConfigureAwait(false);
            resultBytes += description.EncodedByteCount;
            var children = new List<WotCapturedPartialSubmodel>();
            foreach (var occurrence in occurrences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + occurrence.SourcePointer.Length + occurrence.Href.Length + (occurrence.InstanceName?.Length ?? 0));
                path.Add(occurrence);
                var child = await PrepareAsync(occurrence.Model, address).ConfigureAwait(false);
                path.RemoveAt(path.Count - 1);
                children.Add(new(occurrence, child));
            }
            if (address is not null && (parentAddress is not null || children.Count != 0))
            {
                // Adding links preserves the unlinked description's bytes or grows it.
                resultBytes -= description.EncodedByteCount;
                description = WriteDescriptionCompositionLinks(description, parentAddress, children, budget,
                    RemainingDescriptionBytes(), cancellationToken);
                resultBytes += description.EncodedByteCount;
            }
            active.Remove(current);
            return new(current, description, children.AsReadOnly()) { DescriptionUri = address };
        }

        int RemainingDescriptionBytes() => budget.Limits.MaxResultBytes - (int)resultBytes;
    }

    private static void RecheckThingModelPolicies(HashSet<WotCapturedDependencyNode> protectedModels,
        FederationReadBudget budget, CancellationToken token)
    {
        foreach (var retained in protectedModels)
        {
            token.ThrowIfCancellationRequested();
            WotPublicationClosure.RecheckGraphDocumentPolicy(retained.Document, retained.VersionXid, budget, token);
        }
    }

    private static RegistryJson WriteDescriptionCompositionLinks(RegistryJson description, Uri? parentAddress,
        List<WotCapturedPartialSubmodel> children, FederationReadBudget budget, int maxOutputBytes, CancellationToken token)
    {
        var root = description.RootElement;
        var authoredLinks = root.TryGetProperty("links", out var links);
        if (authoredLinks && links.ValueKind != JsonValueKind.Array)
        {
            throw FederationJson.Invalid("A Thing Description links member must be an array to add composition links.");
        }
        try
        {
            return RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in root.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + member.Name.Length);
                    if (member.Name != "links") { member.WriteTo(writer); }
                }
                writer.WriteStartArray("links");
                var authoredPairs = new HashSet<(string Relation, string Href)>();
                if (authoredLinks)
                {
                    foreach (var link in links.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (link.ValueKind == JsonValueKind.Object &&
                            link.TryGetProperty("rel", out var rel) && rel.ValueKind == JsonValueKind.String &&
                            rel.GetString() is "item" or "collection" &&
                            link.TryGetProperty("href", out var href) && href.ValueKind == JsonValueKind.String)
                        {
                            budget.ChargeWork(href.GetString()!.Length);
                            authoredPairs.Add((rel.GetString()!, href.GetString()!));
                        }
                        link.WriteTo(writer);
                    }
                }
                if (parentAddress is not null) { WriteLink("collection", parentAddress); }
                foreach (var child in children)
                {
                    WriteLink("item", child.Instance.DescriptionUri!);
                }
                writer.WriteEndArray();
                writer.WriteEndObject();

                void WriteLink(string relation, Uri address)
                {
                    token.ThrowIfCancellationRequested();
                    var href = address.OriginalString;
                    budget.ChargeWork(1L + href.Length);
                    if (authoredPairs.Contains((relation, href))) { return; }
                    writer.WriteStartObject();
                    writer.WriteString("rel", relation);
                    writer.WriteString("href", href);
                    writer.WriteString("type", "application/td+json");
                    writer.WriteEndObject();
                }
            }, new() { MaxBytes = maxOutputBytes, MaxDepth = budget.Limits.MaxJsonDepth });
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
    }

    private static async ValueTask<RegistryJson> PreparePartialDescriptionAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, RegistryJson instanceValues,
        IReadOnlyList<string> omittedOptionalAffordances, FederationReadBudget budget,
        IReadOnlyList<WotCapturedSubmodel>? submodels, HashSet<WotCapturedDependencyNode> protectedModels,
        int maxOutputBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(instanceValues);
        ArgumentNullException.ThrowIfNull(omittedOptionalAffordances);
        cancellationToken.ThrowIfCancellationRequested();
        RequireCapturedThingModel(graph, model, budget);
        if (model.Document.RetainedPolicySource is not null)
        {
            WotPublicationClosure.RecheckGraphDocumentPolicy(model.Document, model.VersionXid, budget, cancellationToken);
            protectedModels.Add(model);
        }
        budget.ChargeWork(model.Inventory.Links.Count);
        if (model.Inventory.Links.Any(static link => link.Operator == "tm:extends"))
        {
            return await PreparePartialExtensionAsync(graph, model, instanceValues, omittedOptionalAffordances,
                budget, submodels, protectedModels, maxOutputBytes, cancellationToken).ConfigureAwait(false);
        }
        if (model.Inventory.ProjectionSources.Count != 0 ||
            model.Inventory.Links.Any(link => link.Operator is "td:extends" or "td:subthing" ||
                link.Operator == "tm:submodel" && submodels is null))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Partial Thing Description preparation requires a standalone captured Thing Model.");
        }
        var root = await ParseAcquiredDocumentAsync(model.Document, budget, cancellationToken).ConfigureAwait(false);
        if (!root.TryGetProperty("@type", out _))
        {
            throw FederationJson.Invalid("A Thing Model must declare its root type before instance preparation.");
        }
        var typeMarkers = WotJsonLdBaseResolver.ReadAuthoredThingModelTypeMarkers(model.Document.Document,
            model.DocumentUri, graph.Contexts, budget, cancellationToken);
        _ = await ReadCapturedAffordanceRequirementsAsync(graph, model, budget, cancellationToken).ConfigureAwait(false);
        var optionalMember = ReadModelOptionalMember(model);
        var changes = new Dictionary<(string Map, string Name), JsonElement>();
        var omittedPointers = new HashSet<string>(StringComparer.Ordinal);
        if (omittedOptionalAffordances.Count != 0)
        {
            var allowed = new HashSet<string>(StringComparer.Ordinal);
            if (optionalMember is { } optional)
            {
                foreach (var item in WotJsonLdBaseResolver.AuthoredObjectAtPointer(root, optional.SourcePointer,
                    budget, cancellationToken).GetProperty(optional.Name).EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var pointer = item.GetString()!;
                    budget.ChargeWork(1L + pointer.Length);
                    allowed.Add(pointer);
                }
            }
            foreach (var pointer in omittedOptionalAffordances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + (pointer?.Length ?? 0));
                if (pointer is null || !allowed.Remove(pointer))
                {
                    throw FederationJson.Invalid("A Thing Description omission must name a distinct optional affordance.");
                }
                var separator = pointer.IndexOf('/', 1);
                omittedPointers.Add(pointer);
                changes.Add((DecodePointerToken(pointer[1..separator], budget, cancellationToken),
                    DecodePointerToken(pointer[(separator + 1)..], budget, cancellationToken)), default);
            }
        }
        IReadOnlyList<string>? contexts = null;
        if (model.Inventory.OrdinaryReferences.Count != 0)
        {
            contexts = await PrepareAffordanceImportsAsync(graph, model, root, typeMarkers, changes, omittedPointers, null,
                protectedModels, budget, cancellationToken)
                .ConfigureAwait(false);
        }
        var compositionLinks = submodels is { Count: > 0 }
            ? ReadDirectSubmodelLinkIndices(root, model, submodels, budget, cancellationToken) : null;
        return WotThingModelTemplate.SubstitutePlaceholders(root, instanceValues, budget, typeMarkers,
            changes, OptionalTemplateLocation(optionalMember, budget, cancellationToken),
            compositionLinks, cancellationToken, contexts, maxOutputBytes);
    }

    private static HashSet<int> ReadDirectSubmodelLinkIndices(JsonElement root, WotCapturedDependencyNode owner,
        IReadOnlyList<WotCapturedSubmodel> submodels, FederationReadBudget budget, CancellationToken token)
    {
        var consumed = new HashSet<int>();
        foreach (var submodel in submodels)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!ReferenceEquals(submodel.DeclaringModel, owner)) { continue; }
            const string prefix = "/links/";
            var pointer = submodel.SourcePointer;
            budget.ChargeWork(1L + pointer.Length);
            if (!pointer.StartsWith(prefix, StringComparison.Ordinal) ||
                !int.TryParse(pointer.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                !root.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array ||
                index >= links.GetArrayLength() || !consumed.Add(index))
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "Partial Thing Description composition requires submodel links from the direct links array.");
            }
        }
        return consumed;
    }

    private static async ValueTask<RegistryJson> PreparePartialExtensionAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode model, RegistryJson instanceValues, IReadOnlyList<string> omittedOptionalAffordances,
        FederationReadBudget budget, IReadOnlyList<WotCapturedSubmodel>? submodels,
        HashSet<WotCapturedDependencyNode> protectedModels, int maxOutputBytes, CancellationToken token)
    {
        var ancestors = ReadCapturedThingModelAncestors(graph, model, budget, token);
        foreach (var ancestor in ancestors)
        {
            if (ancestor.Document.RetainedPolicySource is not null) { protectedModels.Add(ancestor); }
        }
        var root = await ParseAcquiredDocumentAsync(model.Document, budget, token).ConfigureAwait(false);
        HashSet<int>? compositionLinks = null;
        var contexts = ReadPartialCompositionTerms(root, modelTypes: false, null, budget, token,
            () => WotJsonLdBaseResolver.JsonLdDocumentBase(model.Document.Document, model.DocumentUri, budget, token))
            ?? throw UnsupportedExtension();
        var typeMarkers = WotJsonLdBaseResolver.ReadAuthoredThingModelTypeMarkers(model.Document.Document,
            model.DocumentUri, graph.Contexts, budget, token);
        var types = ReadPartialCompositionTerms(root, modelTypes: true, typeMarkers, budget, token);
        if (types is null || !types.Contains(CompositionThingModelMarker)) { throw UnsupportedExtension(); }
        var requirements = await ReadCapturedAffordanceRequirementsAsync(graph, model, budget, token).ConfigureAwait(false);
        var optional = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requirement in requirements)
        {
            if (requirement.IsOptional)
            {
                optional.Add(ProjectionPointer(requirement.Category, requirement.Name, budget, token));
            }
        }
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pointer in omittedOptionalAffordances)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + (pointer?.Length ?? 0));
            if (pointer is null || !optional.Contains(pointer) || !omitted.Add(pointer))
            {
                throw FederationJson.Invalid("A Thing Description omission must name a distinct optional affordance.");
            }
        }

        var maps = new Dictionary<string, Dictionary<string, List<WotCapturedThingModelAffordance>>>(StringComparer.Ordinal);
        var presentation = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var localizedPresentation = new Dictionary<string, Dictionary<string, JsonProperty>>(StringComparer.Ordinal);
        var namedSchemas = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        var inheritedLinks = new List<(JsonElement Authored, string Href, string? Anchor)>();
        JsonElement inheritedForms = default;
        JsonElement inheritedSecurity = default;
        var schemaCopy = new PartialSchemaCopy(budget, UnsupportedExtension, "inheritance", token);
        long retainedBytes = 0;
        for (var index = ancestors.Count - 1; index >= -1; index--)
        {
            token.ThrowIfCancellationRequested();
            var inherited = index >= 0;
            var owner = inherited ? ancestors[index] : model;
            var document = inherited
                ? await ParseAcquiredDocumentAsync(owner.Document, budget, token).ConfigureAwait(false) : root;
            budget.ChargeWork(1L + owner.Inventory.Links.Count + owner.Inventory.OrdinaryReferences.Count);
            if (owner.Inventory.ProjectionSources.Count != 0 ||
                owner.Inventory.Links.Any(link => link.Operator is "td:extends" or "td:subthing" ||
                    link.Operator == "tm:submodel" && submodels is null))
            {
                throw UnsupportedExtension();
            }
            if (inherited &&
                (ReadPartialCompositionTerms(document, modelTypes: false, null, budget, token,
                    () => WotJsonLdBaseResolver.JsonLdDocumentBase(owner.Document.Document, owner.DocumentUri, budget, token)) is not { } layerContexts ||
                    !HasCompatibleCompositionContexts(contexts, layerContexts, graph.Contexts, budget, token) ||
                    !HasCompatibleCompositionTypes(graph, owner, document, types, typeMarkers, budget, token)))
            {
                throw UnsupportedExtension();
            }
            var consumed = submodels is { Count: > 0 }
                ? ReadDirectSubmodelLinkIndices(document, owner, submodels, budget, token) : null;
            if (!inherited) { compositionLinks = consumed; }
            Uri? declaredBase = null;
            if (inherited && document.TryGetProperty("base", out var authoredBase))
            {
                if (authoredBase.ValueKind != JsonValueKind.String || authoredBase.GetString() is not { Length: > 0 } address ||
                    address.Contains('#') || DocumentUriReference.HasAuthoredUserInfo(address))
                {
                    throw FederationJson.Invalid("An inherited Thing Model base must be an absolute URI without a fragment or user information.");
                }
                budget.ChargeWork(1L + address.Length);
                declaredBase = FederationJson.AbsoluteUri(address);
            }
            CheckCompositionLinks(owner, document, inherited, consumed, declaredBase);
            var layerMaps = await ReadGraphAffordanceMapsAsync(owner, document, graph.Contexts, budget, token)
                .ConfigureAwait(false);
            Dictionary<(string Map, string Name), JsonElement>? imports = null;
            if (owner.Inventory.OrdinaryReferences.Count != 0)
            {
                imports = new();
                await PrepareAffordanceImportsAsync(graph, owner, document, typeMarkers, imports, omitted, layerMaps,
                    protectedModels, budget, token)
                    .ConfigureAwait(false);
            }
            if (document.TryGetProperty("securityDefinitions", out var declaredSecurity) &&
                (inherited || namedSchemas.ContainsKey("securityDefinitions")))
            {
                if (!namedSchemas.TryGetValue("securityDefinitions", out var schemes))
                {
                    namedSchemas.Add("securityDefinitions", schemes = new(StringComparer.Ordinal));
                }
                schemaCopy.ReadSecurityDefinitions(declaredSecurity, schemes, validatePortable: inherited);
                if (inherited) { RebaseSecurityEndpoints(owner, declaredSecurity, schemes, declaredBase); }
                retainedBytes += Encoding.UTF8.GetByteCount(declaredSecurity.GetRawText());
                budget.CheckResultBytes(retainedBytes);
            }
            if (inherited && document.TryGetProperty("security", out var selectedSecurity))
            {
                namedSchemas.TryGetValue("securityDefinitions", out var schemes);
                schemaCopy.CheckSecurityReferences(selectedSecurity, schemes);
                inheritedSecurity = selectedSecurity;
            }
            var layerOptional = ReadModelOptionalMember(owner);
            var optionalName = layerOptional is { SourcePointer.Length: 0 } directMember
                ? directMember.Name : null;
            var nestedOptional = inherited && layerOptional is { SourcePointer.Length: > 0 }
                ? OptionalTemplateLocation(layerOptional, budget, token) : null;
            foreach (var member in document.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + member.Name.Length);
                if (member.Name is "title" or "description")
                {
                    if (inherited && member.Value.ValueKind != JsonValueKind.String) { throw UnsupportedExtension(); }
                    presentation[member.Name] = member.Value;
                }
                else if (member.Name == "support" && (inherited || presentation.ContainsKey(member.Name)))
                {
                    if (inherited)
                    {
                        var meaning = await ReadGraphMemberMeaningAsync(owner, "", member.Name, graph.Contexts, budget, token)
                            .ConfigureAwait(false);
                        if (meaning != "https://www.w3.org/2019/wot/td#supportContact") { throw UnsupportedExtension(); }
                        var support = ReadInheritedSupport(member.Value, owner, declaredBase);
                        retainedBytes += Encoding.UTF8.GetByteCount(support);
                        budget.CheckResultBytes(retainedBytes);
                        presentation[member.Name] = WriteInheritedValue(writer => writer.WriteStringValue(support));
                    }
                    else { presentation[member.Name] = member.Value; }
                }
                else if (member.Name is "titles" or "descriptions")
                {
                    schemaCopy.MergeLocalizedMember(member, localizedPresentation);
                }
                else if (member.Name is "schemaDefinitions" or "uriVariables" &&
                    (inherited || namedSchemas.ContainsKey(member.Name)))
                {
                    if (!namedSchemas.TryGetValue(member.Name, out var schemas))
                    {
                        namedSchemas.Add(member.Name, schemas = new(StringComparer.Ordinal));
                    }
                    schemaCopy.ReadNamedSchemaMap(member, schemas, validateSchemas: inherited);
                    retainedBytes += Encoding.UTF8.GetByteCount(member.Value.GetRawText());
                    budget.CheckResultBytes(retainedBytes);
                }
                else if (member.Name == "forms" && (inherited || inheritedForms.ValueKind != JsonValueKind.Undefined))
                {
                    if (inheritedForms.ValueKind != JsonValueKind.Undefined)
                    {
                        throw FederationJson.Invalid("A Thing Model inheritance layer cannot replace inherited Thing-level forms.");
                    }
                    schemaCopy.CheckInheritableForms(member.Value);
                    inheritedForms = RebaseInheritedForms(owner, "/forms", member.Value, declaredBase, inheritedSecurity);
                }
                else if (inherited && member.Name is not ("@context" or "@type" or "id" or "version" or "links" or "base" or "securityDefinitions" or "security") &&
                    member.Name != optionalName && !layerMaps.Values.Any(map => map.Name == member.Name) &&
                    !(nestedOptional is { } location && member.NameEquals(location.Path[0]) &&
                        ContainsOnlyOptionalDeclaration(member.Value, location.Path, location.Name, 1, budget, token)))
                {
                    throw UnsupportedExtension();
                }
            }
            foreach (var (category, map) in layerMaps)
            {
                if (map.Name != category) { throw UnsupportedExtension(); }
                if (!maps.TryGetValue(category, out var entries)) { maps.Add(category, entries = new(StringComparer.Ordinal)); }
                foreach (var definition in map.Value.EnumerateObject())
                {
                    var pointer = ProjectionPointer(category, definition.Name, budget, token);
                    if (omitted.Contains(pointer)) { continue; }
                    var value = imports is not null && imports.TryGetValue((map.Name, definition.Name), out var imported)
                        ? imported : definition.Value;
                    budget.ChargeObject();
                    retainedBytes += (long)Encoding.UTF8.GetByteCount(pointer) +
                        Encoding.UTF8.GetByteCount(value.GetRawText());
                    budget.CheckResultBytes(retainedBytes);
                    if (!entries.TryGetValue(definition.Name, out var layers))
                    {
                        entries.Add(definition.Name, layers = []);
                    }
                    if (layers.Count == 0)
                    {
                        if (inherited)
                        {
                            CheckCopy(value, category);
                            if (value.TryGetProperty("forms", out var forms))
                            {
                                var rebased = RebaseInheritedForms(owner, pointer + "/forms", forms, declaredBase, inheritedSecurity);
                                if (!rebased.Equals(forms))
                                {
                                    var authored = value;
                                    value = WriteInheritedValue(writer =>
                                    {
                                        writer.WriteStartObject();
                                        foreach (var member in authored.EnumerateObject())
                                        {
                                            token.ThrowIfCancellationRequested();
                                            budget.ChargeWork(1L + member.Name.Length);
                                            if (member.Name == "forms")
                                            {
                                                writer.WritePropertyName(member.Name);
                                                rebased.WriteTo(writer);
                                            }
                                            else { member.WriteTo(writer); }
                                        }
                                        writer.WriteEndObject();
                                    });
                                }
                            }
                        }
                    }
                    else
                    {
                        var isProperty = category == "properties";
                        var inheritedType = isProperty ? PlainType(layers[0].Value) : null;
                        var declaredType = PlainType(value);
                        var overrideType = IsScalarPropertyType(inheritedType) && IsScalarPropertyType(declaredType)
                            ? declaredType : inheritedType;
                        CheckOverride(value, overrideType, isProperty);
                    }
                    layers.Add(new(category, definition.Name, pointer, owner, value));
                }
            }
        }
        if (inheritedSecurity.ValueKind != JsonValueKind.Undefined && !root.TryGetProperty("security", out _))
        {
            presentation.Add("security", inheritedSecurity);
        }

        if (maps.TryGetValue("properties", out var properties))
        {
            foreach (var layers in properties.Values)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (layers.Count == 1 && ReferenceEquals(layers[0].Model, model))
                {
                    continue;
                }
                var type = PlainType(layers[0].Value);
                if (IsScalarPropertyType(type))
                {
                    await ValidatePropertyLayersAsync(graph, layers, budget, token, validateScalarInheritance: true)
                        .ConfigureAwait(false);
                }
                else if (type == "array")
                {
                    (RegistryNumber? Min, RegistryNumber? Max) bounds = default;
                    var hasItems = false;
                    for (var index = 0; index < layers.Count; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        var definition = layers[index].Value;
                        bounds = schemaCopy.ReadArrayBounds(definition, bounds, mergePatch: false);
                        if (!definition.TryGetProperty("items", out var items)) { continue; }
                        if (hasItems)
                        {
                            throw FederationJson.Invalid("A Thing Model array inheritance override may only add a missing items schema.");
                        }
                        if (index != 0) { schemaCopy.CheckItems(items, 2); }
                        hasItems = true;
                    }
                }
            }
        }

        static string? PlainType(JsonElement definition) =>
            definition.ValueKind == JsonValueKind.Object && definition.TryGetProperty("type", out var type) &&
            type.ValueKind == JsonValueKind.String ? type.GetString() : null;

        void CheckCopy(JsonElement definition, string category)
        {
            if (category == "properties") { schemaCopy.CheckStructuredSchema(definition, 1, allowRouting: true); }
            else { schemaCopy.CheckInteraction(definition, category, allowRouting: true); }
        }

        JsonElement RebaseInheritedForms(WotCapturedDependencyNode owner, string pointer, JsonElement forms,
            Uri? declaredBase, JsonElement defaultSecurity)
        {
            var targets = new Dictionary<int, string>();
            var fillsSecurity = false;
            var index = 0;
            foreach (var form in forms.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (form.TryGetProperty("security", out var security))
                {
                    namedSchemas.TryGetValue("securityDefinitions", out var schemes);
                    schemaCopy.CheckSecurityReferences(security, schemes);
                }
                else if (defaultSecurity.ValueKind != JsonValueKind.Undefined)
                {
                    fillsSecurity = true;
                }
                var href = form.GetProperty("href");
                var authored = href.GetString()!;
                if (authored.Contains('{'))
                {
                    var declaringBase = declaredBase ??
                        WotJsonLdBaseResolver.JsonLdDocumentBase(owner.Document.Document, owner.DocumentUri, budget, token);
                    targets.Add(index, ResolveFormTemplate(authored, path => ResolveAgainstDeclaredBase(owner, path, declaringBase),
                        budget, token));
                }
                else if (UriSyntax.IsInternationalizedReference(authored, out var absolute) && !absolute)
                {
                    var formPointer = pointer + "/" + index.ToString(CultureInfo.InvariantCulture);
                    targets.Add(index, declaredBase is null
                        ? RebaseInheritedReference(owner, formPointer, "href", authored)
                        : ResolveAgainstDeclaredBase(owner, authored, declaredBase).OriginalString);
                }
                index++;
            }
            if (targets.Count == 0 && !fillsSecurity) { return forms; }
            return WriteInheritedValue(writer =>
            {
                writer.WriteStartArray();
                var position = 0;
                foreach (var form in forms.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    var targetChanged = targets.TryGetValue(position++, out var target);
                    var addSecurity = fillsSecurity && !form.TryGetProperty("security", out _);
                    if (!targetChanged && !addSecurity) { form.WriteTo(writer); continue; }
                    writer.WriteStartObject();
                    foreach (var member in form.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Name.Length);
                        if (targetChanged && member.Name == "href") { writer.WriteString(member.Name, target); }
                        else { member.WriteTo(writer); }
                    }
                    if (addSecurity)
                    {
                        writer.WritePropertyName("security");
                        defaultSecurity.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            });
        }

        void RebaseSecurityEndpoints(WotCapturedDependencyNode owner, JsonElement declaredSecurity,
            Dictionary<string, JsonElement> schemes, Uri? declaredBase)
        {
            foreach (var scheme in declaredSecurity.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + scheme.Name.Length);
                Dictionary<string, string>? replacements = null;
                foreach (var field in scheme.Value.EnumerateObject())
                {
                    if (field.Name is not ("proxy" or "authorization" or "token" or "refresh")) { continue; }
                    var endpoint = field.Value.GetString()!;
                    budget.ChargeWork(1L + endpoint.Length);
                    if (UriSyntax.IsInternationalizedReference(endpoint, out var absolute) && absolute) { continue; }
                    declaredBase ??= WotJsonLdBaseResolver.JsonLdDocumentBase(owner.Document.Document, owner.DocumentUri, budget, token);
                    replacements ??= new(StringComparer.Ordinal);
                    replacements.Add(field.Name, ResolveAgainstDeclaredBase(owner, endpoint, declaredBase).OriginalString);
                }
                if (replacements is null) { continue; }
                schemes[scheme.Name] = WriteInheritedValue(writer =>
                {
                    writer.WriteStartObject();
                    foreach (var field in scheme.Value.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + field.Name.Length);
                        if (replacements.TryGetValue(field.Name, out var target)) { writer.WriteString(field.Name, target); }
                        else { field.WriteTo(writer); }
                    }
                    writer.WriteEndObject();
                });
            }
        }

        JsonElement WriteInheritedValue(Action<Utf8JsonWriter> write)
        {
            try
            {
                return RegistryJson.Create(write, new()
                {
                    MaxBytes = budget.Limits.MaxResultBytes,
                    MaxDepth = budget.Limits.MaxJsonDepth
                }).RootElement;
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }

        void CheckOverride(JsonElement definition, string? type, bool isProperty)
        {
            if (definition.ValueKind != JsonValueKind.Object) { throw UnsupportedExtension(); }
            foreach (var member in definition.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + member.Name.Length);
                if (member is { Name: "title" or "description", Value.ValueKind: JsonValueKind.String } ||
                    member.Name is "titles" or "descriptions" or "uriVariables" ||
                    isProperty && member.Name is "oneOf" or "enum" or "const" ||
                    type == "array" && (member.Name is "minItems" or "maxItems" or "items" ||
                        member is { Name: "type", Value.ValueKind: JsonValueKind.String } && member.Value.GetString() == type) ||
                    type == "object" && (member.Name is "properties" or "required" ||
                        member is { Name: "type", Value.ValueKind: JsonValueKind.String } && member.Value.GetString() == type) ||
                    IsScalarPropertyType(type) && (member is { Name: "type", Value.ValueKind: JsonValueKind.String } &&
                        IsScalarPropertyType(member.Value.GetString()) ||
                        type == "string" && member is { Name: "minLength" or "maxLength", Value.ValueKind: JsonValueKind.Number } ||
                        type is "number" or "integer" && member is
                        {
                            Name: "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf",
                            Value.ValueKind: JsonValueKind.Number
                        }))
                {
                    continue;
                }
                throw UnsupportedExtension();
            }
        }

        void WriteDefinition(Utf8JsonWriter writer, List<WotCapturedThingModelAffordance> layers)
        {
            if (layers.Count == 1) { layers[0].Value.WriteTo(writer); return; }
            if (layers[0].Category == "properties" && !IsScalarPropertyType(PlainType(layers[0].Value)))
            {
                schemaCopy.CheckStructuredValues(layers.Select(static layer => layer.Value), mergePatch: false);
            }
            var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            Dictionary<string, Dictionary<string, JsonProperty>>? localizedMembers = null;
            Dictionary<string, JsonElement>? localVariables = null;
            var objectProperties = layers[0].Category == "properties" && PlainType(layers[0].Value) == "object"
                ? new Dictionary<string, JsonElement>(StringComparer.Ordinal) : null;
            HashSet<string>? required = null;
            for (var index = 0; index < layers.Count; index++)
            {
                foreach (var member in layers[index].Value.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + member.Name.Length);
                    if (member.Name is "titles" or "descriptions")
                    {
                        localizedMembers ??= new(StringComparer.Ordinal);
                        schemaCopy.MergeLocalizedMember(member, localizedMembers);
                        continue;
                    }
                    if (member.Name == "uriVariables")
                    {
                        localVariables ??= new(StringComparer.Ordinal);
                        schemaCopy.ReadNamedSchemaMap(member, localVariables, validateSchemas: index != 0);
                    }
                    if (index != 0 && layers[0].Category == "properties" && member.Name == "oneOf")
                    {
                        if (members.ContainsKey(member.Name))
                        {
                            throw FederationJson.Invalid("A Thing Model inheritance override cannot replace inherited oneOf alternatives.");
                        }
                        schemaCopy.CheckAlternatives(member.Value, 2);
                    }
                    if (objectProperties is not null)
                    {
                        if (member.Name == "properties")
                        {
                            if (member.Value.ValueKind != JsonValueKind.Object)
                            {
                                throw FederationJson.Invalid("A Thing Model object inheritance override cannot remove its properties map.");
                            }
                            foreach (var property in member.Value.EnumerateObject())
                            {
                                token.ThrowIfCancellationRequested();
                                budget.ChargeWork(1L + property.Name.Length);
                                if (!objectProperties.TryAdd(property.Name, property.Value))
                                {
                                    throw FederationJson.Invalid("A Thing Model object inheritance override may only add new property schemas.");
                                }
                                if (index != 0) { schemaCopy.CheckStructuredSchema(property.Value, 2); }
                            }
                        }
                        else if (member.Name == "required")
                        {
                            var nextRequired = schemaCopy.ReadRequiredNames(member.Value);
                            if (required is not null)
                            {
                                budget.ChargeWork(required.Count);
                                if (!required.IsSubsetOf(nextRequired))
                                {
                                    throw FederationJson.Invalid("A Thing Model object inheritance override removes an inherited required property.");
                                }
                            }
                            required = nextRequired;
                        }
                    }
                    members[member.Name] = member.Value;
                }
            }
            writer.WriteStartObject();
            foreach (var (member, value) in members)
            {
                writer.WritePropertyName(member);
                var nested = member switch { "properties" => objectProperties, "uriVariables" => localVariables, _ => null };
                if (nested is not null)
                {
                    writer.WriteStartObject();
                    foreach (var (name, schema) in nested)
                    {
                        token.ThrowIfCancellationRequested();
                        writer.WritePropertyName(name);
                        schema.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                else { value.WriteTo(writer); }
            }
            if (localizedMembers is not null) { WriteLocalizedMembers(writer, localizedMembers); }
            writer.WriteEndObject();
        }

        void WriteLocalizedMembers(Utf8JsonWriter writer, Dictionary<string, Dictionary<string, JsonProperty>> maps)
        {
            foreach (var (member, texts) in maps)
            {
                writer.WriteStartObject(member);
                foreach (var text in texts.Values)
                {
                    token.ThrowIfCancellationRequested();
                    text.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
        }

        var optionalMember = ReadModelOptionalMember(model);
        RegistryJson combined;
        try
        {
            var optionalName = optionalMember is { SourcePointer.Length: 0 } directMember ? directMember.Name : null;
            combined = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in root.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    if (member.Name == optionalName || presentation.ContainsKey(member.Name) ||
                        localizedPresentation.ContainsKey(member.Name) || namedSchemas.ContainsKey(member.Name) ||
                        maps.ContainsKey(member.Name))
                    {
                        continue;
                    }
                    if (member.Name != "links") { member.WriteTo(writer); continue; }
                    var ordinaryLinks = member.Value.EnumerateArray().Where((link, index) =>
                        compositionLinks?.Contains(index) != true &&
                        (!link.TryGetProperty("rel", out var rel) || rel.ValueKind != JsonValueKind.String ||
                            rel.GetString() != "tm:extends"));
                    if (inheritedLinks.Count == 0 && !ordinaryLinks.Any()) { continue; }
                    writer.WriteStartArray(member.Name);
                    foreach (var (authored, href, anchor) in inheritedLinks)
                    {
                        token.ThrowIfCancellationRequested();
                        writer.WriteStartObject();
                        foreach (var field in authored.EnumerateObject())
                        {
                            if (field.Name == "href") { writer.WriteString(field.Name, href); }
                            else if (field.Name == "anchor") { writer.WriteString(field.Name, anchor); }
                            else { field.WriteTo(writer); }
                        }
                        writer.WriteEndObject();
                    }
                    foreach (var link in ordinaryLinks) { token.ThrowIfCancellationRequested(); link.WriteTo(writer); }
                    writer.WriteEndArray();
                }
                foreach (var (name, value) in presentation)
                {
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
                WriteLocalizedMembers(writer, localizedPresentation);
                if (inheritedForms.ValueKind != JsonValueKind.Undefined)
                {
                    writer.WritePropertyName("forms");
                    inheritedForms.WriteTo(writer);
                }
                foreach (var (member, schemas) in namedSchemas)
                {
                    writer.WriteStartObject(member);
                    foreach (var (name, schema) in schemas)
                    {
                        token.ThrowIfCancellationRequested();
                        writer.WritePropertyName(name);
                        schema.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                foreach (var (category, entries) in maps)
                {
                    writer.WriteStartObject(category);
                    foreach (var (name, layers) in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        writer.WritePropertyName(name);
                        WriteDefinition(writer, layers);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }, new() { MaxBytes = budget.Limits.MaxResultBytes, MaxDepth = budget.Limits.MaxJsonDepth });
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        return WotThingModelTemplate.SubstitutePlaceholders(combined.RootElement, instanceValues, budget, typeMarkers,
            null, optionalMember is { SourcePointer.Length: > 0 } ? OptionalTemplateLocation(optionalMember, budget, token) : null,
            null, token, contexts, maxOutputBytes);

        void CheckCompositionLinks(WotCapturedDependencyNode owner, JsonElement document, bool inherited,
            HashSet<int>? consumed, Uri? declaredBase)
        {
            var extension = owner.Inventory.Links.SingleOrDefault(static link => link.Operator == "tm:extends");
            if (!document.TryGetProperty("links", out var links))
            {
                if (extension is not null) { throw UnsupportedExtension(); }
                return;
            }
            if (links.ValueKind != JsonValueKind.Array) { throw UnsupportedExtension(); }
            var linkIndex = 0;
            var found = false;
            foreach (var link in links.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (link.ValueKind != JsonValueKind.Object) { throw UnsupportedExtension(); }
                if (link.TryGetProperty("rel", out var rel) && rel.ValueKind == JsonValueKind.String &&
                    rel.GetString() == "tm:extends")
                {
                    if (extension?.SourcePointer != "/links/" + linkIndex.ToString(CultureInfo.InvariantCulture))
                    {
                        throw UnsupportedExtension();
                    }
                    found = true;
                }
                else if (inherited && consumed?.Contains(linkIndex) != true)
                {
                    if (!link.TryGetProperty("href", out var href)) { throw UnsupportedExtension(); }
                    foreach (var member in link.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Name.Length);
                        if (member.Name is "href" or "anchor" || member.Name is "rel" or "type" or "sizes" &&
                            member.Value.ValueKind == JsonValueKind.String)
                        {
                            continue;
                        }
                        if (member.Name == "hreflang" && (member.Value.ValueKind == JsonValueKind.Array
                            ? member.Value.EnumerateArray().All(IsPortableLinkLanguage) : IsPortableLinkLanguage(member.Value)))
                        {
                            continue;
                        }
                        throw UnsupportedExtension();
                    }
                    var pointer = "/links/" + linkIndex.ToString(CultureInfo.InvariantCulture);
                    var target = RebaseInheritedLinkReference(owner, pointer, "href", href, declaredBase);
                    var anchor = link.TryGetProperty("anchor", out var authoredAnchor)
                        ? RebaseInheritedLinkReference(owner, pointer, "anchor", authoredAnchor, declaredBase) : null;
                    budget.ChargeObject();
                    retainedBytes += (long)Encoding.UTF8.GetByteCount(link.GetRawText()) + Encoding.UTF8.GetByteCount(target) +
                        (anchor is null ? 0 : Encoding.UTF8.GetByteCount(anchor));
                    budget.CheckResultBytes(retainedBytes);
                    inheritedLinks.Add((link, target, anchor));
                }
                linkIndex++;
            }
            if (extension is not null && !found) { throw UnsupportedExtension(); }
        }

        string RebaseInheritedLinkReference(WotCapturedDependencyNode owner,
            string pointer, string member, JsonElement value, Uri? declaredBase)
        {
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } address) { throw UnsupportedExtension(); }
            budget.ChargeWork(1L + address.Length);
            if (!UriSyntax.IsInternationalizedReference(address, out var absolute) ||
                DocumentUriReference.HasAuthoredUserInfo(address))
            {
                throw FederationJson.Invalid("An inherited Web Link requires a valid reference without user information.");
            }
            if (absolute) { return address; }
            if (declaredBase is not null)
            {
                budget.ChargeWork(owner.Inventory.Links.Count);
                if (owner.Inventory.Links.Any(link => link.SourcePointer == pointer))
                {
                    throw UnsupportedExtension();
                }
                return ResolveAgainstDeclaredBase(owner, address, declaredBase).OriginalString;
            }
            return RebaseInheritedReference(owner, pointer, member, address);
        }

        Uri ResolveAgainstDeclaredBase(WotCapturedDependencyNode owner, string reference, Uri declaredBase)
        {
            budget.ChargeWork(1L + reference.Length + declaredBase.OriginalString.Length);
            var target = WotReferenceUriResolver.Resolve(reference, declaredBase, owner.DocumentUri);
            return FederationJson.AbsoluteUri(DocumentUriReference.Serialize(target.DocumentUri) + target.Fragment);
        }

        string ReadInheritedSupport(JsonElement value, WotCapturedDependencyNode owner, Uri? declaredBase)
        {
            var support = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            budget.ChargeWork(1L + (support?.Length ?? 0));
            if (string.IsNullOrEmpty(support) || !UriSyntax.IsInternationalizedReference(support, out var absolute) ||
                DocumentUriReference.HasAuthoredUserInfo(support))
            {
                throw FederationJson.Invalid("An inherited Thing Model support URI must be a nonempty reference without user information.");
            }
            if (absolute) { return support; }
            var baseUri = declaredBase ?? WotJsonLdBaseResolver.JsonLdDocumentBase(owner.Document.Document, owner.DocumentUri, budget, token);
            return ResolveAgainstDeclaredBase(owner, support, baseUri).OriginalString;
        }

        string RebaseInheritedReference(WotCapturedDependencyNode owner, string pointer,
            string member, string address)
        {
            var target = WotJsonLdBaseResolver.ResolveCapturedExpandedReference(owner.Document.Document, pointer,
                member, address, owner.DocumentUri, graph.Contexts, budget, token);
            return DocumentUriReference.Serialize(target.DocumentUri) + target.Fragment;
        }

        bool IsPortableLinkLanguage(JsonElement value)
        {
            token.ThrowIfCancellationRequested();
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } language) { return false; }
            budget.ChargeWork(1L + language.Length);
            return WotLanguageTag.IsWellFormed(language);
        }

        static FederationException UnsupportedExtension() => new(FederationErrorCode.UnsupportedOperation,
            "Partial Thing Description preparation requires matching ordered context entries and type terms, and supports only context-free inheritance and bounded affordance overrides.");
    }

    private static async ValueTask<IReadOnlyList<string>?> PrepareAffordanceImportsAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode model, JsonElement root, HashSet<string> typeMarkers,
        Dictionary<(string Map, string Name), JsonElement> changes,
        HashSet<string> omittedPointers, Dictionary<string, JsonProperty>? knownMaps, HashSet<WotCapturedDependencyNode> protectedModels,
        FederationReadBudget budget, CancellationToken token)
    {
        var schemaCopy = new PartialSchemaCopy(budget, UnsupportedImport, "import", token);
        var references = model.Inventory.OrdinaryReferences.Where(reference =>
        {
            token.ThrowIfCancellationRequested();
            var pointer = reference.SourcePointer;
            budget.ChargeWork(1L + pointer.Length);
            return !omittedPointers.Contains(AffordancePointer(pointer));
        }).ToArray();
        if (references.Length == 0) { return null; }
        var maps = knownMaps ?? await ReadGraphAffordanceMapsAsync(model, root, graph.Contexts, budget, token)
            .ConfigureAwait(false);
        var pointers = new Dictionary<string, (string Category, string Map, string Name)>(StringComparer.Ordinal);
        foreach (var (category, map) in maps)
        {
            foreach (var member in map.Value.EnumerateObject())
            {
                pointers.Add(ProjectionPointer(map.Name, member.Name, budget, token), (category, map.Name, member.Name));
            }
        }
        var sourcePointers = new HashSet<string>(StringComparer.Ordinal);
        var nestedReferenceOwners = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reference in model.Inventory.OrdinaryReferences)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + reference.SourcePointer.Length);
            var owner = AffordancePointer(reference.SourcePointer);
            if (owner.Length < reference.SourcePointer.Length) { nestedReferenceOwners.Add(owner); }
            if (reference.Operator == "tm:ref" && reference.Target.Fragment is { } fragment &&
                pointers.TryGetValue(reference.SourcePointer, out var source) &&
                (!reference.Target.IsDocumentLocal ||
                    pointers.TryGetValue(DecodeFragment(fragment, budget, token), out var target) && target.Category == source.Category))
            {
                sourcePointers.Add(reference.SourcePointer);
            }
        }
        IReadOnlyList<string>? sourceContexts = null;
        IReadOnlyList<string>? sourceTypes = null;
        long retainedBytes = 0;
        foreach (var reference in references)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + reference.SourcePointer.Length);
            if (!sourcePointers.Contains(reference.SourcePointer)) { throw UnsupportedImport(); }
            var source = pointers[reference.SourcePointer];
            var isProperty = source.Category == "properties";
            var overlay = await OverlayGraphThingModelReferenceAsync(graph, model, reference.SourcePointer,
                reference.PropertyName, budget, token).ConfigureAwait(false);
            var terminal = overlay.Definitions[^1].Definition.Value;
            var crossesDocuments = overlay.Definitions.Any(layer => !ReferenceEquals(layer.Node, model));
            if (!reference.Target.IsDocumentLocal && !crossesDocuments)
            {
                throw UnsupportedImport();
            }
            var schemaType = isProperty && terminal.TryGetProperty("type", out var terminalType) &&
                terminalType.ValueKind == JsonValueKind.String ? terminalType.GetString() : null;
            var inheritedAlternatives = isProperty && terminal.TryGetProperty("oneOf", out _);
            var hasAlternatives = inheritedAlternatives;
            var copyOnly = !isProperty || schemaType is "object" or "array" ||
                (inheritedAlternatives && !IsScalarPropertyType(schemaType)) ||
                !overlay.Value.RootElement.TryGetProperty("type", out _);
            foreach (var layer in overlay.Definitions)
            {
                if (layer.Node.Document.RetainedPolicySource is not null) { protectedModels.Add(layer.Node); }
                if (!ReferenceEquals(layer.Node, model))
                {
                    await ValidateExternalCopyAsync(layer, source.Category, source.Map).ConfigureAwait(false);
                }
                else if (!pointers.TryGetValue(layer.DefinitionPointer, out var mapped) || mapped.Category != source.Category ||
                    (layer.ReferencePropertyName is not null && !sourcePointers.Contains(layer.DefinitionPointer)) ||
                    ((copyOnly || crossesDocuments || inheritedAlternatives) &&
                        nestedReferenceOwners.Contains(layer.DefinitionPointer)))
                {
                    throw UnsupportedImport();
                }
                if (copyOnly && layer.ReferencePropertyName is null)
                {
                    if (isProperty) { schemaCopy.CheckStructuredSchema(layer.Definition.Value, 1); }
                    else { schemaCopy.CheckInteraction(layer.Definition.Value, source.Category); }
                    continue;
                }
                foreach (var member in layer.Definition.Value.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + member.Name.Length);
                    if (member.Name == layer.ReferencePropertyName ||
                        layer.Node.Inventory.FloorMembers.Contains((layer.DefinitionPointer, member.Name))) { continue; }
                    if (isProperty && member.Name == "oneOf")
                    {
                        if (layer.ReferencePropertyName is not null && hasAlternatives)
                        {
                            throw FederationJson.Invalid("A Thing Model import cannot replace inherited oneOf alternatives.");
                        }
                        if (ReferenceEquals(layer.Node, model) && nestedReferenceOwners.Contains(layer.DefinitionPointer))
                        {
                            throw UnsupportedImport();
                        }
                        schemaCopy.CheckAlternatives(member.Value, 2);
                        hasAlternatives = true;
                        continue;
                    }
                    if (copyOnly)
                    {
                        if (isProperty && member.Name is "enum" or "const") { continue; }
                        if (schemaType == "array" && member.Name is "minItems" or "maxItems" or "items") { continue; }
                        if (schemaType == "object" && member.Name is "required" or "properties") { continue; }
                        if (member.Name is "title" or "description" &&
                            member.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null) { continue; }
                        if (member.Name is not ("titles" or "descriptions")) { throw UnsupportedImport(); }
                    }
                    if (member.Name == "type" && member.Value.ValueKind == JsonValueKind.String &&
                        IsScalarPropertyType(member.Value.GetString())) { continue; }
                    if (member.Name is "enum" or "const" or "pattern" or "format") { continue; }
                    if (member.Name is "contentEncoding" or "contentMediaType")
                    {
                        if (member.Value.ValueKind != JsonValueKind.String &&
                            !(layer.ReferencePropertyName is not null && member.Value.ValueKind == JsonValueKind.Null))
                        {
                            throw FederationJson.Invalid($"A scalar property {member.Name} must be a string.");
                        }
                        continue;
                    }
                    if (member.Name is "titles" or "descriptions")
                    {
                        schemaCopy.CheckLocalizedMember(member.Value, layer.ReferencePropertyName is not null);
                        continue;
                    }
                    if (member.Name is not ("title" or "description" or "unit" or "default" or "minimum" or "maximum" or "multipleOf" or
                        "exclusiveMinimum" or "exclusiveMaximum" or "minLength" or "maxLength" or
                        "readOnly" or "writeOnly" or "observable") ||
                        member.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        throw UnsupportedImport();
                    }
                }
            }
            if (!copyOnly)
            {
                ValidateScalarImportConstraints(overlay.Definitions, budget, token);
                await ValidatePropertyLayersAsync(graph, Enumerable.Reverse(overlay.Definitions).Select(layer =>
                    new WotCapturedThingModelAffordance("properties", source.Name, layer.DefinitionPointer, layer.Node,
                        layer.Definition.Value)), budget, token, numericMergePatch: true).ConfigureAwait(false);
            }
            else if (schemaType == "array")
            {
                CheckArrayImportConstraints(overlay.Definitions, overlay.Value.RootElement);
            }
            else if (schemaType == "object")
            {
                CheckObjectImportRequirements(overlay.Definitions, overlay.Value.RootElement);
            }
            if (copyOnly && isProperty)
            {
                schemaCopy.CheckStructuredValues(Enumerable.Reverse(overlay.Definitions).Select(static layer => layer.Definition.Value),
                    mergePatch: true, overlay.Value.RootElement);
            }
            retainedBytes += Encoding.UTF8.GetByteCount(overlay.Value.RootElement.GetRawText());
            budget.CheckResultBytes(retainedBytes);
            changes.Add((source.Map, source.Name), overlay.Value.RootElement);
        }
        return sourceContexts;

        void CheckObjectImportRequirements(IReadOnlyList<WotThingModelOverlayDefinition> layers, JsonElement effective)
        {
            HashSet<string>? inherited = null;
            var defined = new HashSet<string>(StringComparer.Ordinal);
            var added = new List<string>();
            for (var index = layers.Count - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                var layer = layers[index];
                if (layer.Definition.Value.TryGetProperty("properties", out var map))
                {
                    if (map.ValueKind != JsonValueKind.Object)
                    {
                        throw FederationJson.Invalid("A structured Thing Model import cannot remove its properties map.");
                    }
                    foreach (var member in map.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Name.Length);
                        if (!defined.Add(member.Name) || member.Value.ValueKind != JsonValueKind.Object)
                        {
                            throw FederationJson.Invalid("A structured Thing Model import may only add new property schemas.");
                        }
                        if (layer.ReferencePropertyName is not null) { added.Add(member.Name); }
                    }
                }
                if (!layer.Definition.Value.TryGetProperty("required", out var value)) { continue; }
                var names = layer.ReferencePropertyName is not null && value.ValueKind == JsonValueKind.Null
                    ? null : schemaCopy.ReadRequiredNames(value);
                if (inherited is { Count: > 0 })
                {
                    budget.ChargeWork(inherited.Count);
                    if (names is null || !inherited.IsSubsetOf(names))
                    {
                        throw FederationJson.Invalid("A structured Thing Model import removes an inherited required property.");
                    }
                }
                inherited = names;
            }
            if (added.Count == 0) { return; }
            var effectiveMap = effective.GetProperty("properties");
            foreach (var name in added)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length);
                schemaCopy.CheckStructuredSchema(effectiveMap.GetProperty(name), 2);
            }
        }

        void CheckArrayImportConstraints(IReadOnlyList<WotThingModelOverlayDefinition> layers, JsonElement effective)
        {
            (RegistryNumber? Min, RegistryNumber? Max) bounds = default;
            var hasItems = false;
            var addedItems = false;
            for (var index = layers.Count - 1; index >= 0; index--)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                var layer = layers[index];
                if (layer.Definition.Value.TryGetProperty("items", out var items))
                {
                    if (layer.ReferencePropertyName is not null)
                    {
                        if (hasItems || items.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                        {
                            throw FederationJson.Invalid("A structured Thing Model import may only add a missing items schema.");
                        }
                        addedItems = true;
                    }
                    hasItems = true;
                }
                bounds = schemaCopy.ReadArrayBounds(layer.Definition.Value, bounds, layer.ReferencePropertyName is not null);
            }
            if (addedItems) { schemaCopy.CheckItems(effective.GetProperty("items"), 2); }
        }

        async ValueTask ValidateExternalCopyAsync(WotThingModelOverlayDefinition target, string category, string mapName)
        {
            RequireCapturedThingModel(graph, target.Node, budget);
            budget.ChargeWork(target.Node.Inventory.Links.Count);
            if (target.Node.Inventory.ProjectionSources.Count != 0 ||
                target.Node.Inventory.Links.Any(static link => link.Operator is "tm:extends" or "tm:submodel" or "td:extends" or "td:subthing"))
            {
                throw UnsupportedImport();
            }
            var targetRoot = await ParseAcquiredDocumentAsync(target.Node.Document, budget, token).ConfigureAwait(false);
            sourceTypes ??= ReadPartialCompositionTerms(root, modelTypes: true, typeMarkers, budget, token) ?? throw UnsupportedImport();
            sourceContexts ??= ReadPartialCompositionTerms(root, modelTypes: false, null, budget, token,
                () => WotJsonLdBaseResolver.JsonLdDocumentBase(model.Document.Document, model.DocumentUri, budget, token))
                ?? throw UnsupportedImport();
            if (ReadPartialCompositionTerms(targetRoot, modelTypes: false, null, budget, token,
                    () => WotJsonLdBaseResolver.JsonLdDocumentBase(target.Node.Document.Document, target.Node.DocumentUri, budget, token)) is not { } targetContexts ||
                !HasCompatibleCompositionContexts(sourceContexts, targetContexts, graph.Contexts, budget, token) ||
                !sourceTypes.Contains(CompositionThingModelMarker) ||
                !HasCompatibleCompositionTypes(graph, target.Node, targetRoot, sourceTypes, typeMarkers, budget, token))
            {
                throw UnsupportedImport();
            }
            var targetMaps = await ReadGraphAffordanceMapsAsync(target.Node, targetRoot, graph.Contexts, budget, token)
                .ConfigureAwait(false);
            if (!targetMaps.TryGetValue(category, out var targetMap) || targetMap.Name != mapName ||
                !targetMap.Value.EnumerateObject().Any(member =>
                    ProjectionPointer(targetMap.Name, member.Name, budget, token) == target.DefinitionPointer))
            {
                throw UnsupportedImport();
            }
            foreach (var nested in target.Node.Inventory.OrdinaryReferences)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + nested.SourcePointer.Length);
                if (nested.SourcePointer != target.DefinitionPointer &&
                    AffordancePointer(nested.SourcePointer) == target.DefinitionPointer) { throw UnsupportedImport(); }
            }
        }

        static string AffordancePointer(string pointer)
        {
            var mapEnd = pointer.Length == 0 ? -1 : pointer.IndexOf('/', 1);
            var memberEnd = mapEnd < 0 ? -1 : pointer.IndexOf('/', mapEnd + 1);
            return memberEnd < 0 ? pointer : pointer[..memberEnd];
        }

        static FederationException UnsupportedImport() => new(FederationErrorCode.UnsupportedOperation,
            "Partial Thing Description preparation supports only same-map imports with supported affordance overrides. Cross-document imports require matching context entries and type terms.");
    }

    private sealed class PartialSchemaCopy(FederationReadBudget budget, Func<FederationException> unsupported,
        string operation, CancellationToken token)
    {
        public void CheckInteraction(JsonElement affordance, string category, bool allowRouting = false)
        {
            if (affordance.ValueKind != JsonValueKind.Object) { throw unsupported(); }
            foreach (var member in affordance.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + member.Name.Length);
                if (member.Name is "title" or "description" && member.Value.ValueKind == JsonValueKind.String) { continue; }
                if (allowRouting && member.Name == "forms")
                {
                    CheckInheritableForms(member.Value);
                    continue;
                }
                if (allowRouting && member.Name == "uriVariables")
                {
                    ReadNamedSchemaMap(member, null, validateSchemas: true);
                    continue;
                }
                if (member.Name is "titles" or "descriptions")
                {
                    CheckLocalizedMember(member.Value, patch: false);
                    continue;
                }
                if (category == "actions" && member.Name is "safe" or "idempotent" or "synchronous")
                {
                    if (member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw FederationJson.Invalid($"A Thing Model action {member.Name} must be Boolean.");
                    }
                    continue;
                }
                if (category == "actions" ? member.Name is "input" or "output" :
                    member.Name is "subscription" or "data" or "dataResponse" or "cancellation")
                {
                    CheckStructuredSchema(member.Value, 2);
                    continue;
                }
                throw unsupported();
            }
        }

        public void CheckStructuredSchema(JsonElement schema, int depth, bool scalarOnly = false, bool allowRouting = false)
        {
            token.ThrowIfCancellationRequested();
            budget.CheckDepth(depth);
            if (schema.ValueKind != JsonValueKind.Object)
            {
                throw unsupported();
            }
            string? type = null;
            if (schema.TryGetProperty("type", out var declared))
            {
                if (declared.ValueKind != JsonValueKind.String || declared.GetString() is not
                    ("object" or "array" or "number" or "integer" or "boolean" or "string" or "null"))
                {
                    throw unsupported();
                }
                type = declared.GetString();
                if (scalarOnly && type is "object" or "array")
                {
                    throw FederationJson.Invalid("An inherited Thing Model URI variable cannot use a non-scalar DataSchema type.");
                }
            }
            var scalar = IsScalarPropertyType(type);
            foreach (var member in schema.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + member.Name.Length);
                if (member.Name == "type" || member.Name is "title" or "description" &&
                    member.Value.ValueKind == JsonValueKind.String) { continue; }
                if (allowRouting && member.Name == "forms")
                {
                    CheckInheritableForms(member.Value);
                    continue;
                }
                if (allowRouting && member.Name == "uriVariables")
                {
                    ReadNamedSchemaMap(member, null, validateSchemas: true);
                    continue;
                }
                if (member.Name is "titles" or "descriptions")
                {
                    CheckLocalizedMember(member.Value, patch: false);
                    continue;
                }
                if (member.Name is "readOnly" or "writeOnly" || (depth == 1 && member.Name == "observable"))
                {
                    if (member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw FederationJson.Invalid($"A structured Thing Model {operation} {member.Name} must be Boolean.");
                    }
                    continue;
                }
                if (member.Name is "unit" or "format" || type == "string" &&
                    member.Name is "pattern" or "contentEncoding" or "contentMediaType")
                {
                    if (member.Value.ValueKind != JsonValueKind.String)
                    {
                        throw FederationJson.Invalid($"A structured Thing Model {operation} {member.Name} must be a string.");
                    }
                    continue;
                }
                if (member.Name == "enum")
                {
                    if (member.Value.ValueKind != JsonValueKind.Array)
                    {
                        throw FederationJson.Invalid($"A structured Thing Model {operation} enum must be an array.");
                    }
                    continue;
                }
                if (member.Name == "const" || member.Name == "default" && (!scalar ||
                    member.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)))
                {
                    continue;
                }
                if (member.Name == "properties" && type == "object" && member.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in member.Value.EnumerateObject())
                    {
                        budget.ChargeWork(1L + property.Name.Length);
                        CheckStructuredSchema(property.Value, depth + 1);
                    }
                    continue;
                }
                if (member.Name == "items" && type == "array")
                {
                    CheckItems(member.Value, depth + 1);
                    continue;
                }
                if (member.Name == "oneOf")
                {
                    CheckAlternatives(member.Value, depth + 1, scalarOnly);
                    continue;
                }
                if (member.Name == "required" && type == "object")
                {
                    _ = ReadRequiredNames(member.Value);
                    continue;
                }
                if ((type == "array" && member.Name is "minItems" or "maxItems") ||
                    (type == "string" && member.Name is "minLength" or "maxLength"))
                {
                    _ = ReadUnsignedBound(member.Value, member.Name);
                    continue;
                }
                if (type is "number" or "integer" && member.Name is
                    "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf")
                {
                    if (member.Value.ValueKind != JsonValueKind.Number)
                    {
                        throw FederationJson.Invalid($"A structured Thing Model {operation} {member.Name} must be a number.");
                    }
                    var value = ReadNumber(member.Value);
                    if ((type == "integer" && !value.IsInteger) ||
                        (member.Name == "multipleOf" && value.Significand.Sign <= 0))
                    {
                        throw FederationJson.Invalid($"A structured Thing Model {operation} {member.Name} has an invalid numeric value.");
                    }
                    continue;
                }
                throw unsupported();
            }
            if (scalar && (schema.TryGetProperty("enum", out _) || schema.TryGetProperty("const", out _)))
            {
                _ = ReadScalarValueSet(schema, default, inheritUnmentioned: false, mergePatch: false,
                    "", budget, token);
            }
        }

        public void CheckAlternatives(JsonElement alternatives, int depth, bool scalarOnly = false)
        {
            if (alternatives.ValueKind != JsonValueKind.Array || alternatives.GetArrayLength() == 0)
            {
                throw FederationJson.Invalid($"A structured Thing Model {operation} oneOf must be a nonempty array of DataSchemas.");
            }
            foreach (var alternative in alternatives.EnumerateArray())
            {
                CheckStructuredSchema(alternative, depth, scalarOnly);
            }
        }

        public void CheckInheritableForms(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0) { throw unsupported(); }
            foreach (var form in value.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (form.ValueKind != JsonValueKind.Object || !form.TryGetProperty("href", out var href) ||
                    href.ValueKind != JsonValueKind.String)
                {
                    throw unsupported();
                }
                var target = href.GetString()!;
                budget.ChargeWork(target.Length);
                if ((!UriSyntax.IsInternationalizedReference(target, out _) && !UriSyntax.IsTemplate(target)) ||
                    DocumentUriReference.HasAuthoredUserInfo(target))
                {
                    throw unsupported();
                }
                foreach (var member in form.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + member.Name.Length);
                    if (member.Name == "href" || member.Name is "contentType" or "contentCoding" or "subprotocol" or "op" &&
                        member.Value.ValueKind == JsonValueKind.String)
                    {
                        continue;
                    }
                    if (member.Name == "response")
                    {
                        CheckResponse(member.Value, additional: false);
                        continue;
                    }
                    if (member.Name == "security") { continue; }
                    if (member.Name == "scopes")
                    {
                        CheckSecurityScopes(member.Value, "form");
                        continue;
                    }
                    if (member.Name == "additionalResponses" && member.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var response in member.Value.EnumerateArray()) { CheckResponse(response, additional: true); }
                        continue;
                    }
                    if (member.Name != "op" || member.Value.ValueKind != JsonValueKind.Array || member.Value.GetArrayLength() == 0)
                    {
                        throw unsupported();
                    }
                    foreach (var op in member.Value.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork();
                        if (op.ValueKind != JsonValueKind.String) { throw unsupported(); }
                    }
                }
            }

            void CheckResponse(JsonElement response, bool additional)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (response.ValueKind != JsonValueKind.Object || !additional && !response.TryGetProperty("contentType", out _))
                {
                    throw unsupported();
                }
                foreach (var field in response.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + field.Name.Length);
                    if (field is { Name: "contentType", Value.ValueKind: JsonValueKind.String } ||
                        additional && (field is { Name: "schema", Value.ValueKind: JsonValueKind.String } ||
                            field is { Name: "success", Value.ValueKind: JsonValueKind.True or JsonValueKind.False }))
                    {
                        continue;
                    }
                    throw unsupported();
                }
            }
        }

        public void ReadNamedSchemaMap(JsonProperty member, Dictionary<string, JsonElement>? entries, bool validateSchemas)
        {
            if (member.Value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid($"A Thing Model {member.Name} member must be a map of DataSchemas.");
            }
            foreach (var schema in member.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + schema.Name.Length);
                budget.ChargeObject();
                if (entries is not null && !entries.TryAdd(schema.Name, schema.Value))
                {
                    throw FederationJson.Invalid($"A Thing Model inheritance layer cannot replace an inherited {member.Name} entry.");
                }
                if (validateSchemas) { CheckStructuredSchema(schema.Value, 1, scalarOnly: member.Name == "uriVariables"); }
            }
        }

        public void ReadSecurityDefinitions(JsonElement value, Dictionary<string, JsonElement> schemes, bool validatePortable)
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A Thing Model securityDefinitions member must be a map of SecuritySchemes.");
            }
            var combos = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var entry in value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + entry.Name.Length);
                budget.ChargeObject();
                if (validatePortable)
                {
                    if (entry.Name.Length == 0 || entry.Value.ValueKind != JsonValueKind.Object ||
                        !entry.Value.TryGetProperty("scheme", out var scheme) || scheme.ValueKind != JsonValueKind.String ||
                        scheme.GetString() is not ("nosec" or "basic" or "digest" or "apikey" or "bearer" or "psk" or "combo" or "oauth2"))
                    {
                        throw unsupported();
                    }
                    var kind = scheme.GetString();
                    var combo = kind == "combo";
                    if (combo)
                    {
                        var hasOne = entry.Value.TryGetProperty("oneOf", out var one);
                        var hasAll = entry.Value.TryGetProperty("allOf", out var all);
                        var list = hasOne ? one : all;
                        if (hasOne == hasAll || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() < 2)
                        {
                            throw FederationJson.Invalid("A combo security scheme requires one list of at least two dependencies.");
                        }
                        combos.Add(entry.Name, list);
                    }
                    foreach (var field in entry.Value.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + field.Name.Length);
                        if (field.Name == "descriptions") { CheckLocalizedMember(field.Value, patch: false); continue; }
                        if (combo && field.Name is "oneOf" or "allOf") { continue; }
                        if (field.Name == "proxy" || kind == "bearer" && field.Name == "authorization" ||
                            kind == "oauth2" && field.Name is "authorization" or "token" or "refresh")
                        {
                            if (field.Value.ValueKind != JsonValueKind.String ||
                                field.Value.GetString() is not { Length: > 0 } endpoint ||
                                !UriSyntax.IsInternationalizedReference(endpoint, out _) ||
                                DocumentUriReference.HasAuthoredUserInfo(endpoint))
                            {
                                throw FederationJson.Invalid("An inherited security endpoint must be a valid URI reference without user information.");
                            }
                            budget.ChargeWork(endpoint.Length);
                            continue;
                        }
                        if (kind == "oauth2" && field.Name == "scopes")
                        {
                            CheckSecurityScopes(field.Value, "OAuth2 security scheme");
                            continue;
                        }
                        if (kind == "oauth2" && field is { Name: "flow", Value.ValueKind: JsonValueKind.String }) { continue; }
                        if (field.Name is not ("scheme" or "in" or "name" or "qop" or "alg" or "format" or "identity" or "description") ||
                            field.Value.ValueKind != JsonValueKind.String)
                        {
                            throw unsupported();
                        }
                    }
                }
                if (!schemes.TryAdd(entry.Name, entry.Value))
                {
                    throw FederationJson.Invalid("A Thing Model inheritance layer cannot replace an inherited securityDefinitions entry.");
                }
            }
            if (combos.Count == 0) { return; }
            var dependencies = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var (name, members) in combos)
            {
                var distinct = new HashSet<string>(StringComparer.Ordinal);
                var children = new List<string>();
                foreach (var member in members.EnumerateArray())
                {
                    var child = ReadSecurityReference(member, schemes);
                    if (!distinct.Add(child))
                    {
                        throw FederationJson.Invalid("A combo security scheme requires distinct dependencies.");
                    }
                    children.Add(child);
                }
                dependencies.Add(name, children);
            }
            WotThingDescriptionCompletion.ValidateComboDependencies(dependencies, budget, token);
        }

        private void CheckSecurityScopes(JsonElement scopes, string owner)
        {
            if (scopes.ValueKind != JsonValueKind.Array) { CheckScope(scopes); return; }
            foreach (var scope in scopes.EnumerateArray()) { CheckScope(scope); }

            void CheckScope(JsonElement value)
            {
                token.ThrowIfCancellationRequested();
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } scope)
                {
                    throw FederationJson.Invalid($"An inherited {owner} scopes member requires nonempty string scope names.");
                }
                budget.ChargeWork(1L + scope.Length);
            }
        }

        public void CheckSecurityReferences(JsonElement security, Dictionary<string, JsonElement>? schemes)
        {
            if (security.ValueKind == JsonValueKind.Array && security.GetArrayLength() > 0)
            {
                foreach (var item in security.EnumerateArray()) { _ = ReadSecurityReference(item, schemes); }
            }
            else { _ = ReadSecurityReference(security, schemes); }
        }

        private string ReadSecurityReference(JsonElement value, Dictionary<string, JsonElement>? schemes)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } name)
            {
                throw FederationJson.Invalid("An inherited security selection requires named security schemes.");
            }
            budget.ChargeWork(name.Length);
            if (schemes is null || !schemes.ContainsKey(name))
            {
                throw FederationJson.Invalid("An inherited security selection must reference a scheme in its declaring inheritance layer.");
            }
            return name;
        }

        public void CheckItems(JsonElement items, int depth)
        {
            if (items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray()) { CheckStructuredSchema(item, depth); }
            }
            else
            {
                CheckStructuredSchema(items, depth);
            }
        }

        public HashSet<string> ReadRequiredNames(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw FederationJson.Invalid($"A structured Thing Model {operation} requires an array of strings for required.");
            }
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (item.ValueKind != JsonValueKind.String)
                {
                    throw FederationJson.Invalid($"A structured Thing Model {operation} requires an array of strings for required.");
                }
                var name = item.GetString()!;
                budget.ChargeWork(1L + name.Length);
                names.Add(name);
            }
            return names;
        }

        public RegistryNumber ReadNumber(JsonElement value)
        {
            try { return RegistryNumber.FromElement(value, limits: null, budget.ChargeWork); }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        }

        public RegistryNumber ReadUnsignedBound(JsonElement value, string member)
        {
            if (value.ValueKind == JsonValueKind.Number)
            {
                var number = ReadNumber(value);
                if (WotDataSchemaConstraints.IsUnsignedInt(number, budget)) { return number; }
            }
            throw FederationJson.Invalid($"A structured Thing Model {operation} {member} must be an unsigned integer in the 32-bit range.");
        }

        public (RegistryNumber? Min, RegistryNumber? Max) ReadArrayBounds(JsonElement definition,
            (RegistryNumber? Min, RegistryNumber? Max) inherited, bool mergePatch)
        {
            var (minimum, maximum) = inherited;
            var nextMin = ReadBound("minItems", minimum);
            var nextMax = ReadBound("maxItems", maximum);
            if ((minimum is not null && (nextMin is null
                    ? minimum.Significand.Sign > 0 : nextMin.CompareNumeric(minimum, budget.ChargeWork) < 0)) ||
                (maximum is not null && (nextMax is null || nextMax.CompareNumeric(maximum, budget.ChargeWork) > 0)))
            {
                throw FederationJson.Invalid($"A structured Thing Model {operation} widens its inherited array item bounds.");
            }
            if (nextMin is not null && nextMax is not null && nextMin.CompareNumeric(nextMax, budget.ChargeWork) > 0)
            {
                throw FederationJson.Invalid($"A structured Thing Model {operation} has inverted array item bounds.");
            }
            return (nextMin, nextMax);

            RegistryNumber? ReadBound(string member, RegistryNumber? previous)
            {
                if (!definition.TryGetProperty(member, out var value)) { return previous; }
                return mergePatch && value.ValueKind == JsonValueKind.Null ? null : ReadUnsignedBound(value, member);
            }
        }

        public void CheckStructuredValues(IEnumerable<JsonElement> definitions, bool mergePatch, JsonElement effective = default)
        {
            JsonElement enumeration = default;
            JsonElement constant = default;
            var first = true;
            var changed = false;
            foreach (var definition in definitions)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                var layerChanged = false;
                if (definition.TryGetProperty("const", out var selected))
                {
                    if (!first && (constant.ValueKind != JsonValueKind.Undefined || selected.ValueKind == JsonValueKind.Null))
                    {
                        throw FederationJson.Invalid($"A structured Thing Model {operation} may only add a missing non-null const.");
                    }
                    constant = selected;
                    layerChanged = !first;
                }
                if (definition.TryGetProperty("enum", out var values))
                {
                    if (first) { enumeration = values; }
                    else if (!(mergePatch && values.ValueKind == JsonValueKind.Null && enumeration.ValueKind == JsonValueKind.Undefined))
                    {
                        if (values.ValueKind == JsonValueKind.Null)
                        {
                            throw FederationJson.Invalid($"A structured Thing Model {operation} cannot remove its inherited enum.");
                        }
                        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0)
                        {
                            throw FederationJson.Invalid($"A structured Thing Model {operation} enum override must be a nonempty array.");
                        }
                        if (enumeration.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var value in values.EnumerateArray())
                            {
                                if (!Contains(enumeration, value))
                                {
                                    throw FederationJson.Invalid($"A structured Thing Model {operation} widens its inherited enum.");
                                }
                            }
                        }
                        enumeration = values;
                        layerChanged = true;
                    }
                }
                if (!mergePatch && layerChanged) { CheckMembership(constant); }
                changed |= layerChanged;
                first = false;
            }
            if (mergePatch && changed && effective.TryGetProperty("const", out var mergedConstant))
            {
                CheckMembership(mergedConstant);
            }

            void CheckMembership(JsonElement selected)
            {
                if (enumeration.ValueKind == JsonValueKind.Array && selected.ValueKind != JsonValueKind.Undefined &&
                    !Contains(enumeration, selected))
                {
                    throw FederationJson.Invalid($"A structured Thing Model {operation} const does not satisfy its effective enum.");
                }
            }
        }

        private bool Contains(JsonElement array, JsonElement candidate) =>
            array.EnumerateArray().Any(prior => EqualValue(prior, candidate, 1));

        private bool EqualValue(JsonElement left, JsonElement right, int depth)
        {
            token.ThrowIfCancellationRequested();
            budget.CheckDepth(depth);
            budget.ChargeWork();
            if (left.ValueKind != right.ValueKind) { return false; }
            switch (left.ValueKind)
            {
                case JsonValueKind.Object:
                    var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var member in right.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Name.Length);
                        values.Add(member.Name, member.Value);
                    }
                    foreach (var member in left.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        budget.ChargeWork(1L + member.Name.Length);
                        if (!values.Remove(member.Name, out var value) || !EqualValue(member.Value, value, depth + 1))
                        {
                            return false;
                        }
                    }
                    return values.Count == 0;
                case JsonValueKind.Array:
                    if (left.GetArrayLength() != right.GetArrayLength()) { return false; }
                    var other = right.EnumerateArray();
                    foreach (var item in left.EnumerateArray())
                    {
                        other.MoveNext();
                        if (!EqualValue(item, other.Current, depth + 1)) { return false; }
                    }
                    return true;
                case JsonValueKind.Number:
                    return ReadNumber(left).Equals(ReadNumber(right));
                case JsonValueKind.String:
                    var first = left.GetString()!;
                    var second = right.GetString()!;
                    budget.ChargeWork((long)first.Length + second.Length);
                    return first == second;
                default:
                    return true;
            }
        }

        public void CheckLocalizedMember(JsonElement value, bool patch)
        {
            if (patch && value.ValueKind == JsonValueKind.Null) { return; }
            if (value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid($"A localized Thing Model {operation} member must be a language map.");
            }
            foreach (var language in value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + language.Name.Length);
                if (!WotLanguageTag.IsWellFormed(language.Name) ||
                    (language.Value.ValueKind != JsonValueKind.String && !(patch && language.Value.ValueKind == JsonValueKind.Null)))
                {
                    throw FederationJson.Invalid($"A localized Thing Model {operation} requires BCP 47 keys and string values.");
                }
            }
        }

        public void MergeLocalizedMember(JsonProperty member, Dictionary<string, Dictionary<string, JsonProperty>> maps)
        {
            CheckLocalizedMember(member.Value, patch: false);
            if (!maps.TryGetValue(member.Name, out var texts))
            {
                maps.Add(member.Name, texts = new(StringComparer.OrdinalIgnoreCase));
            }
            var authored = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var text in member.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + text.Name.Length);
                if (!authored.Add(text.Name))
                {
                    throw FederationJson.Invalid("A Thing Model inheritance language map cannot repeat a language tag.");
                }
                texts[text.Name] = text;
            }
        }

    }

    private static bool IsScalarPropertyType(string? type) => type is "number" or "integer" or "boolean" or "string" or "null";

    private static bool HasCompatibleCompositionContexts(IReadOnlyList<string> expected, List<string> actual,
        IReadOnlyDictionary<Uri, FederationDocument> captured, FederationReadBudget budget, CancellationToken token)
    {
        if (expected.Count != actual.Count) { return false; }
        for (var index = 0; index < expected.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var left = expected[index];
            var right = actual[index];
            budget.ChargeWork(1L + left.Length + right.Length);
            if (left == right) { continue; }
            if (!Uri.TryCreate(left, UriKind.Absolute, out var leftUri) || !Uri.TryCreate(right, UriKind.Absolute, out var rightUri) ||
                !captured.TryGetValue(leftUri, out var leftDocument) || !captured.TryGetValue(rightUri, out var rightDocument) ||
                leftDocument.Base is not { } sharedBase || sharedBase != rightDocument.Base ||
                leftDocument.Length != rightDocument.Length)
            {
                return false;
            }
            budget.CheckObjectBytes(leftDocument.Length);
            budget.ChargeWork(leftDocument.Length);
            if (!leftDocument.ExactBytes.SequenceEqual(rightDocument.ExactBytes)) { return false; }

            var root = FederationJson.Parse(leftDocument.CopyBytes(), budget, token);
            if (!root.TryGetProperty("@context", out var context) || context.ValueKind != JsonValueKind.Object ||
                context.TryGetProperty("@import", out _))
            {
                return false;
            }
            foreach (var term in context.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + term.Name.Length);
                if (term.Value.ValueKind == JsonValueKind.Object && term.Value.TryGetProperty("@context", out _))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private const string CompositionThingModelMarker = "";

    private static bool HasCompatibleCompositionTypes(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode dependency, JsonElement document, IReadOnlyList<string> expected,
        HashSet<string> selectedMarkers, FederationReadBudget budget, CancellationToken token)
    {
        var terms = ReadPartialCompositionTerms(document, modelTypes: true, selectedMarkers, budget, token);
        if (terms is not null && expected.SequenceEqual(terms, StringComparer.Ordinal)) { return true; }
        if (!document.TryGetProperty("@type", out var authored) ||
            (authored.ValueKind == JsonValueKind.Array ? authored.GetArrayLength() : 1) != expected.Count ||
            (authored.ValueKind == JsonValueKind.Array
                ? authored.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String)
                : authored.ValueKind != JsonValueKind.String))
        {
            return false;
        }
        var actualMarkers = WotJsonLdBaseResolver.ReadAuthoredThingModelTypeMarkers(dependency.Document.Document,
            dependency.DocumentUri, graph.Contexts, budget, token, allowMissing: true);
        if (actualMarkers.Count == 0) { return false; }
        terms = ReadPartialCompositionTerms(document, modelTypes: true, actualMarkers, budget, token);
        return terms is not null && expected.SequenceEqual(terms, StringComparer.Ordinal);
    }

    private static List<string>? ReadPartialCompositionTerms(JsonElement document, bool modelTypes,
        HashSet<string>? typeMarkers, FederationReadBudget budget, CancellationToken token, Func<Uri>? contextBase = null)
    {
        if (!document.TryGetProperty(modelTypes ? "@type" : "@context", out var value)) { return null; }
        if (value.ValueKind != JsonValueKind.Array) { return ReadTerm(value) is { } term ? [term] : null; }
        if (value.GetArrayLength() == 0) { return null; }
        var terms = new List<string>();
        foreach (var entry in value.EnumerateArray())
        {
            if (ReadTerm(entry) is not { } term) { return null; }
            terms.Add(term);
        }
        return terms;

        string? ReadTerm(JsonElement entry)
        {
            token.ThrowIfCancellationRequested();
            if (!modelTypes && entry.ValueKind == JsonValueKind.Object)
            {
                return ReadInlineContext(entry, 1);
            }
            if (entry.ValueKind != JsonValueKind.String) { return null; }
            var term = entry.GetString()!;
            budget.ChargeWork(1L + term.Length);
            if (modelTypes && typeMarkers?.Contains(term) == true) { return CompositionThingModelMarker; }
            if (!UriSyntax.IsReference(term, out var absolute) || !modelTypes && term.Contains('#')) { return null; }
            if (absolute) { return term; }
            if (modelTypes || contextBase is null || term.Length == 0 || term.StartsWith("//", StringComparison.Ordinal))
            {
                return null;
            }
            var declaringBase = contextBase();
            if (declaringBase.Scheme is not ("http" or "https") || !Uri.TryCreate(declaringBase, term, out var resolved) ||
                resolved.UserInfo.Length != 0)
            {
                return null;
            }
            budget.ChargeWork(1L + resolved.AbsoluteUri.Length);
            return resolved.AbsoluteUri;
        }

        string? ReadInlineContext(JsonElement context, int depth)
        {
            budget.CheckDepth(depth);
            var definitions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in context.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + property.Name.Length);
                if (property.Name is "@language" or "@direction" or "@version" or "@protected" or "@vocab")
                {
                    var setting = property.Name switch
                    {
                        "@version" => property.Value.ValueKind == JsonValueKind.Number &&
                            property.Value.TryGetDecimal(out var version) && version == 1.1m ? "1.1" : null,
                        "@protected" => ReadBoolean(property.Value),
                        "@vocab" => ReadVocabulary(property.Value),
                        _ => ReadLiteralDefault(property.Name, property.Value)
                    };
                    if (setting is null ||
                        !definitions.TryAdd(property.Name, setting))
                    {
                        return null;
                    }
                    continue;
                }
                if (property.Name.Length == 0 || !property.Name.All(static c =>
                        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-') ||
                    ReadDefinition(property.Value, depth + 1) is not { } definition ||
                    !definitions.TryAdd(property.Name, definition))
                {
                    return null;
                }
            }
            return EncodeObject(definitions);
        }

        string? ReadDefinition(JsonElement value, int depth)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var iri = value.GetString()!;
                budget.ChargeWork(1L + iri.Length);
                return IsAbsoluteIri(iri) ? iri : null;
            }
            if (value.ValueKind != JsonValueKind.Object) { return null; }
            budget.CheckDepth(depth);
            var fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + field.Name.Length);
                if (field.Name is "@language" or "@direction")
                {
                    if (ReadLiteralDefault(field.Name, field.Value) is not { } setting ||
                        !fields.TryAdd(field.Name, setting))
                    {
                        return null;
                    }
                    continue;
                }
                if (field.Name == "@context")
                {
                    if (field.Value.ValueKind != JsonValueKind.Object ||
                        ReadInlineContext(field.Value, depth + 1) is not { } scope || !fields.TryAdd(field.Name, scope))
                    {
                        return null;
                    }
                    continue;
                }
                if (field.Name is "@protected" or "@prefix" or "@container")
                {
                    var setting = field.Name == "@container" ? ReadContainer(field.Value) : ReadBoolean(field.Value);
                    if (setting is null || !fields.TryAdd(field.Name, setting)) { return null; }
                    continue;
                }
                if (field.Value.ValueKind != JsonValueKind.String) { return null; }
                var text = field.Value.GetString()!;
                budget.ChargeWork(1L + text.Length);
                var supported = field.Name switch
                {
                    "@id" => IsAbsoluteIri(text),
                    "@type" => text is "@id" or "@vocab" or "@json" or "@none" || IsAbsoluteIri(text),
                    _ => false
                };
                if (!supported || !fields.TryAdd(field.Name, text)) { return null; }
            }
            if (!fields.TryGetValue("@id", out var id)) { return null; }
            if (fields.ContainsKey("@context") &&
                (!(id.StartsWith("https://", StringComparison.Ordinal) || id.StartsWith("http://", StringComparison.Ordinal)) ||
                    id == "https://www.w3.org/2019/wot/tm#ThingModel"))
            {
                // Removing a model type marker must not discard a context activated by that marker.
                return null;
            }
            return EncodeObject(fields);
        }

        string? ReadLiteralDefault(string name, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null) { return ""; }
            if (value.ValueKind != JsonValueKind.String) { return null; }
            var text = value.GetString()!;
            budget.ChargeWork(1L + text.Length);
            return name == "@language" && WotLanguageTag.IsWellFormed(text)
                ? text.ToLowerInvariant()
                : name == "@direction" && text is "ltr" or "rtl" ? text : null;
        }

        string? ReadVocabulary(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null) { return ""; }
            if (value.ValueKind != JsonValueKind.String) { return null; }
            var iri = value.GetString()!;
            budget.ChargeWork(1L + iri.Length);
            return (iri.StartsWith("https://", StringComparison.Ordinal) || iri.StartsWith("http://", StringComparison.Ordinal)) &&
                IsAbsoluteIri(iri) ? iri : null;
        }

        string? ReadContainer(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.String) { return ReadKeyword(value); }
            if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 2 or > 3) { return null; }
            var parts = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var item in value.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (ReadKeyword(item) is not { } keyword || !parts.Add(keyword)) { return null; }
            }
            if (parts.Contains("@graph"))
            {
                if (parts.Any(static keyword => keyword is not ("@graph" or "@id" or "@index" or "@set")) ||
                    parts.Contains("@id") && parts.Contains("@index")) { return null; }
            }
            else if (parts.Count != 2 || !parts.Contains("@set") || parts.Contains("@list")) { return null; }
            return "[" + string.Join(",", parts) + "]";

            string? ReadKeyword(JsonElement item)
            {
                if (item.ValueKind != JsonValueKind.String) { return null; }
                var name = item.GetString()!;
                budget.ChargeWork(1L + name.Length);
                return name is "@list" or "@set" or "@language" or "@index" or "@id" or "@type" or "@graph" ? name : null;
            }
        }

        static string? ReadBoolean(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };

        string EncodeObject(SortedDictionary<string, string> entries)
        {
            var canonical = new StringBuilder("{");
            foreach (var (name, text) in entries)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + name.Length + text.Length);
                canonical.Append(name).Append('=').Append(text.Length).Append(':').Append(text);
            }
            return canonical.ToString();
        }

        static bool IsAbsoluteIri(string text) => UriSyntax.IsReference(text, out var absolute) && absolute;
    }

    private static void ValidateScalarImportConstraints(IReadOnlyList<WotThingModelOverlayDefinition> layers,
        FederationReadBudget budget, CancellationToken token)
    {
        var inherited = default(ScalarValueSet);
        string? pattern = null;
        string? format = null;
        for (var index = layers.Count - 1; index >= 0; index--)
        {
            var layer = layers[index];
            inherited = ReadScalarValueSet(layer.Definition.Value, inherited, inheritUnmentioned: true,
                mergePatch: layer.ReferencePropertyName is not null, layer.DefinitionPointer, budget, token);
            pattern = ValidateTextConstraint(layer, "pattern", pattern);
            format = ValidateTextConstraint(layer, "format", format);
        }

        string? ValidateTextConstraint(WotThingModelOverlayDefinition layer, string member, string? inheritedValue)
        {
            if (!layer.Definition.Value.TryGetProperty(member, out var declared)) { return inheritedValue; }
            token.ThrowIfCancellationRequested();
            var value = declared.ValueKind switch
            {
                JsonValueKind.String => declared.GetString(),
                JsonValueKind.Null when layer.ReferencePropertyName is not null => null,
                _ => throw FederationJson.Invalid($"A scalar property {member} must be a string.")
            };
            budget.ChargeWork(1L + (value?.Length ?? 0));
            if (inheritedValue is not null && !string.Equals(value, inheritedValue, StringComparison.Ordinal))
            {
                throw FederationJson.Invalid($"The property at '{layer.DefinitionPointer}' changes its inherited {member}.");
            }
            return value;
        }
    }

    private readonly record struct ScalarValueSet(JsonElement[]? Enumeration, JsonElement Constant, JsonElement[]? Allowed);

    private static ScalarValueSet ReadScalarValueSet(JsonElement definition, ScalarValueSet inherited,
        bool inheritUnmentioned, bool mergePatch, string definitionPointer, FederationReadBudget budget, CancellationToken token)
    {
        definition.TryGetProperty("enum", out var declared);
        definition.TryGetProperty("const", out var chosen);
        return ReadScalarValueSet(declared, chosen, inherited, inheritUnmentioned, mergePatch, definitionPointer, budget, token);
    }

    private static ScalarValueSet ReadScalarValueSet(JsonElement declared, JsonElement chosen, ScalarValueSet inherited,
        bool inheritUnmentioned, bool mergePatch, string definitionPointer, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork();
        var enumeration = inheritUnmentioned ? inherited.Enumeration : null;
        var constant = inheritUnmentioned ? inherited.Constant : default;
        if (declared.ValueKind != JsonValueKind.Undefined)
        {
            if (declared.ValueKind == JsonValueKind.Null && mergePatch)
            {
                enumeration = null;
            }
            else
            {
                if (declared.ValueKind != JsonValueKind.Array || declared.GetArrayLength() == 0)
                {
                    throw FederationJson.Invalid("A scalar property enum must be a nonempty array.");
                }
                budget.ChargeWork(declared.GetArrayLength());
                enumeration = declared.EnumerateArray().ToArray();
                foreach (var value in enumeration) { CheckScalar(value); }
            }
        }
        if (chosen.ValueKind != JsonValueKind.Undefined)
        {
            CheckScalar(chosen);
            constant = chosen.ValueKind == JsonValueKind.Null && mergePatch ? default : chosen;
        }
        var allowed = enumeration;
        if (constant.ValueKind != JsonValueKind.Undefined)
        {
            if (enumeration is not null && !ContainsScalarValue(enumeration, constant, budget, token))
            {
                throw FederationJson.Invalid("A scalar property const does not satisfy its effective enum.");
            }
            allowed = [constant];
        }
        if (inherited.Allowed is { } previous &&
            (allowed is null || allowed.Any(value => !ContainsScalarValue(previous, value, budget, token))))
        {
            throw FederationJson.Invalid($"The property at '{definitionPointer}' widens an inherited scalar value set.");
        }
        return new(enumeration, constant, allowed);

        void CheckScalar(JsonElement value)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A scalar property enum or const cannot contain a structured value.");
            }
        }

    }

    private static bool ContainsScalarValue(IReadOnlyList<JsonElement> values, JsonElement candidate, FederationReadBudget budget,
        CancellationToken token)
    {
        var length = candidate.GetRawText().Length;
        foreach (var value in values)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + length + value.GetRawText().Length);
            if (ScalarValues.Equal(value, candidate)) { return true; }
        }
        return false;
    }

    /// <summary>Determines which captured Thing Model affordances an instance is expected to include.</summary>
    /// <remarks>Each explicit optional pointer names an entire affordance using its authored path.
    /// An explicit re-import with tm:ref can make an inherited optional affordance mandatory.
    /// This does not materialize an instance.</remarks>
    public static ValueTask<IReadOnlyList<WotCapturedAffordanceRequirement>> ReadCapturedAffordanceRequirementsAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        ReadCapturedAffordanceRequirementsCoreAsync(graph, model, budget ?? new(), cancellationToken);

    private static async ValueTask<IReadOnlyList<WotCapturedAffordanceRequirement>> ReadCapturedAffordanceRequirementsCoreAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode model, FederationReadBudget budget,
        CancellationToken cancellationToken, HashSet<WotCapturedDependencyNode>? protectedModels = null)
    {
        var ancestors = ReadCapturedThingModelAncestors(graph, model, budget, cancellationToken);
        var requirements = new Dictionary<(string Category, string Name), bool>();
        var authoredPaths = new Dictionary<string, (string Category, string Name)>(StringComparer.Ordinal);
        long resultBytes = 0;
        for (var index = ancestors.Count - 1; index >= -1; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var owner = index < 0 ? model : ancestors[index];
            WotPublicationClosure.RecheckGraphDocumentPolicy(owner.Document, owner.VersionXid, budget, cancellationToken);
            if (owner.Document.RetainedPolicySource is not null) { protectedModels?.Add(owner); }
            var root = await ParseAcquiredDocumentAsync(owner.Document, budget, cancellationToken).ConfigureAwait(false);
            var maps = await ReadGraphAffordanceMapsAsync(owner, root, graph.Contexts, budget, cancellationToken)
                .ConfigureAwait(false);
            var importedPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in owner.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + reference.SourcePointer.Length);
                if (reference.Operator == "tm:ref") { importedPaths.Add(reference.SourcePointer); }
            }
            foreach (var (category, map) in maps)
            {
                foreach (var entry in map.Value.EnumerateObject())
                {
                    var key = (category, entry.Name);
                    var pointer = ProjectionPointer(map.Name, entry.Name, budget, cancellationToken);
                    if (requirements.TryAdd(key, false))
                    {
                        budget.ChargeObject();
                        resultBytes += (long)Encoding.UTF8.GetByteCount(category) + Encoding.UTF8.GetByteCount(entry.Name);
                        budget.CheckResultBytes(resultBytes);
                    }
                    else if (importedPaths.Contains(pointer))
                    {
                        requirements[key] = false;
                    }
                    if (authoredPaths.TryGetValue(pointer, out var previous) && previous != key)
                    {
                        throw FederationJson.Invalid("A Thing Model extension gives an affordance pointer competing meanings.");
                    }
                    authoredPaths[pointer] = key;
                }
            }
            if (ReadModelOptionalMember(owner) is not { } optionalMember) { continue; }
            var optional = WotJsonLdBaseResolver.AuthoredObjectAtPointer(root, optionalMember.SourcePointer,
                budget, cancellationToken).GetProperty(optionalMember.Name);
            if (optional.ValueKind != JsonValueKind.Array)
            {
                throw FederationJson.Invalid("Thing Model tm:optional must be an array of authored affordance pointers.");
            }
            foreach (var item in optional.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L);
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } pointer)
                {
                    throw FederationJson.Invalid("Thing Model tm:optional requires JSON Pointer strings.");
                }
                budget.ChargeWork(pointer.Length);
                if (!authoredPaths.TryGetValue(pointer, out var key))
                {
                    throw FederationJson.Invalid("A Thing Model tm:optional pointer must identify an entire declared affordance.");
                }
                requirements[key] = true;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        RecheckThingModelChainPolicies(model, ancestors, budget, cancellationToken);
        return requirements.Select(pair => new WotCapturedAffordanceRequirement(pair.Key.Category, pair.Key.Name, pair.Value))
            .ToList().AsReadOnly();
    }

    private static (string SourcePointer, string Name)? ReadModelOptionalMember(WotCapturedDependencyNode model) =>
        model.Inventory.ModelOptionalMembers.Count switch
        {
            0 => null,
            1 => model.Inventory.ModelOptionalMembers[0],
            _ => throw FederationJson.Invalid("A Thing Model must not declare competing tm:optional members.")
        };

    private static (string[] Path, string Name)? OptionalTemplateLocation((string SourcePointer, string Name)? member,
        FederationReadBudget budget, CancellationToken token)
    {
        if (member is not { } location) { return null; }
        var path = location.SourcePointer.Length == 0 ? [] : location.SourcePointer[1..].Split('/');
        for (var index = 0; index < path.Length; index++)
        {
            path[index] = DecodePointerToken(path[index], budget, token);
        }
        return (path, location.Name);
    }

    private static bool ContainsOnlyOptionalDeclaration(JsonElement value, string[] path, string name, int depth,
        FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork();
        if (value.ValueKind == JsonValueKind.Object)
        {
            var members = value.EnumerateObject();
            if (!members.MoveNext()) { return false; }
            var member = members.Current;
            if (members.MoveNext()) { return false; }
            return depth == path.Length
                ? member.NameEquals(name)
                : member.NameEquals(path[depth]) &&
                    ContainsOnlyOptionalDeclaration(member.Value, path, name, depth + 1, budget, token);
        }
        if (value.ValueKind != JsonValueKind.Array || depth == path.Length ||
            !int.TryParse(path[depth], NumberStyles.None, CultureInfo.InvariantCulture, out var selected) ||
            selected >= value.GetArrayLength())
        {
            return false;
        }
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (index++ == selected)
            {
                if (!ContainsOnlyOptionalDeclaration(item, path, name, depth + 1, budget, token)) { return false; }
            }
            else if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().MoveNext()) { return false; }
        }
        return true;
    }

    /// <summary>Checks that a captured Thing Description declares the required affordances of its linked Thing Models.</summary>
    /// <remarks>Checks affordance presence and supported scalar property constraints against each exact captured type link.
    /// It does not check other DataSchema constraints or forms or validate the complete Thing Description.</remarks>
    public static async ValueTask ValidateCapturedThingDescriptionAffordancesAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode description, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(description);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        budget.ChargeWork(graph.Nodes.Count);
        if (description.Document.Kind != WotReferenceTargetKind.ThingDescription ||
            !graph.Nodes.Any(node => ReferenceEquals(node, description)))
        {
            throw FederationJson.Invalid("The source must be a Thing Description node in the selected graph.");
        }

        WotPublicationClosure.RecheckGraphDocumentPolicy(description.Document, description.VersionXid, budget, cancellationToken);
        var targets = IndexCapturedLinkTargets(graph, "type", budget, cancellationToken, description);
        var examined = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var protectedModels = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        Dictionary<string, JsonProperty>? maps = null;
        foreach (var link in description.Inventory.Links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (link.Operator != "type") { continue; }
            var model = ReadWholeLinkedThingModel(link, targets);
            if (!examined.Add(model)) { continue; }
            if (maps is null)
            {
                var root = await ParseAcquiredDocumentAsync(description.Document, budget, cancellationToken).ConfigureAwait(false);
                maps = await ReadGraphAffordanceMapsAsync(description, root, graph.Contexts, budget, cancellationToken)
                    .ConfigureAwait(false);
            }
            var requirements = await ReadCapturedAffordanceRequirementsCoreAsync(graph, model, budget, cancellationToken, protectedModels)
                .ConfigureAwait(false);
            foreach (var requirement in requirements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + requirement.Name.Length);
                if (!requirement.IsOptional &&
                    (!maps.TryGetValue(requirement.Category, out var map) || !map.Value.TryGetProperty(requirement.Name, out _)))
                {
                    throw FederationJson.Invalid($"The Thing Description is missing required {requirement.Category} " +
                        $"affordance '{requirement.Name}' from the Thing Model linked at '{link.SourcePointer}'.");
                }
            }
            if (maps.TryGetValue("properties", out var properties))
            {
                var layers = await ReadCapturedThingModelAffordanceLayersAsync(graph, model, budget, cancellationToken)
                    .ConfigureAwait(false);
                await ValidatePropertyLayersAsync(graph, layers.Concat(InstanceProperties(properties)),
                    budget, cancellationToken, description).ConfigureAwait(false);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        RecheckThingModelPolicies(protectedModels, budget, cancellationToken);
        WotPublicationClosure.RecheckGraphDocumentPolicy(description.Document, description.VersionXid, budget, cancellationToken);

        IEnumerable<WotCapturedThingModelAffordance> InstanceProperties(JsonProperty properties)
        {
            foreach (var property in properties.Value.EnumerateObject())
            {
                var pointer = ProjectionPointer(properties.Name, property.Name, budget, cancellationToken);
                yield return new("properties", property.Name, pointer, description, property.Value);
            }
        }
    }

    /// <summary>Checks authored numeric constraints in a captured Thing Model extension.</summary>
    /// <remarks>Checks the authored top-level property type, inclusive and exclusive bounds, and multipleOf, including
    /// aliases for bound members. Does not resolve imports, check other constraints, or validate a full Thing Model.</remarks>
    public static async ValueTask ValidateCapturedNumericPropertyOverridesAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode model, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        budget ??= new();
        var protectedModels = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var layers = await ReadCapturedThingModelAffordanceLayersCoreAsync(graph, model, budget, cancellationToken, protectedModels)
            .ConfigureAwait(false);
        await ValidatePropertyLayersAsync(graph, layers, budget, cancellationToken).ConfigureAwait(false);
        RecheckThingModelPolicies(protectedModels, budget, cancellationToken);
    }

    private static async ValueTask ValidatePropertyLayersAsync(WotCapturedDependencyGraph graph,
        IEnumerable<WotCapturedThingModelAffordance> layers, FederationReadBudget budget, CancellationToken cancellationToken,
        WotCapturedDependencyNode? instance = null, bool numericMergePatch = false, bool validateScalarInheritance = false)
    {
        var constraints = new Dictionary<string, (string? Type, RegistryNumber? Min, RegistryNumber? Max,
            RegistryNumber? ExclusiveMin, RegistryNumber? ExclusiveMax, RegistryNumber? MultipleOf)>(StringComparer.Ordinal);
        var scalarSets = instance is not null || validateScalarInheritance
            ? new Dictionary<string, ScalarValueSet>(StringComparer.Ordinal) : null;
        var stringLengths = instance is not null || numericMergePatch || validateScalarInheritance
            ? new Dictionary<string, (RegistryNumber? Min, RegistryNumber? Max)>(StringComparer.Ordinal) : null;
        foreach (var layer in layers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + layer.Name.Length);
            if (layer.Category != "properties") { continue; }
            var inherited = constraints.GetValueOrDefault(layer.Name);
            var isInstance = ReferenceEquals(layer.Model, instance);
            if (isInstance && !IsScalarPropertyType(inherited.Type)) { continue; }
            var subject = isInstance ? "Thing Description" : "Thing Model";
            var type = await ReadTypeAsync(layer).ConfigureAwait(false) ?? (isInstance ? null : inherited.Type);
            if (inherited.Type is "number" or "integer" &&
                (type is not ("number" or "integer") || inherited.Type == "integer" && type == "number"))
            {
                throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' widens its inherited numeric type.");
            }
            if (stringLengths is not null && inherited.Type is "boolean" or "string" or "null" && type != inherited.Type)
            {
                throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' changes its inherited scalar type.");
            }
            if (scalarSets is not null && IsScalarPropertyType(type))
            {
                var previousSet = scalarSets.GetValueOrDefault(layer.Name);
                scalarSets[layer.Name] = ReadScalarValueSet(layer.Value, previousSet, inheritUnmentioned: !isInstance,
                    mergePatch: false, layer.DefinitionPointer, budget, cancellationToken);
            }
            if (type is not ("number" or "integer"))
            {
                if (type == "string" && stringLengths is not null)
                {
                    var previous = stringLengths.GetValueOrDefault(layer.Name);
                    var min = ReadLength("minLength", previous.Min);
                    var max = ReadLength("maxLength", previous.Max);
                    if (previous.Min is not null &&
                        (min is null ? previous.Min.Significand.Sign > 0 : min.CompareNumeric(previous.Min, budget.ChargeWork) < 0) ||
                        previous.Max is not null && (max is null || max.CompareNumeric(previous.Max, budget.ChargeWork) > 0))
                    {
                        throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' widens an inherited string length constraint.");
                    }
                    if (min is not null && max is not null && min.CompareNumeric(max, budget.ChargeWork) > 0)
                    {
                        throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' has inverted string length bounds.");
                    }
                    stringLengths[layer.Name] = (min, max);
                }
                if (stringLengths is not null) { constraints[layer.Name] = (type, null, null, null, null, null); }
                continue;
            }
            var authored = new Dictionary<string, RegistryNumber?>(StringComparer.Ordinal);
            foreach (var member in layer.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + member.Name.Length);
                if (member.Name.StartsWith('@') || member.Name == "type") { continue; }
                string? name = member.Name;
                if (name is not ("minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf"))
                {
                    var meaning = await ReadGraphMemberMeaningAsync(layer.Model, layer.DefinitionPointer,
                        member.Name, graph.Contexts, budget, cancellationToken)
                        .ConfigureAwait(false);
                    name = meaning switch
                    {
                        ProjectionSchemaVocabulary + "minimum" => "minimum",
                        ProjectionSchemaVocabulary + "maximum" => "maximum",
                        ProjectionSchemaVocabulary + "exclusiveMinimum" => "exclusiveMinimum",
                        ProjectionSchemaVocabulary + "exclusiveMaximum" => "exclusiveMaximum",
                        ProjectionSchemaVocabulary + "multipleOf" => "multipleOf",
                        _ => null
                    };
                }
                if (name is not null && !authored.TryAdd(name,
                    numericMergePatch && inherited.Type is not null && member.Value.ValueKind == JsonValueKind.Null
                        ? null : ReadBound(member.Value)))
                {
                    throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' repeats a numeric bound.");
                }
            }
            var minimum = Effective("minimum", inherited.Min);
            var maximum = Effective("maximum", inherited.Max);
            var exclusiveMinimum = Effective("exclusiveMinimum", inherited.ExclusiveMin);
            var exclusiveMaximum = Effective("exclusiveMaximum", inherited.ExclusiveMax);
            var multiple = Effective("multipleOf", inherited.MultipleOf);
            if (multiple is not null && multiple.Significand.Sign <= 0)
            {
                throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' requires a positive multipleOf.");
            }
            var lower = SelectBound(minimum, exclusiveMinimum, lower: true);
            var upper = SelectBound(maximum, exclusiveMaximum, lower: false);
            var inheritedLower = SelectBound(inherited.Min, inherited.ExclusiveMin, lower: true);
            var inheritedUpper = SelectBound(inherited.Max, inherited.ExclusiveMax, lower: false);
            bool widens;
            bool empty;
            if (type == "integer")
            {
                var first = IntegerBound(lower, lowerSide: true);
                var last = IntegerBound(upper, lowerSide: false);
                var previousFirst = IntegerBound(inheritedLower, lowerSide: true);
                var previousLast = IntegerBound(inheritedUpper, lowerSide: false);
                var period = multiple is null ? BigInteger.One : IntegerPeriod(multiple);
                if (!period.IsOne)
                {
                    first = AlignIntegerBoundToPeriod(first, period, lowerSide: true);
                    last = AlignIntegerBoundToPeriod(last, period, lowerSide: false);
                    previousFirst = AlignIntegerBoundToPeriod(previousFirst, period, lowerSide: true);
                    previousLast = AlignIntegerBoundToPeriod(previousLast, period, lowerSide: false);
                }
                widens = previousFirst.HasValue && (!first.HasValue || first.Value < previousFirst.Value) ||
                    previousLast.HasValue && (!last.HasValue || last.Value > previousLast.Value);
                empty = first.HasValue && last.HasValue && first.Value > last.Value;
                if (!empty && inherited.MultipleOf is { } previousStep)
                {
                    var previousPeriod = multiple?.Equals(previousStep) == true ? period : IntegerPeriod(previousStep);
                    // A singleton only has to satisfy the inherited step at that value.
                    var tested = first.HasValue && first == last ? first.Value : period;
                    if (tested % previousPeriod != BigInteger.Zero) { throw WidenedMultiple(); }
                }
            }
            else
            {
                if (inherited.MultipleOf is { } previousStep &&
                    (multiple is null || !PreservesDecimalMultiple(multiple, previousStep)))
                {
                    throw WidenedMultiple();
                }
                widens = Widens(lower, inheritedLower, lowerSide: true) || Widens(upper, inheritedUpper, lowerSide: false);
                empty = false;
                if (lower is { } low && upper is { } high)
                {
                    var comparison = low.Number.CompareNumeric(high.Number, budget.ChargeWork);
                    empty = comparison > 0 || comparison == 0 && (low.Exclusive || high.Exclusive);
                }
            }
            if (widens)
            {
                throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' widens an inherited numeric bound.");
            }
            if (empty)
            {
                throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' has inverted numeric bounds or an empty range.");
            }
            constraints[layer.Name] = (type, minimum, maximum, exclusiveMinimum, exclusiveMaximum, multiple);

            FederationException WidenedMultiple() =>
                FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' widens its inherited multipleOf.");

            RegistryNumber? Effective(string name, RegistryNumber? prior) =>
                authored.TryGetValue(name, out var value) ? value : isInstance ? null : prior;

            RegistryNumber? ReadLength(string name, RegistryNumber? prior)
            {
                if (!layer.Value.TryGetProperty(name, out var member)) { return isInstance ? null : prior; }
                if (numericMergePatch && inherited.Type is not null && member.ValueKind == JsonValueKind.Null) { return null; }
                var length = ReadBound(member);
                if (!WotDataSchemaConstraints.IsUnsignedInt(length, budget))
                {
                    throw FederationJson.Invalid($"The {subject} property at '{layer.DefinitionPointer}' requires a nonnegative integer {name} in the 32-bit range.");
                }
                return length;
            }
        }

        bool PreservesDecimalMultiple(RegistryNumber candidate, RegistryNumber previous) =>
            CapturedDecimalIsMultiple(candidate, previous, budget, cancellationToken);

        BigInteger IntegerPeriod(RegistryNumber step) => CapturedIntegerPeriod(step, budget, cancellationToken);

        BigInteger? IntegerBound((RegistryNumber Number, bool Exclusive)? bound, bool lowerSide)
        {
            return bound is { } edge
                ? CapturedIntegerBound(edge.Number, edge.Exclusive, lowerSide, budget, cancellationToken) : null;
        }

        (RegistryNumber Number, bool Exclusive)? SelectBound(RegistryNumber? inclusive, RegistryNumber? exclusive, bool lower)
        {
            if (exclusive is null) { return inclusive is null ? null : (inclusive, false); }
            if (inclusive is null) { return (exclusive, true); }
            var comparison = exclusive.CompareNumeric(inclusive, budget.ChargeWork);
            return (lower ? comparison >= 0 : comparison <= 0) ? (exclusive, true) : (inclusive, false);
        }

        bool Widens((RegistryNumber Number, bool Exclusive)? candidate,
            (RegistryNumber Number, bool Exclusive)? inherited, bool lowerSide)
        {
            if (inherited is not { } previous) { return false; }
            if (candidate is not { } current) { return true; }
            var comparison = current.Number.CompareNumeric(previous.Number, budget.ChargeWork);
            return comparison == 0 ? previous.Exclusive && !current.Exclusive : lowerSide ? comparison < 0 : comparison > 0;
        }

        async ValueTask<string?> ReadTypeAsync(WotCapturedThingModelAffordance layer)
        {
            var type = layer.Value.TryGetProperty("type", out _) ? FederationJson.String(layer.Value, "type") : null;
            var expanded = await layer.Model.Inventory.Readers.ReadTypes(layer.Model.Document.Document,
                layer.DefinitionPointer, layer.Model.DocumentUri, graph.Contexts, budget, cancellationToken)
                .ConfigureAwait(false);
            foreach (var iri in expanded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + iri.Length);
                var name = CapturedDataSchemaType(iri);
                if (name is null) { continue; }
                if (type is not null && type != name)
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' declares competing data types.");
                }
                type = name;
            }
            return type;
        }

        RegistryNumber ReadBound(JsonElement bound)
        {
            try
            {
                return RegistryNumber.FromElement(bound, limits: null, budget.ChargeWork);
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }
    }

    /// <summary>Reads the direct child models of a captured Thing Model without flattening their affordances.</summary>
    /// <remarks>Each authored link remains separate, even when several instances use the same exact model.
    /// The caller can process each child under its own captured base and context. This does not derive Thing Descriptions.</remarks>
    public static async ValueTask<IReadOnlyList<WotCapturedSubmodel>> ReadCapturedSubmodelsAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode parent, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(parent);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        RequireCapturedThingModel(graph, parent, budget);
        WotPublicationClosure.RecheckGraphDocumentPolicy(parent.Document, parent.VersionXid, budget, cancellationToken);
        var targets = IndexCapturedLinkTargets(graph, "tm:submodel", budget, cancellationToken, parent);
        var children = new List<WotCapturedSubmodel>();
        long resultBytes = 0;
        foreach (var link in parent.Inventory.Links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (link.Operator != "tm:submodel") { continue; }
            var model = ReadWholeLinkedThingModel(link, targets);
            WotPublicationClosure.RecheckGraphDocumentPolicy(model.Document, model.VersionXid, budget, cancellationToken);
            var authored = await SelectFragmentAsync(parent.Document, "#" + Uri.EscapeDataString(link.SourcePointer),
                budget, cancellationToken).ConfigureAwait(false);
            var instanceName = authored.Value.TryGetProperty("instanceName", out _)
                ? FederationJson.String(authored.Value, "instanceName") : null;
            resultBytes += (long)Encoding.UTF8.GetByteCount(link.SourcePointer) + Encoding.UTF8.GetByteCount(link.Href) +
                (instanceName is null ? 0 : Encoding.UTF8.GetByteCount(instanceName));
            budget.CheckResultBytes(resultBytes);
            children.Add(new(link.SourcePointer, link.Href, instanceName, model, parent));
        }
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WotPublicationClosure.RecheckGraphDocumentPolicy(child.Model.Document, child.Model.VersionXid, budget, cancellationToken);
        }
        WotPublicationClosure.RecheckGraphDocumentPolicy(parent.Document, parent.VersionXid, budget, cancellationToken);
        return children.AsReadOnly();
    }

    private static void RequireCapturedThingModel(WotCapturedDependencyGraph graph, WotCapturedDependencyNode node,
        FederationReadBudget budget)
    {
        budget.ChargeWork(graph.Nodes.Count);
        if (node.Document.Kind != WotReferenceTargetKind.ThingModel ||
            !graph.Nodes.Any(item => ReferenceEquals(item, node)))
        {
            throw FederationJson.Invalid("The source must be a Thing Model node in the selected graph.");
        }
    }

    private static Dictionary<WotAuthoredReferenceOccurrence, WotCapturedDependencyNode> IndexCapturedLinkTargets(
        WotCapturedDependencyGraph graph, string relation, FederationReadBudget budget, CancellationToken token,
        WotCapturedDependencyNode? source = null)
    {
        var targets = new Dictionary<WotAuthoredReferenceOccurrence, WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        foreach (var edge in graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (edge.Reference.Operator == relation && (source is null || ReferenceEquals(edge.Source, source)))
            {
                targets.Add(edge.Reference, edge.Target);
            }
        }
        return targets;
    }

    private static WotCapturedDependencyNode ReadWholeLinkedThingModel(WotAuthoredReferenceOccurrence link,
        Dictionary<WotAuthoredReferenceOccurrence, WotCapturedDependencyNode> targets)
    {
        if (link.Target.Fragment is { Length: > 1 } ||
            !targets.TryGetValue(link, out var model) || model.Document.Kind != WotReferenceTargetKind.ThingModel)
        {
            throw FederationJson.Invalid($"A {link.Operator} link must select a whole retained Thing Model.");
        }
        return model;
    }

    /// <summary>Derives the direct Thing Model lineage of a captured node from its authored references.</summary>
    /// <remarks>Returns distinct WoT identities in first-occurrence order. Does not consult the
    /// producer's derivedfrom index, traverse transitive dependencies, or fetch live documents.</remarks>
    public static async ValueTask<IReadOnlyList<string>> DeriveCapturedThingModelLineageAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode source, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(source);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        budget.ChargeWork(graph.Nodes.Count);
        if (!graph.Nodes.Any(node => ReferenceEquals(node, source)))
        {
            throw FederationJson.Invalid("The lineage source must be a node in the selected graph.");
        }
        WotPublicationClosure.RecheckGraphDocumentPolicy(source.Document, source.VersionXid, budget, cancellationToken);

        var checkedTargets = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lineage = new List<string>();
        long bytes = 0;
        foreach (var edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!ReferenceEquals(edge.Source, source) ||
                edge.Reference.Operator is not ("tm:extends" or "tm:submodel" or "tm:ref" or "type") ||
                !checkedTargets.Add(edge.Target))
            {
                continue;
            }

            WotPublicationClosure.RecheckGraphDocumentPolicy(edge.Target.Document, edge.Target.VersionXid, budget, cancellationToken);
            _ = await ParseAcquiredDocumentAsync(edge.Target.Document, budget, cancellationToken).ConfigureAwait(false);
            var identity = edge.Target.Document.Version.WotId;
            budget.ChargeWork(identity.Length);
            if (seen.Add(identity))
            {
                bytes += Encoding.UTF8.GetByteCount(identity);
                budget.CheckResultBytes(bytes);
                lineage.Add(identity);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var target in checkedTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WotPublicationClosure.RecheckGraphDocumentPolicy(target.Document, target.VersionXid, budget, cancellationToken);
        }
        WotPublicationClosure.RecheckGraphDocumentPolicy(source.Document, source.VersionXid, budget, cancellationToken);
        return lineage.AsReadOnly();
    }

    /// <summary>Reads the exact target value of an ordinary reference or captured WoT dependency link.</summary>
    /// <remarks>The source pointer names the object containing the authored member, including the href
    /// member of a link. This method neither reselects a Version nor composes the target into the source.
    /// Local links, Schema descriptions, and projection selectors are not graph dependency links.</remarks>
    public static async ValueTask<WotResolvedFragment> SelectGraphReferenceAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode source, string sourcePointer, string propertyName, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        budget ??= new();
        var (target, fragment) = FindGraphReference(graph, source, sourcePointer, propertyName, null, budget, cancellationToken);
        WotPublicationClosure.RecheckGraphDocumentPolicy(source.Document, source.VersionXid, budget, cancellationToken);
        var result = await SelectFragmentAsync(target.Document, fragment, budget, cancellationToken).ConfigureAwait(false);
        WotPublicationClosure.RecheckGraphDocumentPolicy(source.Document, source.VersionXid, budget, cancellationToken);
        return result;
    }

    private static (WotCapturedDependencyNode Target, string Fragment) FindGraphReference(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode source, string sourcePointer, string propertyName, string? requiredOperator,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sourcePointer);
        ArgumentNullException.ThrowIfNull(propertyName);
        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + sourcePointer.Length + propertyName.Length + graph.Nodes.Count);
        if (!graph.Nodes.Any(node => ReferenceEquals(node, source)))
        {
            throw FederationJson.Invalid("The reference source must be a node in the selected graph.");
        }

        WotAuthoredReferenceOccurrence? matched = null;
        var referencesAtSource = 0;
        var references = requiredOperator is null
            ? source.Inventory.OrdinaryReferences.Concat(source.Inventory.Links)
            : source.Inventory.OrdinaryReferences;
        foreach (var reference in references)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + reference.SourcePointer.Length + reference.PropertyName.Length);
            if (reference.Operator == "describedby" || reference.Target.IsDocumentLocal &&
                reference.Operator is not ("tm:ref" or "td:ref")) { continue; }
            if (reference.SourcePointer != sourcePointer) { continue; }
            if (requiredOperator is not null && ++referencesAtSource > 1)
            {
                throw FederationJson.Invalid("A Thing Model reference chain requires one ordinary tm:ref at each step.");
            }
            if (reference.PropertyName != propertyName) { continue; }
            if (matched is not null) { throw FederationJson.Invalid("The graph reference occurrence is ambiguous."); }
            matched = reference;
        }
        if (matched is null || requiredOperator is not null && matched.Operator != requiredOperator)
        {
            throw FederationJson.Invalid("The source has no ordinary reference at the requested member.");
        }
        foreach (var selector in source.Inventory.ProjectionSelectors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + selector.Reference.SourcePointer.Length + selector.Reference.PropertyName.Length);
            if (selector.Reference.SourcePointer == sourcePointer && selector.Reference.PropertyName == propertyName)
            {
                throw FederationJson.Invalid("A projection selector cannot be read as an ordinary reference.");
            }
        }

        if (matched.Target.IsDocumentLocal)
        {
            return (source, CompositionFragment(matched));
        }
        WotCapturedDependencyNode? target = null;
        foreach (var edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!ReferenceEquals(edge.Source, source) || !ReferenceEquals(edge.Reference, matched)) { continue; }
            if (target is not null) { throw FederationJson.Invalid("The graph contains competing reference targets."); }
            target = edge.Target;
        }
        if (target is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The ordinary reference has no retained graph target.");
        }
        return (target, CompositionFragment(matched));
    }

    /// <summary>Applies the Thing Model JSON Merge Patch rule along a captured ordinary tm:ref chain.</summary>
    /// <remarks>The result is a JSON overlay, not a resolved TD or TM. It follows references on the selected
    /// objects themselves, not their nested members. Each import requires an explicit JSON Pointer fragment.
    /// It does not relocate links or apply JSON-LD contexts.
    /// The immediate target retains its original bytes, base and Version.</remarks>
    public static async ValueTask<WotThingModelReferenceOverlay> OverlayGraphThingModelReferenceAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode source, string sourcePointer, string propertyName,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        budget ??= new();
        var (node, fragment) = FindGraphReference(graph, source, sourcePointer, propertyName, "tm:ref", budget, cancellationToken);
        var authored = await SelectFragmentAsync(source.Document, "#" + Uri.EscapeDataString(sourcePointer), budget,
            cancellationToken).ConfigureAwait(false);
        var immediate = await SelectFragmentAsync(node.Document, fragment, budget, cancellationToken).ConfigureAwait(false);
        var target = immediate;
        var definitions = new List<WotThingModelOverlayDefinition> { new(source, sourcePointer, authored, propertyName) };
        var seen = new HashSet<(WotCapturedDependencyNode Node, string Pointer)>(
            new GraphObjectIdentityComparer()) { (source, sourcePointer) };
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckHops(definitions.Count);
            budget.CheckDepth(definitions.Count);
            if (target.Value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A Thing Model reference overlay requires object definitions.");
            }
            var pointer = DecodeFragment(fragment, budget, cancellationToken);
            budget.ChargeWork(pointer.Length + 1L);
            if (!seen.Add((node, pointer)))
            {
                throw CompositionCycle("The captured Thing Model reference chain contains a cycle.");
            }
            string? nextProperty = null;
            foreach (var reference in node.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + reference.SourcePointer.Length);
                if (reference.SourcePointer != pointer) { continue; }
                if (nextProperty is not null || reference.Operator != "tm:ref")
                {
                    throw FederationJson.Invalid("A Thing Model reference chain requires one ordinary tm:ref at each step.");
                }
                nextProperty = reference.PropertyName;
            }
            definitions.Add(new(node, pointer, target, nextProperty));
            if (nextProperty is null) { break; }
            budget.CheckHops(definitions.Count);
            budget.CheckDepth(definitions.Count);
            (node, fragment) = FindGraphReference(graph, node, pointer, nextProperty, "tm:ref", budget, cancellationToken);
            target = await SelectFragmentAsync(node.Document, fragment, budget, cancellationToken).ConfigureAwait(false);
        }
        var limits = new RegistryJsonLimits { MaxBytes = budget.Limits.MaxResultBytes, MaxDepth = budget.Limits.MaxJsonDepth };
        try
        {
            var value = Apply(target.Value, definitions[^2]);
            for (var index = definitions.Count - 3; index >= 0; index--)
            {
                value = Apply(value.RootElement, definitions[index]);
            }
            foreach (var definition in definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WotPublicationClosure.RecheckGraphDocumentPolicy(
                    definition.Node.Document, definition.Node.VersionXid, budget, cancellationToken);
            }
            return new(value, immediate) { Definitions = definitions.AsReadOnly() };
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The Thing Model reference overlay exceeds its result budget.", innerException: exception);
        }
        RegistryJson Apply(JsonElement original, WotThingModelOverlayDefinition patch) =>
            RegistryJson.Create(writer => Merge(writer, original, patch.Definition.Value, 1, patch), limits);

        void Merge(Utf8JsonWriter writer, JsonElement original, JsonElement patch, int depth,
            WotThingModelOverlayDefinition? authored = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckDepth(depth);
            var changes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in patch.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(property.Name.Length + 1L);
                if (authored is not null)
                {
                    budget.ChargeWork(authored.DefinitionPointer.Length);
                    if (property.Name == authored.ReferencePropertyName ||
                        authored.Node.Inventory.FloorMembers.Contains((authored.DefinitionPointer, property.Name)))
                    {
                        continue;
                    }
                }
                changes.Add(property.Name, property.Value);
            }

            writer.WriteStartObject();
            if (original.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in original.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    budget.ChargeWork(property.Name.Length + 1L);
                    if (changes.Remove(property.Name, out var replacement)) { WriteChange(property.Name, property.Value, replacement); }
                    else
                    {
                        CheckCopiedValue(property.Value, depth + 1);
                        property.WriteTo(writer);
                    }
                }
            }
            foreach (var (name, addition) in changes) { WriteChange(name, default, addition); }
            writer.WriteEndObject();

            void WriteChange(string name, JsonElement previous, JsonElement replacement)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (replacement.ValueKind == JsonValueKind.Null) { return; }
                writer.WritePropertyName(name);
                if (replacement.ValueKind == JsonValueKind.Object)
                {
                    Merge(writer, previous, replacement, depth + 1);
                }
                else
                {
                    CheckCopiedValue(replacement, depth + 1);
                    replacement.WriteTo(writer);
                }

            }
        }

        void CheckCopiedValue(JsonElement value, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (value.ValueKind == JsonValueKind.Object)
            {
                budget.CheckDepth(depth);
                foreach (var property in value.EnumerateObject()) { CheckCopiedValue(property.Value, depth + 1); }
            }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                budget.CheckDepth(depth);
                foreach (var item in value.EnumerateArray()) { CheckCopiedValue(item, depth + 1); }
            }
        }
    }

    private sealed class GraphObjectIdentityComparer : IEqualityComparer<(WotCapturedDependencyNode Node, string Pointer)>
    {
        public bool Equals((WotCapturedDependencyNode Node, string Pointer) left,
            (WotCapturedDependencyNode Node, string Pointer) right) =>
            ReferenceEquals(left.Node, right.Node) && left.Pointer == right.Pointer;

        public int GetHashCode((WotCapturedDependencyNode Node, string Pointer) key) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Node), key.Pointer);
    }

    /// <summary>Traverses authored dependencies using only authorized captured Registry sources and contexts.</summary>
    /// <remarks>
    /// Ordinary cycles reuse retained nodes; every occurrence still has its own edge and requirements.
    /// Exact-Version dependency URIs are checked against their authored requirements, unlike raw replay.
    /// Projection source pins cover unresolved bytes. This does not resolve nested plans, establish
    /// complete projection admission, discover every syntactically hidden JSON-LD subtree or compose
    /// an ordinary view. No Publication extension is registered as supported by this traversal.
    /// </remarks>
    public static ValueTask<WotCapturedDependencyGraph> CaptureDependencyGraphAsync(
        IReadOnlyList<WotCapturedGraphEntry> entries,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        bool allowPrerelease = false, FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        CaptureExpandedDependencyGraphAsync(entries, capturedContexts, capturedIdentities, allowPrerelease, null,
            budget, cancellationToken);

    internal static ValueTask<WotCapturedDependencyGraph> CaptureDependencyGraphWithExpandedReferencesAsync(
        IReadOnlyList<WotCapturedGraphEntry> entries,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        CaptureExpandedDependencyGraphAsync(entries, capturedContexts, capturedIdentities, false, null, budget, cancellationToken);

    internal static ValueTask<WotCapturedDependencyGraph> CaptureExpandedDependencyGraphAsync(
        IReadOnlyList<WotCapturedGraphEntry> entries, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotCapturedUriIdentityIndex identities, bool allowPrerelease, CapturedDependencyTargetResolver? boundTarget,
        FederationReadBudget? budget, CancellationToken token) =>
        CaptureDependencyGraphCoreAsync(entries, capturedContexts, identities,
            (document, uri, contexts, work) => WotJsonLdBaseResolver.DiscoverExpandedReferenceInventoryAsync(
                document.Document, uri, document.Kind, contexts, identities, work, token),
            (node, reference, _, work) => ResolveLocalTargetAsync(node.Document, reference.Href, reference.Target,
                WotJsonLdBaseResolver.ReadExpandedLocalReferenceRequirements(node, reference, work, token), work, token),
            (node, contexts, work) => WotJsonLdBaseResolver.ReadExpandedProjectionSelectionRulesAsync(
                node.Document.Document, node.DocumentUri, contexts, node.Inventory.ProjectionSources,
                node.Inventory.ProjectionMemberMeanings, work, token),
            (node, dependency, projection, _, work) => boundTarget is not null
                ? boundTarget(node, dependency, projection, work, token)
                : ResolveExpandedGraphDependencyAsync(node, dependency, projection, identities, allowPrerelease, work, token),
            budget, token);

    private static async ValueTask<WotResolvedDocument> ResolveExpandedGraphDependencyAsync(
        WotCapturedDependencyNode node, WotCapturedDependencyOccurrence dependency, WotProjectionSourceOccurrence? projection,
        WotCapturedUriIdentityIndex identities, bool allowPrerelease, FederationReadBudget budget, CancellationToken token)
    {
        if (projection is null && dependency.Target.VersionId is not null)
        {
            return await ResolveGraphExactDependencyAsync(dependency, () => WotJsonLdBaseResolver.ReadExpandedInventoriedRequirementsAsync(
                node, dependency, null, identities, true, budget, token), identities, allowPrerelease, budget, token).ConfigureAwait(false);
        }
        var request = await WotJsonLdBaseResolver.ReadExpandedInventoriedRequirementsAsync(node, dependency, projection,
            identities, false, budget, token).ConfigureAwait(false);
        request = request with { AllowPrerelease = allowPrerelease };
        if (projection is not null)
        {
            return await ResolveProjectionSourceAsync(projection, dependency.Target, request, identities, budget, token)
                .ConfigureAwait(false);
        }
        var reference = dependency.Reference;
        return (await ResolveCapturedReferenceTargetAsync(node.Document, reference.Href, reference.Target,
            identities, request, budget, token).ConfigureAwait(false)).ContainingDocument;
    }

    private static async ValueTask<WotCapturedDependencyGraph> CaptureDependencyGraphCoreAsync(
        IReadOnlyList<WotCapturedGraphEntry> entries,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        Func<WotResolvedDocument, Uri, IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget,
            ValueTask<WotCapturedReferenceInventory>> discover,
        Func<WotCapturedDependencyNode, WotAuthoredReferenceOccurrence, IReadOnlyDictionary<Uri, FederationDocument>,
            FederationReadBudget, ValueTask<WotResolvedFragment>> resolveLocal,
        Func<WotCapturedDependencyNode, IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget,
            ValueTask<IReadOnlyList<WotProjectionSourceSelectionRule>>> readRules,
        Func<WotCapturedDependencyNode, WotCapturedDependencyOccurrence, WotProjectionSourceOccurrence?,
            IReadOnlyDictionary<Uri, FederationDocument>, FederationReadBudget, ValueTask<WotResolvedDocument>> resolveTarget,
        FederationReadBudget? budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        cancellationToken.ThrowIfCancellationRequested();
        if (entries.Count == 0) { throw FederationJson.Invalid("A captured dependency graph requires at least one entry."); }
        var readBudget = budget ?? new();
        var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        var nodes = new List<WotCapturedDependencyNode>();
        var roots = new List<WotCapturedDependencyNode>();
        var rootKeys = new HashSet<(NativeRegistryContext Context, string Xid)>();
        var edges = new List<WotCapturedDependencyEdge>();
        var known = new Dictionary<(NativeRegistryContext Context, string Xid), WotCapturedDependencyNode>();
        var sourceContexts = new HashSet<NativeRegistryContext>();
        var pending = new Queue<(WotCapturedDependencyNode Node, int Depth)>();
        long resultBytes = 0;

        void ChargeResult(long bytes)
        {
            resultBytes = checked(resultBytes + bytes);
            readBudget.CheckResultBytes(resultBytes);
        }

        async ValueTask<WotCapturedDependencyNode> Add(WotResolvedDocument document, Uri documentUri, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            ArgumentNullException.ThrowIfNull(document);
            ArgumentNullException.ThrowIfNull(documentUri);
            if (!documentUri.IsAbsoluteUri)
            {
                throw FederationJson.Invalid("A captured dependency document requires an absolute document URI.");
            }
            _ = WotJsonLdBaseResolver.JsonLdDocumentBase(document.Document, documentUri, readBudget, cancellationToken);
            if (!document.Context.IsImmutable)
            {
                throw FederationJson.Invalid("A dependency graph entry must retain an immutable captured revision.");
            }
            readBudget.CheckDepth(depth);
            readBudget.CheckHops(depth);
            var xid = DocumentTreeFormat.XidPath(FederationSyntax.Xid(document.DocumentResourceXid +
                "/versions/" + Uri.EscapeDataString(document.Version.VersionId)));
            WotPublicationClosure.RecheckGraphDocumentPolicy(document, xid, readBudget, cancellationToken);
            var key = (document.Context, xid);
            if (known.TryGetValue(key, out var existing))
            {
                var existingPolicy = existing.Document.RetainedPolicySource;
                if (!ReferenceEquals(existingPolicy, document.RetainedPolicySource) &&
                    (existingPolicy is null || !existingPolicy.SharesRetainedPublicationPolicy(document.RetainedPolicySource)))
                {
                    throw FederationJson.Invalid("A captured Version cannot be shared across different retained Publication policies.");
                }
                if (existing.Document.Version != document.Version || existing.Document.Kind != document.Kind ||
                    !string.Equals(existing.Document.Document.Base ?? existing.DocumentUri.AbsoluteUri,
                        document.Document.Base ?? documentUri.AbsoluteUri, StringComparison.Ordinal))
                {
                    throw FederationJson.Invalid("One captured Version has contradictory bytes, kind or document-base evidence.");
                }
                var retained = existing.Document.Document;
                if (!ReferenceEquals(retained, document.Document))
                {
                    readBudget.ChargeWork(Math.Min(retained.Length, document.Document.Length) + 1);
                    if (!retained.ExactBytes.SequenceEqual(document.Document.ExactBytes))
                    {
                        throw FederationJson.Invalid("One captured Version has contradictory bytes despite matching revision metadata.");
                    }
                }
                CheckCapturedDocumentUriConsistency(existing, documentUri, readBudget, cancellationToken);
                return existing;
            }
            if (sourceContexts.Add(document.Context)) { readBudget.ChargeSource(); }
            ChargeResult(document.Document.Length + Encoding.UTF8.GetByteCount(xid) +
                Encoding.UTF8.GetByteCount(documentUri.AbsoluteUri));
            var inventory = await discover(document, documentUri, contexts, readBudget).ConfigureAwait(false);
            var node = new WotCapturedDependencyNode(xid, document, documentUri, inventory);
            known.Add(key, node);
            nodes.Add(node);
            pending.Enqueue((node, depth));
            return node;
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            ArgumentNullException.ThrowIfNull(entry);
            var node = await Add(entry.Document, entry.DocumentUri, 0).ConfigureAwait(false);
            if (!rootKeys.Add((node.Document.Context, node.VersionXid)))
            {
                throw FederationJson.Invalid("A dependency graph cannot repeat an entry revision.");
            }
            roots.Add(node);
        }
        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            var node = current.Node;
            var selectorKeys = new HashSet<(string Pointer, string Property)>();
            foreach (var selector in node.Inventory.ProjectionSelectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                selectorKeys.Add((selector.Reference.SourcePointer, selector.Reference.PropertyName));
            }
            foreach (var reference in node.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (!reference.Target.IsDocumentLocal ||
                    selectorKeys.Contains((reference.SourcePointer, reference.PropertyName))) { continue; }
                _ = await resolveLocal(node, reference, contexts, readBudget).ConfigureAwait(false);
            }
            var rules = await readRules(node, contexts, readBudget).ConfigureAwait(false);
            foreach (var rule in rules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (rule.Source.Reference.Target.IsDocumentLocal)
                {
                    throw FederationJson.Invalid("A projection plan cannot include itself as a source.");
                }
            }
            var projections = rules.ToDictionary(rule => rule.Source.Reference.SourcePointer,
                rule => rule.Source, StringComparer.Ordinal);
            foreach (var dependency in node.Inventory.Dependencies)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var targetDepth = checked(current.Depth + 1);
                readBudget.CheckDepth(targetDepth);
                readBudget.CheckHops(targetDepth);
                if (dependency.Target.Source is not CapturedRegistryReadSource)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "Transitive WoT capture requires retained Registry sources rather than live bindings.");
                }
                capturedIdentities.CheckSource(dependency.Target.Source, cancellationToken);
                var reference = dependency.Reference;
                WotProjectionSourceOccurrence? projectionSource = null;
                if (reference.Operator == WotJsonLdBaseResolver.ProjectionVocabulary + "projects")
                {
                    if (!projections.TryGetValue(reference.SourcePointer, out projectionSource))
                    {
                        throw FederationJson.Invalid("A projection dependency has no source-derived manifest entry.");
                    }
                }
                var selected = await resolveTarget(node, dependency, projectionSource, contexts, readBudget).ConfigureAwait(false);
                var target = await Add(selected, reference.Target.DocumentUri, targetDepth).ConfigureAwait(false);
                ChargeResult(CountCapturedDependencyEdgeBytes(
                    Encoding.UTF8.GetByteCount(reference.SourcePointer),
                    Encoding.UTF8.GetByteCount(reference.Operator),
                    Encoding.UTF8.GetByteCount(reference.Href),
                    Encoding.UTF8.GetByteCount(node.VersionXid),
                    Encoding.UTF8.GetByteCount(target.VersionXid)));
                edges.Add(new(node, reference, target));
            }
        }
        CheckCapturedCompositionCycles(nodes, edges, readBudget, projectionsOnly: true, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var graph = new WotCapturedDependencyGraph(roots, nodes, edges, contexts) { CapturedIdentities = capturedIdentities };
        WotPublicationClosure.RecheckGraphDocumentPolicies(graph, readBudget, cancellationToken);
        return graph;
    }

    internal static long CountCapturedDependencyEdgeBytes(int pointerBytes, int operatorBytes, int hrefBytes,
        int sourceVersionBytes, int targetVersionBytes) =>
        (long)pointerBytes + operatorBytes + hrefBytes + sourceVersionBytes + targetVersionBytes;

    internal static void CheckCapturedDocumentUriConsistency(WotCapturedDependencyNode existing,
        Uri documentUri, FederationReadBudget budget,
        CancellationToken token)
    {
        if (WotReferenceUriResolver.ResolveTarget(existing.DocumentUri, documentUri).IsDocumentLocal) { return; }
        if (existing.Document.Kind == WotReferenceTargetKind.ThingDescription &&
            FederationJson.ParseSpan(existing.Document.Document.ExactBytes, budget, token).TryGetProperty("base", out _))
        {
            return;
        }
        var references = existing.Inventory.Links.Concat(existing.Inventory.ProjectionSources.Select(source => source.Reference));
        if (existing.Document.Document.Base is null)
        {
            references = references.Concat(existing.Inventory.OrdinaryReferences);
        }
        foreach (var reference in references)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var alternate = WotReferenceUriResolver.ResolveTarget(reference.Target.DocumentUri, documentUri);
            if (reference.Target.IsDocumentLocal != alternate.IsDocumentLocal)
            {
                throw FederationJson.Invalid("One captured Version has document URI aliases with conflicting reference locality.");
            }
        }
    }

    private static FederationException CompositionCycle(string message) =>
        new(FederationErrorCode.InvalidPackage, message, "composition-cycle");

    private static void CheckOverlayCycles(IReadOnlyList<WotCapturedDependencyNode> nodes,
        IReadOnlyList<WotCapturedDependencyEdge> edges, FederationReadBudget budget, CancellationToken token)
    {
        var targets = new Dictionary<WotAuthoredReferenceOccurrence, WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (edge.Reference.Operator == "tm:ref") { targets.Add(edge.Reference, edge.Target); }
        }
        var comparer = new GraphObjectIdentityComparer();
        var imports = new Dictionary<(WotCapturedDependencyNode Node, string Pointer),
            (WotCapturedDependencyNode Node, string Pointer)>(comparer);
        foreach (var node in nodes)
        {
            token.ThrowIfCancellationRequested();
            var selectors = new HashSet<(string, string)>();
            foreach (var selector in node.Inventory.ProjectionSelectors)
            {
                budget.ChargeWork(1L + selector.Reference.SourcePointer.Length);
                selectors.Add((selector.Reference.SourcePointer, selector.Reference.PropertyName));
            }
            foreach (var reference in node.Inventory.OrdinaryReferences)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + reference.SourcePointer.Length);
                // Binding discovery permits a missing fragment. Composition and manifest admission
                // reject it; it must not be treated as an implicit root import here.
                if (reference.Operator != "tm:ref" || !reference.Href.Contains('#', StringComparison.Ordinal) ||
                    selectors.Contains((reference.SourcePointer, reference.PropertyName))) { continue; }
                var target = node;
                if (!reference.Target.IsDocumentLocal && !targets.TryGetValue(reference, out target)) { continue; }
                var pointer = DecodeFragment(CompositionFragment(reference), budget, token);
                if (!imports.TryAdd((node, reference.SourcePointer), (target, pointer)))
                {
                    throw FederationJson.Invalid("An overlay object has competing Thing Model imports.");
                }
            }
        }
        // A document-level cycle is finite if the imported objects do not recursively import each other.
        var visited = new Dictionary<(WotCapturedDependencyNode, string), int>(comparer);
        var walk = 0;
        foreach (var start in imports.Keys)
        {
            token.ThrowIfCancellationRequested();
            walk++;
            var current = start;
            while (imports.TryGetValue(current, out var next))
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + current.Pointer.Length);
                if (!visited.TryAdd(current, walk))
                {
                    if (visited[current] == walk) { throw CompositionCycle("The captured Thing Model reference chain contains a cycle."); }
                    break;
                }
                current = next;
            }
        }
    }

    internal static void CheckCapturedCompositionCycles(IReadOnlyList<WotCapturedDependencyNode> nodes,
        IReadOnlyList<WotCapturedDependencyEdge> edges, FederationReadBudget budget, bool projectionsOnly, CancellationToken token)
    {
        var incoming = new Dictionary<WotCapturedDependencyNode, int>();
        var outgoing = new Dictionary<WotCapturedDependencyNode, List<WotCapturedDependencyNode>>();
        foreach (var node in nodes)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            incoming.Add(node, 0);
        }
        foreach (var edge in edges)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (edge.Reference.Operator != WotJsonLdBaseResolver.ProjectionVocabulary + "projects" &&
                (projectionsOnly || edge.Reference.Operator is not ("tm:extends" or "td:extends" or "tm:submodel" or "td:subthing")))
            {
                continue;
            }
            incoming[edge.Target]++;
            if (!outgoing.TryGetValue(edge.Source, out var targets))
            {
                targets = [];
                outgoing.Add(edge.Source, targets);
            }
            targets.Add(edge.Target);
        }
        var ready = new Queue<WotCapturedDependencyNode>();
        foreach (var node in nodes)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (incoming[node] == 0) { ready.Enqueue(node); }
        }
        var visited = 0;
        while (ready.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            visited++;
            if (!outgoing.TryGetValue(node, out var targets)) { continue; }
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (--incoming[target] == 0) { ready.Enqueue(target); }
            }
        }
        if (visited != nodes.Count)
        {
            throw CompositionCycle(projectionsOnly
                ? "The captured projection-source graph contains a cycle."
                : "The captured WoT composition contains a cycle.");
        }
        if (!projectionsOnly) { CheckOverlayCycles(nodes, edges, budget, token); }
    }
}
