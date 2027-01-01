// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XRegistry.Models;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    private readonly struct ProjectionProofObject(JsonObject? value)
    {
        internal int Count => value?.Count ?? -1;
        internal bool Contains(string key) => value?.ContainsKey(key) ?? false;

        internal string? Text(string key) =>
            value?[key] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

        internal ProjectionProofArray Array(string key) => new(value?[key] as JsonArray);
    }

    private readonly struct ProjectionProofArray(JsonArray? array)
    {
        internal int Count => array?.Count ?? -1;
        internal JsonArray? Direct => array;
        internal ProjectionProofObject this[int index] => new(array?[index] as JsonObject);
    }

    private const string ProjectionSchemaMap = "schemaDefinitions";
    private const string ProjectionSchemaMapIri = "https://www.w3.org/2019/wot/td#schemaDefinitions";
    private const string ProjectionSecurityMap = "securityDefinitions";
    private const string ProjectionSecurityMapIri = "https://www.w3.org/2019/wot/td#definesSecurityScheme";

    /// <summary>Prepares a marker-free envelope from captured projection selections, annotations and provenance.</summary>
    /// <remarks>Uses the plan's captured document location. Local references to root affordances and
    /// reusable schemas are rebound, copying support definitions when necessary. The result
    /// does not relocate forms or security and is not a validated ordinary TD or TM.</remarks>
    public static ValueTask<RegistryJson> PrepareAnnotatedProjectionEnvelopeAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode plan, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        PrepareCapturedProjectionEnvelopeAsync(graph, plan, capturedContexts, includeRouting: false,
            budget ?? new(), cancellationToken);

    /// <summary>Prepares an annotated envelope with relocated authored forms and qualified security definitions.</summary>
    /// <remarks>Forms authored by another routing owner are checked in their new context before rewriting.
    /// Host-supplied forms are not supported. This does not validate an ordinary TD or TM.</remarks>
    public static ValueTask<RegistryJson> PrepareRoutedProjectionEnvelopeAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode plan, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        PrepareCapturedProjectionEnvelopeAsync(graph, plan, capturedContexts, includeRouting: true,
            budget ?? new(), cancellationToken);

    internal static ValueTask<RegistryJson> PrepareRoutedProjectionEnvelopeWithExpandedNodesAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode plan,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms = null) =>
        PrepareCapturedProjectionEnvelopeAsync(graph, plan, capturedContexts, includeRouting: true,
            budget, cancellationToken, selectHostForms);

    internal static ValueTask<RegistryJson> PrepareAnnotatedProjectionEnvelopeWithExpandedNodesAsync(
        WotCapturedDependencyGraph graph, WotCapturedDependencyNode plan,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken) =>
        PrepareCapturedProjectionEnvelopeAsync(graph, plan, capturedContexts, includeRouting: false,
            budget, cancellationToken);

    /// <summary>Prepares a routed projection using host-selected forms already captured in the routing plan.</summary>
    /// <remarks>The host supplies a JSON Pointer to an object in the selection's captured routing plan.
    /// An empty pointer selects the plan root. Other objects must declare their own security.
    /// The callback runs only for winning bulk or predicate selections that require host forms.
    /// Cancellation stops waiting for an unfinished selection; the callback owns cancellation of its work.
    /// This method does not validate an ordinary TD or TM or acquire new documents.</remarks>
    public static ValueTask<RegistryJson> PrepareRoutedProjectionEnvelopeWithHostFormsAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode plan, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>> selectHostForms,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectHostForms);
        return PrepareCapturedProjectionEnvelopeAsync(graph, plan, capturedContexts, includeRouting: true,
            budget ?? new(), cancellationToken, selectHostForms);
    }

    /// <summary>Prepares a routed projection and returns it only after ordinary TD or TM validation succeeds.</summary>
    /// <remarks>
    /// Supply an ordinary WoT validator that throws on rejection. The validator receives the completed
    /// envelope, the plan's captured kind and URI, and the same read budget used to prepare the envelope.
    /// Validation is not built in. An optional host callback selects forms within the captured routing
    /// plan. This method does not resolve remaining ordinary references for the validator.
    /// Cancellation stops waiting for unfinished validation; the validator owns cancellation of its work.
    /// </remarks>
    public static async ValueTask<RegistryJson> ValidateRoutedProjectionEnvelopeAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode plan, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask> validate,
        FederationReadBudget? budget = null,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validate);
        var readBudget = budget ?? new();
        var protectedNodes = FindProtectedProjectionDependencies(graph, plan, readBudget, cancellationToken);
        var envelope = await PrepareCapturedProjectionEnvelopeAsync(graph, plan, capturedContexts, includeRouting: true,
            readBudget, cancellationToken, selectHostForms, protectedNodes).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var validation = validate(envelope, plan.Document.Kind, plan.DocumentUri, readBudget, cancellationToken);
        if (validation.IsCompletedSuccessfully)
        {
            validation.GetAwaiter().GetResult();
        }
        else
        {
            await validation.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        RecheckProjectionDependencyPolicies(protectedNodes, readBudget, cancellationToken);
        return envelope;
    }

    private static void RecheckProjectionDependencyPolicies(List<WotCapturedDependencyNode> protectedNodes,
        FederationReadBudget budget, CancellationToken token)
    {
        foreach (var node in protectedNodes)
        {
            token.ThrowIfCancellationRequested();
            WotPublicationClosure.RecheckGraphDocumentPolicy(node.Document, node.VersionXid, budget, token);
        }
    }

    private static List<WotCapturedDependencyNode> FindProtectedProjectionDependencies(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode plan, FederationReadBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(plan);
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(graph.Nodes.Count);
        if (!graph.Nodes.Any(node => node.Document.RetainedPolicySource is not null)) { return []; }
        var outgoing = new Dictionary<WotCapturedDependencyNode, List<WotCapturedDependencyNode>>(ReferenceEqualityComparer.Instance);
        foreach (var edge in graph.Edges)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!outgoing.TryGetValue(edge.Source, out var targets))
            {
                outgoing.Add(edge.Source, targets = []);
            }
            targets.Add(edge.Target);
        }
        var visited = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance) { plan };
        var pending = new Queue<WotCapturedDependencyNode>();
        var protectedNodes = new List<WotCapturedDependencyNode>();
        pending.Enqueue(plan);
        while (pending.TryDequeue(out var node))
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (node.Document.RetainedPolicySource is not null) { protectedNodes.Add(node); }
            if (!outgoing.TryGetValue(node, out var targets)) { continue; }
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (visited.Add(target)) { pending.Enqueue(target); }
            }
        }
        return protectedNodes;
    }

    internal static async ValueTask ValidateGraphProjectionEnvelopesAsync(WotCapturedDependencyGraph graph,
        IReadOnlyDictionary<Uri, FederationDocument> contexts,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask> validate,
        FederationReadBudget budget,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms,
        CancellationToken cancellationToken)
    {
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (node.Inventory.ProjectionSources.Count != 0)
            {
                await ValidateRoutedProjectionEnvelopeAsync(graph, node, contexts, validate, budget, selectHostForms, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask<RegistryJson> PrepareCapturedProjectionEnvelopeAsync(WotCapturedDependencyGraph graph,
        WotCapturedDependencyNode plan, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, bool includeRouting,
        FederationReadBudget readBudget, CancellationToken cancellationToken,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms = null,
        List<WotCapturedDependencyNode>? protectedNodes = null)
    {
        ArgumentNullException.ThrowIfNull(capturedContexts);
        protectedNodes ??= FindProtectedProjectionDependencies(graph, plan, readBudget, cancellationToken);
        RecheckProjectionDependencyPolicies(protectedNodes, readBudget, cancellationToken);
        var contexts = SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        Dictionary<(string Pointer, string Name), string>? planMeanings = null;
        var selections = await WotRegistryResolver.SelectGraphProjectionAffordancesAsync(graph, plan,
            contexts, readBudget, cancellationToken).ConfigureAwait(false);
        if (selectHostForms is not null)
        {
            var resolvedSelections = new List<WotProjectionAffordanceSelection>(selections.Count);
            foreach (var selection in selections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (selection.RoutingOrigin is not { AuthoredPointer: null } origin)
                {
                    resolvedSelections.Add(selection);
                    continue;
                }
                RecheckProjectionDependencyPolicies(protectedNodes, readBudget, cancellationToken);
                var pendingSelection = selectHostForms(selection, cancellationToken);
                var pointer = pendingSelection.IsCompletedSuccessfully
                    ? pendingSelection.Result
                    : await pendingSelection.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                RecheckProjectionDependencyPolicies(protectedNodes, readBudget, cancellationToken);
                if (pointer is null)
                {
                    throw FederationJson.Invalid("The projection host did not select forms for a winning affordance.");
                }
                readBudget.ChargeWork(1L + pointer.Length);
                if (pointer.Length != 0 && !pointer.StartsWith('/'))
                {
                    throw FederationJson.Invalid("The projection host must supply a JSON Pointer within the captured routing plan.");
                }
                var routedSelection = selection with
                {
                    RoutingOrigin = origin with { AuthoredPointer = pointer, IsSelector = pointer.Length != 0, IsHostSelected = true }
                };
                if (await WotRegistryResolver.FindProjectionAuthoredFormsMemberAsync(routedSelection, contexts,
                        readBudget, cancellationToken).ConfigureAwait(false) is null)
                {
                    throw FederationJson.Invalid("The projection host selected an object without forms.");
                }
                resolvedSelections.Add(routedSelection);
            }
            selections = resolvedSelections;
        }
        var categories = new Dictionary<string, List<WotProjectionAffordanceSelection>>(StringComparer.Ordinal);
        List<WotProjectionAffordanceSelection>? pendingRoutes = null;
        var reservedNames = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var known = new Dictionary<WotResolvedDocument, HashSet<string>>(ReferenceEqualityComparer.Instance);
        var owners = new Dictionary<WotResolvedDocument, WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var externalTargets = new Dictionary<WotAuthoredReferenceOccurrence, WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var outputUri = DocumentUriReference.Serialize(FederationJson.WithoutFragment(plan.DocumentUri));
        var selectedPointers = new Dictionary<WotResolvedDocument, Dictionary<string, string>>(ReferenceEqualityComparer.Instance);
        foreach (var edge in graph.Edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (!externalTargets.TryAdd(edge.Reference, edge.Target))
            {
                throw FederationJson.Invalid("The captured projection has competing external reference targets.");
            }
        }
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (!owners.TryAdd(node.Document, node))
            {
                throw FederationJson.Invalid("A captured projection contains competing definition owners.");
            }
        }
        foreach (var selection in selections)
        {
            AddSelection(selection);
            if (!known.TryGetValue(selection.Owner, out var pointers))
            {
                pointers = new(StringComparer.Ordinal);
                known.Add(selection.Owner, pointers);
            }
            readBudget.ChargeWork(1L + selection.SourcePointer.Length);
            pointers.Add(selection.SourcePointer);
        }
        var mapCategories = new Dictionary<(WotResolvedDocument Owner, string Map), string>();
        var copiedNames = new Dictionary<(WotResolvedDocument Owner, string Pointer), string>();
        var retainedPlanSchemaPointers = new Dictionary<string, string>(StringComparer.Ordinal);
        var replacedFormMembers = new Dictionary<WotProjectionAffordanceSelection, string?>(ReferenceEqualityComparer.Instance);
        var routedFormPointers = new Dictionary<WotProjectionAffordanceSelection, string?>(ReferenceEqualityComparer.Instance);
        var excludedByOwner = new Dictionary<WotResolvedDocument, Dictionary<string, string?>>(ReferenceEqualityComparer.Instance);
        string? authoredSchemaMap = null;
        var inspectedSchemaMap = false;
        foreach (var selection in includeRouting ? selections : [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (selection.RoutingOrigin is { AuthoredPointer: { } authoredPointer })
            {
                var formsMember = await WotRegistryResolver.FindProjectionAuthoredFormsMemberAsync(selection, contexts,
                    readBudget, cancellationToken).ConfigureAwait(false);
                var formsPointer = formsMember is null ? null :
                    AppendPointer(authoredPointer, formsMember, readBudget, cancellationToken);
                routedFormPointers.Add(selection, formsPointer);
                if (formsPointer is null && selection.Source is not null &&
                    plan.Document.Kind == WotReferenceTargetKind.ThingDescription)
                {
                    throw FederationJson.Invalid("An imported Thing Description affordance requires source forms.");
                }
                if (formsPointer is not null && !WotRegistryResolver.ProjectionFormsShareDefinitionOwner(selection))
                {
                    replacedFormMembers.Add(selection, await FindDefinitionMemberAsync(selection,
                        WotRegistryResolver.ProjectionFormIri).ConfigureAwait(false));
                }
            }
            if (!excludedByOwner.TryGetValue(selection.Owner, out var excluded))
            {
                excluded = new(StringComparer.Ordinal);
                excludedByOwner.Add(selection.Owner, excluded);
            }
            var excludedPointer = ReplacedFormPointer(selection);
            // A retained copy still needs its original form dependencies, even if another selection replaces them.
            if (!excluded.TryAdd(selection.SourcePointer, excludedPointer) && excludedPointer is null)
            {
                excluded[selection.SourcePointer] = null;
            }
        }
        foreach (var selection in selections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            var owner = owners[selection.Owner];
            await AddSupportAsync(owner, selection.DefinitionDocumentUri ?? owner.DocumentUri, selection.Source,
                selection.SourcePointer, ReplacedFormPointer(selection)).ConfigureAwait(false);
            if (replacedFormMembers.ContainsKey(selection) &&
                routedFormPointers[selection] is { } independentFormsPointer && selection.RoutingOrigin is { } routingOwner)
            {
                await AddSupportAsync(owners[routingOwner.Owner], routingOwner.DocumentUri,
                    ReferenceEquals(routingOwner.Owner, plan.Document) ? null : selection.Source, independentFormsPointer, null)
                    .ConfigureAwait(false);
            }
        }

        async ValueTask AddSupportAsync(WotCapturedDependencyNode owner, Uri documentUri,
            WotProjectionSourceSelectionRule? source, string definitionPointer, string? excludedPointer)
        {
            if (owner.Inventory.OrdinaryReferences.Count == 0) { return; }
            var dependencies = await WotRegistryResolver.ReadRetainedProjectionLocalDependenciesAsync(graph, owner,
                definitionPointer, transitive: true, excludedPointer, readBudget,
                cancellationToken, excludedByOwner.GetValueOrDefault(owner.Document)).ConfigureAwait(false);
            foreach (var dependency in dependencies)
            {
                await AddSupportDefinitionAsync(owner, documentUri, source, dependency.TargetPointer,
                    dependency.Target.Value).ConfigureAwait(false);
            }
        }

        async ValueTask AddSupportDefinitionAsync(WotCapturedDependencyNode owner, Uri documentUri,
            WotProjectionSourceSelectionRule? source, string pointer, JsonElement definition)
        {
            if (!known.TryGetValue(owner.Document, out var pointers))
            {
                pointers = new(StringComparer.Ordinal);
                known.Add(owner.Document, pointers);
            }
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + pointer.Length);
            if (!pointers.Add(pointer)) { return; }
            var separator = pointer.Length == 0 ? -1 : pointer.IndexOf('/', 1);
            if (separator < 0 || pointer.IndexOf('/', separator + 1) >= 0 ||
                definition.ValueKind != JsonValueKind.Object)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "Only captured entries in supported root maps can be copied as projection support definitions.");
            }
            var map = DecodePointerToken(pointer[1..separator], cancellationToken);
            var key = (owner.Document, map);
            readBudget.ChargeWork(1L + map.Length);
            if (!mapCategories.TryGetValue(key, out var category))
            {
                var iri = await ReadProjectionMemberMeaningAsync(owner.Document.Document, "", map, documentUri).ConfigureAwait(false);
                category = iri switch
                {
                    "https://www.w3.org/2019/wot/td#hasPropertyAffordance" => "properties",
                    "https://www.w3.org/2019/wot/td#hasActionAffordance" => "actions",
                    "https://www.w3.org/2019/wot/td#hasEventAffordance" => "events",
                    ProjectionSchemaMapIri => ProjectionSchemaMap,
                    _ => throw new FederationException(FederationErrorCode.UnsupportedOperation,
                        "The local dependency is not in a supported captured root map.")
                };
                mapCategories.Add(key, category);
            }
            if (category == ProjectionSchemaMap && !inspectedSchemaMap)
            {
                inspectedSchemaMap = true;
                var root = ReadAuthoredPlanRoot();
                foreach (var member in root.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (member.Name.StartsWith('@')) { continue; }
                    if (await ReadProjectionMemberMeaningAsync(plan.Document.Document, "", member.Name)
                        .ConfigureAwait(false) != ProjectionSchemaMapIri) { continue; }
                    if (authoredSchemaMap is not null || member.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw FederationJson.Invalid("The projection plan has competing or invalid schema-definition maps.");
                    }
                    authoredSchemaMap = member.Name;
                    var reserved = GetReservedNames(ProjectionSchemaMap);
                    foreach (var schema in member.Value.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + schema.Name.Length);
                        reserved.Add(schema.Name);
                    }
                }
            }
            if (category == ProjectionSchemaMap && ReferenceEquals(owner.Document, plan.Document) &&
                map == authoredSchemaMap)
            {
                retainedPlanSchemaPointers.Add(pointer, pointer);
                return;
            }
            var original = DecodePointerToken(pointer[(separator + 1)..], cancellationToken);
            var name = WotRegistryResolver.AllocateProjectionSupportName(original,
                source?.Source.SourceName ?? "plan", pointer, GetReservedNames(category),
                readBudget, cancellationToken);
            copiedNames.Add((owner.Document, pointer), name);
            AddSelection(new(owner.Document, pointer, category, name, definition,
                category == ProjectionSchemaMap ? null : source, null, [])
            {
                DefinitionDocumentUri = documentUri,
                RoutingOrigin = new(owner.Document, documentUri, pointer)
            });
        }
        var routed = new Dictionary<WotProjectionAffordanceSelection, WotProjectionRoutedAffordance>(ReferenceEqualityComparer.Instance);
        var importedVariables = new Dictionary<WotProjectionAffordanceSelection, Dictionary<string, WotProjectionUriVariable>>(
            ReferenceEqualityComparer.Instance);
        var checkedVariableSchemas = new HashSet<(WotResolvedDocument Owner, string Pointer)>();
        var activeVariableSchemas = new HashSet<(WotCapturedDependencyNode Owner, string Pointer)>();
        var responseNames = new Dictionary<WotProjectionAffordanceSelection,
            Dictionary<(string Pointer, string Member), (string Href, string Output)>>(ReferenceEqualityComparer.Instance);
        var schemes = new Dictionary<string, WotProjectionFormSecurityScheme>(StringComparer.Ordinal);
        string? authoredSecurityMap = null;
        WotProjectionRoutedAffordance? routedPlanRoot = null;
        if (includeRouting)
        {
            var rootFragment = await WotRegistryResolver.SelectFragmentAsync(plan.Document, "#", readBudget,
                cancellationToken).ConfigureAwait(false);
            var planRoot = new WotProjectionAffordanceSelection(plan.Document, "", "", "", rootFragment.Value, null, null, [])
            {
                DefinitionDocumentUri = plan.DocumentUri,
                RoutingOrigin = new(plan.Document, plan.DocumentUri, "")
            };
            JsonElement? planVariables = null;
            long retainedSchemes = 0;
            var affordances = categories.Where(pair => pair.Key != ProjectionSchemaMap).SelectMany(pair => pair.Value);
            pendingRoutes = affordances.Prepend(planRoot).ToList();
            for (var routeIndex = 0; routeIndex < pendingRoutes.Count; routeIndex++)
            {
                var selection = pendingRoutes[routeIndex];
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (routedFormPointers.TryGetValue(selection, out var authoredFormsPointer) ? authoredFormsPointer is null :
                    await WotRegistryResolver.FindProjectionAuthoredFormsMemberAsync(selection, contexts, readBudget,
                        cancellationToken).ConfigureAwait(false) is null) { continue; }
                var origin = selection.RoutingOrigin!;
                var sourceName = ReferenceEquals(origin.Owner, plan.Document) ? null : selection.Source?.Source.SourceName;
                var prepared = await WotRegistryResolver.PrepareProjectionAffordanceRoutingCoreAsync(selection, sourceName,
                    contexts, requireSameOwner: false, readBudget, cancellationToken).ConfigureAwait(false);
                foreach (var route in prepared.Routing.Routes)
                {
                    foreach (var variable in route.UriVariables)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var variablePointer = variable.Origin.AuthoredPointer!;
                        readBudget.ChargeWork(1L + variablePointer.Length);
                        if (checkedVariableSchemas.Add((variable.Origin.Owner, variablePointer)))
                        {
                            var variableOwner = owners[variable.Origin.Owner];
                            if (variableOwner.Inventory.OrdinaryReferences.Count != 0)
                            {
                                await WotRegistryResolver.CheckProjectionSchemaAsync(variableOwner, variable.Definition,
                                    variablePointer, (pointer, depth) => CheckReferencedVariableSchemaAsync(variableOwner, pointer, depth),
                                    contexts, readBudget, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        readBudget.ChargeWork(1L + variable.ScopePointer.Length + selection.SourcePointer.Length);
                        var sameOwner = WotRegistryResolver.ProjectionFormsShareDefinitionOwner(selection);
                        var retainsAffordanceScope = variable.ScopePointer.Length != 0 &&
                            sameOwner && variable.ScopePointer == selection.SourcePointer;
                        var retainsPlanScope = sameOwner && ReferenceEquals(origin.Owner, plan.Document) &&
                            variable.ScopePointer.Length == 0;
                        if (!retainsAffordanceScope && !retainsPlanScope)
                        {
                            if (!importedVariables.TryGetValue(selection, out var variables))
                            {
                                variables = new(StringComparer.Ordinal);
                                importedVariables.Add(selection, variables);
                            }
                            if (!variables.TryAdd(variable.Name, variable)) { continue; }
                            var pointer = variable.Origin.AuthoredPointer!;
                            var variableOwner = owners[origin.Owner];
                            await AddSupportAsync(variableOwner, origin.DocumentUri,
                                ReferenceEquals(origin.Owner, plan.Document) ? null : selection.Source, pointer, null)
                                .ConfigureAwait(false);
                        }
                    }
                }
                if (prepared.Routing.Routes.Any(route => route.SecurityVariables is not null))
                {
                    planVariables ??= await ReadOutputVariableMapAsync(planRoot).ConfigureAwait(false);
                    var definitionVariables = ReferenceEquals(selection, planRoot) ? default :
                        await ReadOutputVariableMapAsync(selection).ConfigureAwait(false);
                    importedVariables.TryGetValue(selection, out var copiedVariables);
                    foreach (var route in prepared.Routing.Routes)
                    {
                        if (route.SecurityVariables is not { } securityVariables) { continue; }
                        foreach (var name in securityVariables)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + name.Length);
                            if ((planVariables.Value.ValueKind == JsonValueKind.Object &&
                                    planVariables.Value.TryGetProperty(name, out _)) ||
                                (definitionVariables.ValueKind == JsonValueKind.Object &&
                                    definitionVariables.TryGetProperty(name, out _)) ||
                                copiedVariables?.ContainsKey(name) == true)
                            {
                                throw FederationJson.Invalid("An output form URI variable cannot be declared for both data and security.");
                            }
                        }
                    }
                }
                var responses = await WotRegistryResolver.ReadProjectionFormResponseSchemasAsync(selection, contexts,
                    readBudget, cancellationToken).ConfigureAwait(false);
                if (responses.Count != 0)
                {
                    var routingNode = owners[origin.Owner];
                    var names = new Dictionary<(string Pointer, string Member), (string Href, string Output)>();
                    foreach (var response in responses)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + response.DefinitionPointer.Length);
                        var key = (origin.Owner, response.DefinitionPointer);
                        if (ReferenceEquals(origin.Owner, plan.Document))
                        {
                            if (!retainedPlanSchemaPointers.ContainsKey(response.DefinitionPointer))
                            {
                                await AddSupportDefinitionAsync(routingNode, origin.DocumentUri, null,
                                    response.DefinitionPointer, response.Definition).ConfigureAwait(false);
                                await AddSupportAsync(routingNode, origin.DocumentUri, null, response.DefinitionPointer,
                                    null).ConfigureAwait(false);
                            }
                            continue;
                        }
                        if (!copiedNames.TryGetValue(key, out var name))
                        {
                            await AddSupportDefinitionAsync(routingNode, origin.DocumentUri, selection.Source,
                                response.DefinitionPointer, response.Definition).ConfigureAwait(false);
                            await AddSupportAsync(routingNode, origin.DocumentUri, selection.Source, response.DefinitionPointer,
                                null).ConfigureAwait(false);
                            name = copiedNames[key];
                        }
                        if (name != response.Name)
                        {
                            names.Add((response.ResponsePointer, response.Member), (response.Name, name));
                        }
                    }
                    if (names.Count != 0) { responseNames.Add(selection, names); }
                }
                if (ReferenceEquals(selection, planRoot))
                {
                    routedPlanRoot = prepared;
                    var formsPointer = AppendPointer("", prepared.FormsMember!, readBudget, cancellationToken);
                    await AddSupportAsync(plan, origin.DocumentUri, null, formsPointer, null).ConfigureAwait(false);
                }
                else { routed.Add(selection, prepared); }
                foreach (var scheme in prepared.Routing.SecurityDefinitions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + scheme.Name.Length);
                    if (schemes.TryAdd(scheme.Name, scheme))
                    {
                        retainedSchemes += (long)Encoding.UTF8.GetByteCount(scheme.Name) +
                            Encoding.UTF8.GetByteCount(scheme.AuthoredDefinition.GetRawText()) +
                            Encoding.UTF8.GetByteCount(scheme.Definition.GetRawText());
                        readBudget.CheckResultBytes(retainedSchemes);
                    }
                    else
                    {
                        var retained = schemes[scheme.Name].Origin!;
                        var current = scheme.Origin!;
                        readBudget.ChargeWork(1L + retained.DocumentUri.OriginalString.Length +
                            current.DocumentUri.OriginalString.Length + (retained.AuthoredPointer?.Length ?? 0) +
                            (current.AuthoredPointer?.Length ?? 0));
                        if (!ReferenceEquals(retained.Owner, current.Owner) ||
                            retained.DocumentUri.OriginalString != current.DocumentUri.OriginalString ||
                            retained.AuthoredPointer != current.AuthoredPointer)
                        {
                            throw FederationJson.Invalid("One qualified form security name identifies different captured definitions.");
                        }
                    }
                }
            }
            if (schemes.Count != 0)
            {
                var root = ReadAuthoredPlanRoot();
                foreach (var member in root.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (member.Name.StartsWith('@')) { continue; }
                    if (await ReadProjectionMemberMeaningAsync(plan.Document.Document, "", member.Name)
                        .ConfigureAwait(false) != ProjectionSecurityMapIri) { continue; }
                    if (authoredSecurityMap is not null || member.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw FederationJson.Invalid("The projection plan has competing or invalid security-definition maps.");
                    }
                    authoredSecurityMap = member.Name;
                }
            }
        }
        var limits = new RegistryJsonLimits
        {
            MaxBytes = readBudget.Limits.MaxResultBytes,
            MaxDepth = readBudget.Limits.MaxJsonDepth
        };
        try
        {
            var maps = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var (category, items) in categories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteStartObject(category);
                    foreach (var selection in items)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        FederationJson.CountWork(selection.Definition, readBudget, cancellationToken);
                        writer.WritePropertyName(selection.Name);
                        selection.Definition.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                if (schemes.Count != 0)
                {
                    writer.WriteStartObject(ProjectionSecurityMap);
                    foreach (var scheme in schemes.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        FederationJson.CountWork(scheme.AuthoredDefinition, readBudget, cancellationToken);
                        writer.WritePropertyName(scheme.Name);
                        scheme.AuthoredDefinition.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }, limits);
            var outputNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var provisional = PrepareProjectionEnvelope(plan, maps, contexts, outputNames, authoredSchemaMap, authoredSecurityMap,
                readBudget, cancellationToken);
            var authored = plan.Document.Document;
            var output = CreateProjectionProbeDocument(provisional, authored, readBudget);
            if (retainedPlanSchemaPointers.Count != 0)
            {
                selectedPointers.Add(plan.Document, new(retainedPlanSchemaPointers, StringComparer.Ordinal));
            }
            foreach (var selection in categories.Values.SelectMany(items => items))
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + selection.SourcePointer.Length);
                if (!selectedPointers.TryGetValue(selection.Owner, out var pointers))
                {
                    pointers = new(StringComparer.Ordinal);
                    selectedPointers.Add(selection.Owner, pointers);
                }
                var mapPointer = AppendPointer("", outputNames[selection.Category], readBudget, cancellationToken);
                pointers.TryAdd(selection.SourcePointer, AppendPointer(mapPointer, selection.Name, readBudget, cancellationToken));
            }
            var amended = new Dictionary<string, Dictionary<string, RegistryJson>>(StringComparer.Ordinal);
            long retainedBytes = 0;
            foreach (var (category, items) in categories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var map = outputNames[category];
                var pointer = AppendPointer("", map, readBudget, cancellationToken);
                var definitions = new Dictionary<string, RegistryJson>(StringComparer.Ordinal);
                amended.Add(map, definitions);
                foreach (var selection in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var target = AppendPointer(pointer, selection.Name, readBudget, cancellationToken);
                    var definition = await RelocateProjectionDefinitionContextCoreAsync(selection, output, plan.DocumentUri,
                        target, contexts, DefinitionAnnotations.All | DefinitionAnnotations.Provenance,
                        readBudget, cancellationToken).ConfigureAwait(false);
                    if (importedVariables.TryGetValue(selection, out var variables))
                    {
                        definition = await InstallImportedVariablesAsync(selection, variables, definition, provisional,
                            map, target, limits, selectedPointers, outputUri).ConfigureAwait(false);
                    }
                    if (routed.TryGetValue(selection, out var routing))
                    {
                        if (WotRegistryResolver.ProjectionFormsShareDefinitionOwner(selection))
                        {
                            var memberName = routing.FormsMember!;
                            var forms = routing.Definition.RootElement.GetProperty(memberName);
                            definition = InstallMember(definition.RootElement, memberName, forms, limits);
                        }
                        else
                        {
                            definition = await InstallIndependentlyOwnedFormsAsync(selection, routing, definition, provisional,
                                map, target, limits, selectedPointers, outputUri).ConfigureAwait(false);
                        }
                    }
                    var owner = owners[selection.Owner];
                    var replacements = WotRegistryResolver.ProjectionFormsShareDefinitionOwner(selection)
                        ? responseNames.GetValueOrDefault(selection) : null;
                    var replaced = ReplacedFormPointer(selection);
                    var remainingBytes = RemainingDefinitionBytes(selection.Name);
                    replacements = CollectExternalReferences(owner, selection.SourcePointer, replacements, replaced, remainingBytes);
                    if (owner.Inventory.OrdinaryReferences.Count != 0 || replacements is not null)
                    {
                        var dependencies = await WotRegistryResolver.ReadRetainedProjectionLocalDependenciesAsync(graph,
                            owner, selection.SourcePointer, transitive: false, replaced, readBudget,
                            cancellationToken).ConfigureAwait(false);
                        if (dependencies.Count != 0 || replacements is not null)
                        {
                            definition = WotRegistryResolver.RewriteProjectionDefinitionReferences(definition.RootElement,
                                selection.SourcePointer, dependencies, selectedPointers[selection.Owner], outputUri,
                                readBudget, cancellationToken, replacements, remainingBytes);
                        }
                    }
                    retainedBytes += (long)Encoding.UTF8.GetByteCount(selection.Name) + definition.EncodedByteCount;
                    readBudget.CheckResultBytes(retainedBytes);
                    definitions.Add(selection.Name, definition);
                }
            }
            if (authoredSchemaMap is not null && retainedPlanSchemaPointers.Count != 0 && plan.Inventory.OrdinaryReferences.Count != 0)
            {
                if (!amended.TryGetValue(authoredSchemaMap, out var definitions))
                {
                    definitions = new(StringComparer.Ordinal);
                    amended.Add(authoredSchemaMap, definitions);
                }
                var schemas = provisional.RootElement.GetProperty(authoredSchemaMap);
                foreach (var pointer in retainedPlanSchemaPointers.Keys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + pointer.Length);
                    var dependencies = await WotRegistryResolver.ReadRetainedProjectionLocalDependenciesAsync(graph, plan,
                        pointer, transitive: false, null, readBudget, cancellationToken).ConfigureAwait(false);
                    var name = DecodePointerToken(pointer[(pointer.LastIndexOf('/') + 1)..], cancellationToken);
                    var remainingBytes = RemainingDefinitionBytes(name);
                    var external = CollectExternalReferences(plan, pointer, null, maxOutputBytes: remainingBytes);
                    if (dependencies.Count == 0 && external is null) { continue; }
                    var schema = WotRegistryResolver.RewriteProjectionDefinitionReferences(schemas.GetProperty(name), pointer,
                        dependencies, selectedPointers[plan.Document], outputUri, readBudget, cancellationToken, external,
                        remainingBytes);
                    retainedBytes += (long)Encoding.UTF8.GetByteCount(name) + schema.EncodedByteCount;
                    readBudget.CheckResultBytes(retainedBytes);
                    definitions.Add(name, schema);
                }
            }

            int RemainingDefinitionBytes(string name)
            {
                var reservedBytes = retainedBytes + Encoding.UTF8.GetByteCount(name);
                readBudget.CheckResultBytes(reservedBytes + 1);
                return (int)(limits.MaxBytes - reservedBytes);
            }

            var relocatedSecurity = schemes.Count == 0 ? null : await RelocateProjectionSecurityDefinitionsCoreAsync(
                schemes.Values.ToList(), output, plan.DocumentUri,
                AppendPointer("", outputNames[ProjectionSecurityMap], readBudget, cancellationToken),
                contexts, readBudget, cancellationToken).ConfigureAwait(false);
            var preparedSchemes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (relocatedSecurity is not null)
            {
                foreach (var entry in relocatedSecurity.RootElement.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + entry.Name.Length);
                    preparedSchemes.Add(entry.Name, entry.Value);
                }
            }

            JsonElement planForms = default;
            if (routedPlanRoot is { FormsMember: { } rootFormsMember })
            {
                planForms = routedPlanRoot.Definition.RootElement.GetProperty(rootFormsMember);
                if (plan.Inventory.OrdinaryReferences.Count != 0)
                {
                    var pointer = AppendPointer("", rootFormsMember, readBudget, cancellationToken);
                    var dependencies = await WotRegistryResolver.ReadRetainedProjectionLocalDependenciesAsync(graph, plan,
                        pointer, transitive: false, null, readBudget, cancellationToken).ConfigureAwait(false);
                    var external = CollectExternalReferences(plan, pointer, null);
                    if (dependencies.Count != 0 || external is not null)
                    {
                        planForms = WotRegistryResolver.RewriteProjectionDefinitionReferences(planForms, pointer,
                            dependencies, GetMappedPointers(selectedPointers, plan.Document), outputUri, readBudget,
                            cancellationToken, external).RootElement;
                    }
                }
            }
            var checkRouting = routed.Count != 0 || routedPlanRoot is not null;
            var envelopeLimits = checkRouting
                ? limits with { MaxBytes = Math.Min(limits.MaxBytes, readBudget.Limits.MaxObjectBytes) }
                : limits;
            var preparedEnvelope = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in provisional.RootElement.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (routedPlanRoot?.FormsMember == member.Name)
                    {
                        FederationJson.CountWork(planForms, readBudget, cancellationToken);
                        writer.WritePropertyName(member.Name);
                        planForms.WriteTo(writer);
                        continue;
                    }
                    if (relocatedSecurity is not null && member.Name == outputNames[ProjectionSecurityMap])
                    {
                        writer.WriteStartObject(member.Name);
                        foreach (var entry in member.Value.EnumerateObject())
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + entry.Name.Length);
                            writer.WritePropertyName(entry.Name);
                            var value = preparedSchemes.GetValueOrDefault(entry.Name, entry.Value);
                            FederationJson.CountWork(value, readBudget, cancellationToken);
                            value.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                        continue;
                    }
                    if (!amended.TryGetValue(member.Name, out var definitions))
                    {
                        FederationJson.CountWork(member.Value, readBudget, cancellationToken);
                        member.WriteTo(writer);
                        continue;
                    }
                    writer.WriteStartObject(member.Name);
                    foreach (var entry in member.Value.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + entry.Name.Length);
                        if (definitions.TryGetValue(entry.Name, out var definition))
                        {
                            writer.WritePropertyName(entry.Name);
                            definition.RootElement.WriteTo(writer);
                        }
                        else
                        {
                            FederationJson.CountWork(entry.Value, readBudget, cancellationToken);
                            entry.WriteTo(writer);
                        }
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }, envelopeLimits);
            if (checkRouting)
            {
                var formsToCheck = new List<(string Pointer, WotProjectionFormRoute Route)>();
                var responsesToCheck = new List<(string Pointer, string Name)>();
                if (routedPlanRoot is not null)
                {
                    AddFormsToCheck("", routedPlanRoot.FormsMember!, routedPlanRoot);
                }
                foreach (var (selection, routing) in routed)
                {
                    var map = AppendPointer("", outputNames[selection.Category], readBudget, cancellationToken);
                    var target = AppendPointer(map, selection.Name, readBudget, cancellationToken);
                    var member = WotRegistryResolver.ProjectionFormsShareDefinitionOwner(selection)
                        ? routing.FormsMember!
                        : IndependentOutputFormMember(selection);
                    AddFormsToCheck(target, member, routing);
                    if (responseNames.TryGetValue(selection, out var names))
                    {
                        var authoredForms = AppendPointer(selection.RoutingOrigin!.AuthoredPointer!, routing.FormsMember!,
                            readBudget, cancellationToken);
                        var outputForms = AppendPointer(target, member, readBudget, cancellationToken);
                        foreach (var (occurrence, reference) in names)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + occurrence.Pointer.Length + outputForms.Length);
                            responsesToCheck.Add((outputForms + occurrence.Pointer[authoredForms.Length..], reference.Output));
                        }
                    }
                }

                void AddFormsToCheck(string target, string member, WotProjectionRoutedAffordance routing)
                {
                    var forms = AppendPointer(target, member, readBudget, cancellationToken);
                    for (var index = 0; index < routing.Routing.Routes.Count; index++)
                    {
                        var pointer = AppendPointer(forms, index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            readBudget, cancellationToken);
                        formsToCheck.Add((pointer, routing.Routing.Routes[index]));
                    }
                }

                var documentBase = JsonLdDocumentBase(authored, plan.DocumentUri, readBudget, cancellationToken);
                var nodes = ExpandProjectionNodes(preparedEnvelope.RootElement, documentBase, contexts, readBudget, cancellationToken);
                CheckForms(pointer => new ProjectionProofObject(
                    GetExpandedProjectionNode(nodes, pointer, readBudget, cancellationToken)));

                string SecuritySchemePointer(WotProjectionFormSecurityScheme scheme)
                {
                    var map = AppendPointer("", outputNames[ProjectionSecurityMap], readBudget, cancellationToken);
                    return AppendPointer(map, scheme.Name, readBudget, cancellationToken);
                }

                void CheckForms(Func<string, ProjectionProofObject> expand)
                {
                    foreach (var scheme in schemes.Values)
                    {
                        if (scheme.EndpointTargets is null && scheme.ComboDependencies is null) { continue; }
                        var pointer = SecuritySchemePointer(scheme);
                        var expanded = expand(pointer);
                        if (scheme.ComboDependencies is { } combo)
                        {
                            if (!RetainsQualifiedDependencies(expanded.Array(combo.Term), combo.Names))
                            {
                                throw FederationJson.Invalid("The output does not preserve the security combination dependencies.");
                            }
                        }
                        if (scheme.EndpointTargets is not { } endpoints) { continue; }
                        foreach (var (term, endpoint) in endpoints)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + term.Length + endpoint.Length);
                            var targets = expanded.Array(term);
                            if (targets.Count != 1 ||
                                !RetainsFormValue(targets[0], endpoint, isTarget: true))
                            {
                                throw FederationJson.Invalid("The output does not preserve the security endpoint meaning.");
                            }
                        }
                    }
                    foreach (var (pointer, expected) in formsToCheck)
                    {
                        var expanded = expand(pointer);
                        var target = expected.TargetReference;
                        readBudget.ChargeWork(1L + target.Length);
                        var targets = expanded.Array(WotRegistryResolver.ProjectionFormTargetIri);
                        if (targets.Count != 1 ||
                            !RetainsFormValue(targets[0], target, isTarget: true, allowIdentifier: expected.Target is not null))
                        {
                            throw FederationJson.Invalid("The output does not preserve the form target meaning.");
                        }
                        if (!RetainsFormSecurity(expanded.Array(WotRegistryResolver.ProjectionSecurityIri), expected.Security))
                        {
                            throw FederationJson.Invalid("The output does not preserve the form security meaning.");
                        }
                    }
                    foreach (var (pointer, expected) in responsesToCheck)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + expected.Length);
                        var response = expand(pointer);
                        var schemas = response.Array(WotRegistryResolver.ProjectionResponseSchemaIri);
                        if (schemas.Count != 1 ||
                            !RetainsFormValue(schemas[0], expected, isTarget: false))
                        {
                            throw FederationJson.Invalid("The output does not preserve the qualified response schema reference.");
                        }
                    }
                }
            }
            RecheckProjectionDependencyPolicies(protectedNodes, readBudget, cancellationToken);
            return preparedEnvelope;
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The annotated projection envelope exceeds the result budget.", innerException: exception);
        }

        JsonElement ReadAuthoredPlanRoot() => ReadProjectionDocument(plan.Document.Document, readBudget, cancellationToken);

        ValueTask<string?> ReadProjectionMemberMeaningAsync(FederationDocument document, string pointer, string name,
            Uri? documentUri = null, Dictionary<(string Pointer, string Name), string>? indexed = null)
        {
            var uri = documentUri ?? plan.DocumentUri;
            if (indexed is null && ReferenceEquals(document, plan.Document.Document) &&
                string.Equals(uri.OriginalString, plan.DocumentUri.OriginalString, StringComparison.Ordinal))
            {
                indexed = planMeanings ??= ReadExpandedProjectionMeanings(document, uri, contexts, readBudget, cancellationToken);
            }
            if (indexed is null)
            {
                return ValueTask.FromResult(ReadExpandedProjectionMemberIri(document, pointer, name, uri, contexts,
                    readBudget, cancellationToken));
            }
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + pointer.Length + name.Length);
            return ValueTask.FromResult(indexed.GetValueOrDefault((pointer, name)));
        }

        bool RetainsQualifiedDependencies(ProjectionProofArray actual, IReadOnlyList<string> expected)
        {
            if (actual.Count != expected.Count) { return false; }
            var remaining = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in expected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length);
                remaining.Add(name);
            }
            for (var index = 0; index < actual.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var value = actual[index];
                var name = value.Text(value.Contains("@id") ? "@id" : "@value");
                if (name is null) { return false; }
                readBudget.ChargeWork(1L + name.Length);
                if (!RetainsFormValue(value, name, isTarget: false) || !remaining.Remove(name)) { return false; }
            }
            return remaining.Count == 0;
        }

        bool RetainsFormSecurity(ProjectionProofArray security, IReadOnlyList<string> expected)
        {
            if (security.Count != expected.Count) { return false; }
            for (var index = 0; index < security.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + expected[index].Length);
                if (!RetainsFormValue(security[index], expected[index], isTarget: false)) { return false; }
            }
            return true;
        }

        static bool RetainsFormValue(ProjectionProofObject value, string expected, bool isTarget, bool allowIdentifier = true)
        {
            if (value.Count == 1 && value.Text("@id") is { } identifier)
            {
                return allowIdentifier && identifier == expected;
            }
            return value.Text("@value") == expected &&
                (value.Count == 1 || value.Count == 2 && value.Text("@type") is { } type &&
                    (type == "http://www.w3.org/2001/XMLSchema#string" ||
                     isTarget && type == "http://www.w3.org/2001/XMLSchema#anyURI"));
        }

        RegistryJson InstallMember(JsonElement definition, string memberName, JsonElement replacement,
            RegistryJsonLimits limits, Action<long>? measureReplacement = null) =>
            RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                var installed = false;
                foreach (var member in definition.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    writer.WritePropertyName(member.Name);
                    if (member.Name == memberName)
                    {
                        installed = true;
                        WriteReplacement();
                    }
                    else
                    {
                        FederationJson.CountWork(member.Value, readBudget, cancellationToken);
                        member.Value.WriteTo(writer);
                    }
                }
                if (!installed)
                {
                    writer.WritePropertyName(memberName);
                    WriteReplacement();
                }
                writer.WriteEndObject();

                void WriteReplacement()
                {
                    FederationJson.CountWork(replacement, readBudget, cancellationToken);
                    var before = writer.BytesCommitted + writer.BytesPending;
                    replacement.WriteTo(writer);
                    measureReplacement?.Invoke(writer.BytesCommitted + writer.BytesPending - before);
                }
            }, limits);

        string? ReplacedFormPointer(WotProjectionAffordanceSelection selection) =>
            replacedFormMembers.GetValueOrDefault(selection) is { } member
                ? AppendPointer(selection.SourcePointer, member, readBudget, cancellationToken)
                : null;

        async ValueTask<string?> FindDefinitionMemberAsync(WotProjectionAffordanceSelection selection, string expectedIri)
        {
            var sourceUri = selection.DefinitionDocumentUri!;
            var document = selection.Owner.Document;
            Dictionary<(string Pointer, string Name), string>? indexed = null;
            string? memberName = null;
            foreach (var member in selection.Definition.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + member.Name.Length);
                if (member.Name.StartsWith('@')) { continue; }
                indexed ??= ReadExpandedProjectionMeanings(document, sourceUri, contexts, readBudget, cancellationToken,
                    authoredMemberPointer: selection.SourcePointer);
                if (await ReadProjectionMemberMeaningAsync(document, selection.SourcePointer, member.Name,
                        sourceUri, indexed).ConfigureAwait(false) != expectedIri) { continue; }
                if (memberName is not null) { throw FederationJson.Invalid("A definition contains competing WoT members."); }
                memberName = member.Name;
            }

            return memberName;
        }

        async ValueTask<JsonElement> ReadOutputVariableMapAsync(WotProjectionAffordanceSelection selection)
        {
            var member = await FindDefinitionMemberAsync(selection, WotRegistryResolver.ProjectionUriVariablesIri)
                .ConfigureAwait(false);
            if (member is null) { return default; }
            var map = selection.Definition.GetProperty(member);
            if (map.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("Output URI variable declarations must be a map.");
            }
            return map;
        }

        async ValueTask<bool> CheckReferencedVariableSchemaAsync(WotCapturedDependencyNode owner, string pointer, int depth)
        {
            readBudget.CheckDepth(depth);
            foreach (var reference in owner.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + reference.SourcePointer.Length + pointer.Length);
                if (reference.SourcePointer != pointer || reference.Operator != "tm:ref") { continue; }
                if (!activeVariableSchemas.Add((owner, pointer)))
                {
                    throw FederationJson.Invalid("The URI variable schema alternatives contain a reference cycle.");
                }
                var overlay = await WotRegistryResolver.OverlayGraphThingModelReferenceAsync(graph, owner, pointer,
                    reference.PropertyName, readBudget, cancellationToken).ConfigureAwait(false);
                WotRegistryResolver.CheckProjectionScalarType(overlay.Value.RootElement);
                var authoredNames = new HashSet<string>(StringComparer.Ordinal);
                var foundAlternatives = false;
                foreach (var layer in overlay.Definitions)
                {
                    Dictionary<(string Pointer, string Name), string>? indexed = null;
                    foreach (var member in layer.Definition.Value.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + member.Name.Length);
                        if (member.Name == layer.ReferencePropertyName || !authoredNames.Add(member.Name) ||
                            !overlay.Value.RootElement.TryGetProperty(member.Name, out _)) { continue; }
                        string? meaning = member.Name;
                        if (!member.Name.StartsWith('@'))
                        {
                            var document = layer.Node.Document.Document;
                            indexed ??= ReadExpandedProjectionMeanings(document, layer.Node.DocumentUri, contexts,
                                readBudget, cancellationToken, authoredMemberPointer: layer.DefinitionPointer);
                            meaning = await ReadProjectionMemberMeaningAsync(document, layer.DefinitionPointer,
                                member.Name, layer.Node.DocumentUri, indexed).ConfigureAwait(false);
                        }
                        if (meaning == WotRegistryResolver.ProjectionSchemaOneOf)
                        {
                            if (foundAlternatives)
                            {
                                throw FederationJson.Invalid("A referenced URI variable schema contains competing oneOf members.");
                            }
                            foundAlternatives = true;
                            await WotRegistryResolver.CheckProjectionSchemaAlternativesAsync(layer.Node, layer.DefinitionPointer,
                                member, depth, (child, childDepth) => CheckReferencedVariableSchemaAsync(layer.Node, child, childDepth),
                                contexts, readBudget, cancellationToken).ConfigureAwait(false);
                        }
                        if (meaning != "@type") { continue; }
                        var types = await ReadCandidateProjectionObjectTypesAsync(layer.Node.Document.Document, layer.DefinitionPointer,
                            layer.Node.DocumentUri, contexts, readBudget, cancellationToken).ConfigureAwait(false);
                        if (WotRegistryResolver.HasCompoundProjectionSchemaType(types))
                        {
                            throw FederationJson.Invalid("A form URI variable cannot resolve to an object or array DataSchema.");
                        }
                    }
                }
                activeVariableSchemas.Remove((owner, pointer));
                return true;
            }
            return false;
        }

        string IndependentOutputFormMember(WotProjectionAffordanceSelection selection) =>
            replacedFormMembers.GetValueOrDefault(selection) ?? WotRegistryResolver.ProjectionFormIri;

        async ValueTask<RegistryJson> InstallImportedVariablesAsync(WotProjectionAffordanceSelection selection,
            Dictionary<string, WotProjectionUriVariable> variables, RegistryJson definition, RegistryJson provisional,
            string mapName, string targetPointer, RegistryJsonLimits limits,
            Dictionary<WotResolvedDocument, Dictionary<string, string>> selectedPointers, string outputUri)
        {
            var iri = WotRegistryResolver.ProjectionUriVariablesIri;
            var member = await FindDefinitionMemberAsync(selection, iri).ConfigureAwait(false);
            var newMap = member is null;
            JsonElement existing = default;
            if (member is null)
            {
                member = variables.Values.First().MapMember;
                if (definition.RootElement.TryGetProperty(member, out _))
                {
                    member = "uriVariables";
                    if (definition.RootElement.TryGetProperty(member, out _))
                    {
                        throw FederationJson.Invalid("The imported URI variables would replace an unrelated member.");
                    }
                }
            }
            else if (!definition.RootElement.TryGetProperty(member, out existing) || existing.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("The selected affordance URI variable map was not retained.");
            }

            long rawVariableBytes = 0;
            var rawMap = BuildMap();
            var raw = InstallMember(definition.RootElement, member, rawMap.RootElement, limits);
            var probe = CreateDefinitionProbe(selection, raw, provisional, mapName, limits);
            if (!await HasVariableMapMeaningAsync(probe).ConfigureAwait(false))
            {
                if (!newMap)
                {
                    throw FederationJson.Invalid("The output URI variable map does not retain its WoT meaning.");
                }
                var original = CreateDefinitionProbe(selection, definition, provisional, mapName, limits);
                string? customIndex = null;
                foreach (var variable in variables.Values)
                {
                    var source = variable.Origin.Owner.Document;
                    var pointer = variable.Origin.AuthoredPointer!;
                    var indexes = new Dictionary<JsonObject, string>(ReferenceEqualityComparer.Instance);
                    var expanded = ExpandDirectVariableDefinition(source, pointer, variable.Origin.DocumentUri, indexes);
                    var index = indexes.TryGetValue(expanded, out var generated) &&
                        MatchesDirectIndex(expanded, generated, variable.Name) ? generated : null;
                    if (index is not null and not "@index")
                    {
                        if (customIndex is not null && customIndex != index)
                        {
                            throw FederationJson.Invalid("Imported URI variables use competing map indexes.");
                        }
                        customIndex = index;
                    }
                }
                var before = ExpandDirectVariableDefinition(original, targetPointer, plan.DocumentUri);
                var candidate = WithVariableMapContext(member);
                var changesDefinition = ChangesDefinition(candidate);
                if (changesDefinition && member != "uriVariables" &&
                    !definition.RootElement.TryGetProperty("uriVariables", out _))
                {
                    member = "uriVariables";
                    candidate = WithVariableMapContext(member);
                    changesDefinition = ChangesDefinition(candidate);
                }
                if (changesDefinition)
                {
                    throw FederationJson.Invalid("Adding the URI variable map context changes an existing definition.");
                }
                definition = candidate;
                raw = InstallMember(definition.RootElement, member, rawMap.RootElement, limits);
                probe = CreateDefinitionProbe(selection, raw, provisional, mapName, limits);
                if (!await HasVariableMapMeaningAsync(probe).ConfigureAwait(false))
                {
                    throw FederationJson.Invalid("The output URI variable map does not retain its WoT meaning.");
                }

                bool ChangesDefinition(RegistryJson edited)
                {
                    var editedDocument = CreateDefinitionProbe(selection, edited, provisional, mapName, limits);
                    var expanded = ExpandDirectVariableDefinition(editedDocument, targetPointer, plan.DocumentUri);
                    return !JsonNode.DeepEquals(before, expanded);
                }

                RegistryJson WithVariableMapContext(string term)
                {
                    var context = RegistryJson.Create(writer =>
                    {
                        writer.WriteStartArray();
                        if (definition.RootElement.TryGetProperty("@context", out var authoredContext))
                        {
                            FederationJson.CountWork(authoredContext, readBudget, cancellationToken);
                            if (authoredContext.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var entry in authoredContext.EnumerateArray()) { entry.WriteTo(writer); }
                            }
                            else { authoredContext.WriteTo(writer); }
                        }
                        writer.WriteStartObject();
                        writer.WriteStartObject(term);
                        writer.WriteString("@id", iri);
                        writer.WriteString("@container", "@index");
                        if (customIndex is not null) { writer.WriteString("@index", customIndex); }
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                        writer.WriteEndArray();
                    }, limits);
                    return InstallMember(definition.RootElement, "@context", context.RootElement, limits);
                }
            }
            var outputMap = AppendPointer(targetPointer, member, readBudget, cancellationToken);
            var relocated = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            // Keep the containing definition and authored map entries in the budget while replacing imported values.
            var retainedBytes = raw.EncodedByteCount - rawVariableBytes;
            foreach (var (name, variable) in variables)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.CheckResultBytes(retainedBytes + 1);
                var remainingBytes = (int)(limits.MaxBytes - retainedBytes);
                var source = new WotProjectionAffordanceSelection(variable.Origin.Owner, variable.Origin.AuthoredPointer!,
                    "uriVariables", name, variable.Definition, null, null, [])
                {
                    DefinitionDocumentUri = variable.Origin.DocumentUri
                };
                var destination = AppendPointer(outputMap, name, readBudget, cancellationToken);
                var value = await RelocateProjectionDefinitionContextCoreAsync(source, probe, plan.DocumentUri, destination,
                    contexts, DefinitionAnnotations.None, readBudget, cancellationToken).ConfigureAwait(false);
                var owner = owners[variable.Origin.Owner];
                if (owner.Inventory.OrdinaryReferences.Count != 0)
                {
                    var dependencies = await WotRegistryResolver.ReadRetainedProjectionLocalDependenciesAsync(graph, owner,
                        source.SourcePointer, transitive: false, null, readBudget, cancellationToken).ConfigureAwait(false);
                    var external = CollectExternalReferences(owner, source.SourcePointer, null, maxOutputBytes: remainingBytes);
                    if (dependencies.Count != 0 || external is not null)
                    {
                        value = WotRegistryResolver.RewriteProjectionDefinitionReferences(value.RootElement, source.SourcePointer,
                            dependencies, GetMappedPointers(selectedPointers, variable.Origin.Owner), outputUri,
                            readBudget, cancellationToken, external, remainingBytes);
                    }
                }
                retainedBytes += value.EncodedByteCount;
                readBudget.CheckResultBytes(retainedBytes);
                relocated.Add(name, value.RootElement);
            }
            return InstallMember(definition.RootElement, member, BuildMap(relocated).RootElement, limits);

            async ValueTask<bool> HasVariableMapMeaningAsync(FederationDocument candidate) =>
                await ReadProjectionMemberMeaningAsync(candidate, targetPointer, member).ConfigureAwait(false) == iri;

            JsonObject ExpandDirectVariableDefinition(FederationDocument input, string pointer, Uri uri,
                Dictionary<JsonObject, string>? generatedIndexes = null)
            {
                var authored = ReadProjectionDocument(input, readBudget, cancellationToken);
                var documentBase = JsonLdDocumentBase(input, uri, readBudget, cancellationToken);
                var nodes = ExpandProjectionNodes(authored, documentBase, contexts, readBudget, cancellationToken, generatedIndexes,
                    authoredPointer: pointer);
                return GetExpandedProjectionNode(nodes, pointer, readBudget, cancellationToken);
            }

            RegistryJson BuildMap(Dictionary<string, JsonElement>? prepared = null) => RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                if (existing.ValueKind == JsonValueKind.Object)
                {
                    foreach (var entry in existing.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + entry.Name.Length);
                        if (variables.ContainsKey(entry.Name))
                        {
                            throw FederationJson.Invalid("An imported URI variable would replace an authored declaration.");
                        }
                        FederationJson.CountWork(entry.Value, readBudget, cancellationToken);
                        entry.WriteTo(writer);
                    }
                }
                foreach (var (name, variable) in variables)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + name.Length);
                    var value = prepared is null ? variable.Definition : prepared[name];
                    FederationJson.CountWork(value, readBudget, cancellationToken);
                    writer.WritePropertyName(name);
                    var before = writer.BytesCommitted + writer.BytesPending;
                    value.WriteTo(writer);
                    if (prepared is null)
                    {
                        rawVariableBytes += writer.BytesCommitted + writer.BytesPending - before;
                    }
                }
                writer.WriteEndObject();
            }, limits);
        }

        async ValueTask<RegistryJson> InstallIndependentlyOwnedFormsAsync(WotProjectionAffordanceSelection selection,
            WotProjectionRoutedAffordance routing, RegistryJson definition, RegistryJson provisional,
            string mapName, string targetPointer, RegistryJsonLimits limits,
            Dictionary<WotResolvedDocument, Dictionary<string, string>> selectedPointers, string outputUri)
        {
            const string formsIri = WotRegistryResolver.ProjectionFormIri;
            var origin = selection.RoutingOrigin!;
            var routeMap = routedFormPointers[selection]!;
            var memberName = replacedFormMembers.GetValueOrDefault(selection);
            if (memberName is null && definition.RootElement.TryGetProperty(formsIri, out _))
            {
                throw FederationJson.Invalid("The relocated forms would replace an unrelated member.");
            }
            memberName = IndependentOutputFormMember(selection);
            long authoredFormBytes = 0;
            var raw = InstallMember(definition.RootElement, memberName, routing.AuthoredForms, limits,
                bytes => authoredFormBytes = bytes);
            var formsLimit = (int)(limits.MaxBytes - (raw.EncodedByteCount - authoredFormBytes));
            var probeDocument = CreateDefinitionProbe(selection, raw, provisional, mapName, limits);
            if (await ReadProjectionMemberMeaningAsync(probeDocument, targetPointer, memberName).ConfigureAwait(false) != formsIri)
            {
                throw FederationJson.Invalid("The output form member does not retain the WoT form meaning.");
            }
            var outputForms = AppendPointer(targetPointer, memberName, readBudget, cancellationToken);
            var routeOwner = owners[origin.Owner];
            var plannedNames = responseNames.GetValueOrDefault(selection);
            var draftLimit = routeOwner.Inventory.OrdinaryReferences.Count == 0 && plannedNames is null
                ? formsLimit : limits.MaxBytes;
            var formBuffer = new BoundedJsonBufferWriter(draftLimit);
            using var writer = new Utf8JsonWriter(formBuffer, new JsonWriterOptions { MaxDepth = 256 });
            try
            {
                writer.WriteStartArray();
                for (var index = 0; index < routing.Routing.Routes.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var routePointer = AppendPointer(routeMap, item, readBudget, cancellationToken);
                    var form = new WotProjectionAffordanceSelection(origin.Owner, routePointer, "forms", item,
                        routing.AuthoredForms[index], null, null, [])
                    {
                        DefinitionDocumentUri = origin.DocumentUri,
                        RoutingOrigin = origin
                    };
                    var destination = AppendPointer(outputForms, item, readBudget, cancellationToken);
                    var relocated = (await RelocateProjectionDefinitionContextCoreAsync(form, probeDocument, plan.DocumentUri,
                        destination, contexts, DefinitionAnnotations.None, readBudget, cancellationToken).ConfigureAwait(false)).RootElement;
                    writer.WriteStartObject();
                    if (relocated.TryGetProperty("@context", out var context))
                    {
                        FederationJson.CountWork(context, readBudget, cancellationToken);
                        writer.WritePropertyName("@context");
                        context.WriteTo(writer);
                    }
                    foreach (var member in routing.Routing.Routes[index].Form.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + member.Name.Length);
                        if (member.Name != "@context") { member.WriteTo(writer); }
                    }
                    writer.WriteEndObject();
                    writer.Flush();
                    if (writer.BytesCommitted + 1 > draftLimit)
                    {
                        throw new FederationException(FederationErrorCode.LimitExceeded,
                            "The relocated forms exceed their byte budget.");
                    }
                }
                writer.WriteEndArray();
                writer.Flush();
            }
            finally
            {
                writer.Reset();
            }
            var prepared = RegistryJson.Parse(formBuffer.WrittenSpan, limits);
            var named = CollectExternalReferences(routeOwner, routeMap, plannedNames, maxOutputBytes: formsLimit);
            if (routeOwner.Inventory.OrdinaryReferences.Count != 0 || named is not null)
            {
                var dependencies = await WotRegistryResolver.ReadRetainedProjectionLocalDependenciesAsync(graph, routeOwner,
                    routeMap, transitive: false, null, readBudget, cancellationToken).ConfigureAwait(false);
                if (dependencies.Count != 0 || named is not null)
                {
                    prepared = WotRegistryResolver.RewriteProjectionDefinitionReferences(prepared.RootElement,
                        routeMap, dependencies, GetMappedPointers(selectedPointers, origin.Owner), outputUri, readBudget,
                        cancellationToken, named, formsLimit);
                }
            }
            return InstallMember(definition.RootElement, memberName, prepared.RootElement, limits);
        }

        static IReadOnlyDictionary<string, string> GetMappedPointers(
            Dictionary<WotResolvedDocument, Dictionary<string, string>> selectedPointers, WotResolvedDocument owner) =>
            selectedPointers.TryGetValue(owner, out var pointers) ? pointers :
                System.Collections.Immutable.ImmutableDictionary<string, string>.Empty;

        Dictionary<(string Pointer, string Member), (string Href, string Output)>? CollectExternalReferences(
            WotCapturedDependencyNode owner, string pointer,
            Dictionary<(string Pointer, string Member), (string Href, string Output)>? named, string? excluded = null,
            int? maxOutputBytes = null)
        {
            var outputLimit = maxOutputBytes ?? readBudget.Limits.MaxResultBytes;
            Dictionary<(string Pointer, string Member), (string Href, string Output)>? replacements = null;
            long replacementBytes = 0;
            if (named is not null)
            {
                foreach (var (_, replacement) in named)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    replacementBytes += Encoding.UTF8.GetByteCount(replacement.Output) + 2L;
                    CheckReplacementBytes();
                }
            }
            foreach (var reference in owner.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var occurrence = reference.SourcePointer;
                readBudget.ChargeWork(1L + pointer.Length + occurrence.Length + (excluded?.Length ?? 0));
                if (reference.Target.IsDocumentLocal || !Includes(pointer, occurrence) ||
                    excluded is not null && Includes(excluded, occurrence)) { continue; }
                string resolved;
                if (externalTargets.TryGetValue(reference, out var target) && ReferenceEquals(target, owner)) { continue; }
                var targetFragment = WotRegistryResolver.CompositionFragment(reference);
                if (target is not null &&
                    selectedPointers.TryGetValue(target.Document, out var targetPointers) &&
                    targetPointers.TryGetValue(WotRegistryResolver.DecodeFragment(targetFragment, readBudget,
                        cancellationToken), out var outputPointer))
                {
                    readBudget.ChargeWork(1L + 12L * outputPointer.Length + outputUri.Length);
                    replacementBytes += WotRegistryResolver.MinimumProjectionOutputReferenceBytes(outputUri, outputPointer);
                    CheckReplacementBytes();
                    resolved = WotRegistryResolver.ProjectionOutputReference(outputUri, outputPointer);
                }
                else
                {
                    var targetUriText = DocumentUriReference.Serialize(reference.Target.DocumentUri);
                    replacementBytes += Encoding.UTF8.GetByteCount(targetUriText) +
                        (reference.Target.Fragment is { } fragment ? Encoding.UTF8.GetByteCount(fragment) : 0) + 2L;
                    CheckReplacementBytes();
                    resolved = targetUriText + reference.Target.Fragment;
                }
                readBudget.ChargeWork(1L + resolved.Length);
                replacements ??= named is null ? new() : new(named);
                replacements.Add((occurrence, reference.PropertyName), (reference.Href, resolved));
            }
            return replacements ?? named;

            void CheckReplacementBytes()
            {
                if (replacementBytes > outputLimit)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "The external projection reference replacements exceed the result byte budget.");
                }
            }

            static bool Includes(string branch, string occurrence) =>
                occurrence == branch || occurrence.Length > branch.Length && occurrence[branch.Length] == '/' &&
                occurrence.StartsWith(branch, StringComparison.Ordinal);
        }

        FederationDocument CreateDefinitionProbe(WotProjectionAffordanceSelection selection, RegistryJson raw,
            RegistryJson provisional, string mapName, RegistryJsonLimits limits)
        {
            var probeLimits = limits with { MaxBytes = Math.Min(limits.MaxBytes, readBudget.Limits.MaxObjectBytes) };
            var probe = RegistryJson.WriteBounded(writer =>
            {
                writer.WriteStartObject();
                foreach (var rootMember in provisional.RootElement.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + rootMember.Name.Length);
                    if (rootMember.Name != mapName)
                    {
                        FederationJson.CountWork(rootMember.Value, readBudget, cancellationToken);
                        rootMember.WriteTo(writer);
                        continue;
                    }
                    writer.WriteStartObject(mapName);
                    foreach (var element in rootMember.Value.EnumerateObject())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + element.Name.Length);
                        var value = element.Name == selection.Name ? raw.RootElement : element.Value;
                        FederationJson.CountWork(value, readBudget, cancellationToken);
                        writer.WritePropertyName(element.Name);
                        value.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }, probeLimits);
            using var validated = RegistryJson.ParseDocument(probe.WrittenSpan, probeLimits);
            readBudget.ChargeWork(probe.WrittenSpan.Length);
            var authored = plan.Document.Document;
            return new FederationDocument(probe.WrittenSpan, authored.ContentType, authored.Base, authored.Origin);
        }

        void AddSelection(WotProjectionAffordanceSelection selection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + selection.Name.Length);
            if (!categories.TryGetValue(selection.Category, out var items))
            {
                items = [];
                categories.Add(selection.Category, items);
            }
            GetReservedNames(selection.Category).Add(selection.Name);
            items.Add(selection);
            if (selection.Category != ProjectionSchemaMap) { pendingRoutes?.Add(selection); }
        }

        HashSet<string> GetReservedNames(string category)
        {
            if (!reservedNames.TryGetValue(category, out var names))
            {
                names = new(StringComparer.Ordinal);
                reservedNames.Add(category, names);
            }
            return names;
        }
    }

    /// <summary>Prepares a captured plan envelope with caller-prepared affordance maps in place of its selectors.</summary>
    /// <remarks>Preserves the authored envelope context and verifies the marker can be removed without changing
    /// expanded root semantics. Maps use canonical category names; a new map is admitted only when that
    /// name has the corresponding affordance meaning in the prepared envelope's context.
    /// This does not relocate supplied definitions or validate the result as an ordinary TD or TM.</remarks>
    public static ValueTask<RegistryJson> PrepareProjectionEnvelopeAsync(WotCapturedDependencyNode plan,
        RegistryJson affordanceMaps, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(PrepareProjectionEnvelope(plan, affordanceMaps, capturedContexts, null, null, null,
            budget ?? new(), cancellationToken));

    private static FederationDocument CreateProjectionProbeDocument(RegistryJson json, FederationDocument source,
        FederationReadBudget budget)
    {
        budget.CheckObjectBytes(json.EncodedByteCount);
        budget.ChargeWork(json.EncodedByteCount);
        return new FederationDocument(Encoding.UTF8.GetBytes(json.RootElement.GetRawText()),
            source.ContentType, source.Base, source.Origin);
    }

    private static RegistryJson PrepareProjectionEnvelope(WotCapturedDependencyNode plan,
        RegistryJson affordanceMaps, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Dictionary<string, string>? outputNames, string? authoredSchemaMap, string? authoredSecurityMap,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(affordanceMaps);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        const string propertiesIri = "https://www.w3.org/2019/wot/td#hasPropertyAffordance";
        const string actionsIri = "https://www.w3.org/2019/wot/td#hasActionAffordance";
        const string eventsIri = "https://www.w3.org/2019/wot/td#hasEventAffordance";
        cancellationToken.ThrowIfCancellationRequested();
        FederationJson.RequireObject(affordanceMaps.RootElement);
        FederationJson.CountWork(affordanceMaps.RootElement, readBudget, cancellationToken);
        var contexts = SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        var meanings = new Dictionary<(string Pointer, string Name), string?>();
        var document = plan.Document.Document;
        var envelope = ReadExpandedPlanEnvelope(document, plan.DocumentUri, contexts, meanings,
            readBudget, cancellationToken, out var manifest);
        if (envelope.Kind != plan.Document.Kind)
        {
            throw FederationJson.Invalid("A projection envelope kind must match its captured Registry model kind.");
        }
        var authoredRoot = ReadProjectionDocument(document, readBudget, cancellationToken);
        var documentBase = JsonLdDocumentBase(document, plan.DocumentUri, readBudget, cancellationToken);
        const string marker = ProjectionVocabulary + "projection";
        var baseline = ExpandDirectRoot(authoredRoot);
        if (baseline["@type"] is not JsonArray types)
        {
            throw FederationJson.Invalid("A projection envelope must have expanded root types.");
        }
        for (var index = types.Count - 1; index >= 0; index--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (types[index] is JsonValue scalar && scalar.TryGetValue<string>(out var type) && type == marker)
            {
                types.RemoveAt(index);
            }
        }

        JsonElement withoutMarker = default;
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in authoredRoot.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + member.Name.Length);
            var meaning = member.Name.StartsWith('@') ? member.Name :
                ReadDiscoveredMemberMeaning(meanings, "", member.Name, readBudget);
            var category = meaning switch
            {
                propertiesIri => "properties",
                actionsIri => "actions",
                eventsIri => "events",
                _ => null
            };
            if (category is not null && !names.TryAdd(category, member.Name))
            {
                throw FederationJson.Invalid("A projection envelope has competing authored affordance maps.");
            }
        }
        foreach (var ((pointer, name), meaning) in meanings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (meaning != "@type") { continue; }
            var path = DecodeMemberPath(pointer);
            var typeOwner = AuthoredObjectAtPointer(authoredRoot, pointer, readBudget, cancellationToken);
            var value = typeOwner.GetProperty(name);
            var count = value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 1;
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var candidate = WithoutMarker(path, name, index);
                var expanded = ExpandDirectRoot(candidate);
                if (!JsonNode.DeepEquals(expanded, baseline)) { continue; }
                if (withoutMarker.ValueKind != JsonValueKind.Undefined)
                {
                    throw FederationJson.Invalid("A projection envelope has an ambiguous authored marker.");
                }
                withoutMarker = candidate;
            }
        }
        if (withoutMarker.ValueKind == JsonValueKind.Undefined)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Removing the projection marker would change the expanded envelope.");
        }
        if (manifest is not { } sourceManifest)
        {
            throw FederationJson.Invalid("A projection envelope requires one authored source manifest.");
        }
        var manifestPath = DecodeMemberPath(sourceManifest.ObjectPointer);
        var maps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in names.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + name.Length);
            maps.Add(name, default);
        }
        var definitions = 0;
        var added = new List<(JsonProperty Map, string Iri)>();
        foreach (var map in affordanceMaps.RootElement.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + map.Name.Length);
            var expected = map.Name switch
            {
                "properties" => propertiesIri,
                "actions" => actionsIri,
                "events" => eventsIri,
                ProjectionSchemaMap when outputNames is not null => ProjectionSchemaMapIri,
                ProjectionSecurityMap when outputNames is not null => ProjectionSecurityMapIri,
                _ => null
            };
            if (expected is null || map.Value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid("A prepared affordance map must be an object in a known category.");
            }
            foreach (var definition in map.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + definition.Name.Length);
                FederationJson.RequireObject(definition.Value);
                if (map.Name is not (ProjectionSchemaMap or ProjectionSecurityMap)) { definitions++; }
            }
            var targetName = map.Name switch
            {
                ProjectionSchemaMap => authoredSchemaMap,
                ProjectionSecurityMap => authoredSecurityMap,
                _ => names.GetValueOrDefault(map.Name)
            };
            if (targetName is not null)
            {
                maps[targetName] = map.Value;
            }
            else
            {
                if (authoredRoot.TryGetProperty(map.Name, out _))
                {
                    throw FederationJson.Invalid("A new affordance map would replace a different authored member.");
                }
                added.Add((map, expected));
            }
            outputNames?.Add(map.Name, targetName ?? map.Name);
        }
        if (definitions == 0) { throw FederationJson.Invalid("A prepared projection envelope requires at least one affordance."); }
        RegistryJson prepared;
        try
        {
            prepared = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                foreach (var member in withoutMarker.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (manifestPath.Length == 0 && member.NameEquals(sourceManifest.Name)) { continue; }
                    if (manifestPath.Length != 0 && member.NameEquals(manifestPath[0]))
                    {
                        writer.WritePropertyName(member.Name);
                        WriteEditedBranch(writer, member.Value, manifestPath, 1, sourceManifest.Name);
                        continue;
                    }
                    if (maps.TryGetValue(member.Name, out var map))
                    {
                        if (map.ValueKind == JsonValueKind.Undefined) { continue; }
                        writer.WritePropertyName(member.Name);
                        if (member.Name != authoredSchemaMap && member.Name != authoredSecurityMap)
                        {
                            map.WriteTo(writer);
                        }
                        else
                        {
                            var importedNames = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var schema in map.EnumerateObject())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork(1L + schema.Name.Length);
                                importedNames.Add(schema.Name);
                            }
                            writer.WriteStartObject();
                            foreach (var schema in member.Value.EnumerateObject())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork(1L + schema.Name.Length);
                                if (importedNames.Contains(schema.Name))
                                {
                                    throw FederationJson.Invalid("An imported support definition would replace an authored definition.");
                                }
                                FederationJson.CountWork(schema.Value, readBudget, cancellationToken);
                                schema.WriteTo(writer);
                            }
                            foreach (var schema in map.EnumerateObject())
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork(1L + schema.Name.Length);
                                schema.WriteTo(writer);
                            }
                            writer.WriteEndObject();
                        }
                    }
                    else
                    {
                        FederationJson.CountWork(member.Value, readBudget, cancellationToken);
                        member.WriteTo(writer);
                    }
                }
                foreach (var (map, _) in added)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + map.Name.Length);
                    map.WriteTo(writer);
                }
                writer.WriteEndObject();
            }, new RegistryJsonLimits
            {
                MaxBytes = added.Count != 0 || outputNames is not null
                    ? Math.Min(readBudget.Limits.MaxResultBytes, readBudget.Limits.MaxObjectBytes)
                    : readBudget.Limits.MaxResultBytes,
                MaxDepth = readBudget.Limits.MaxJsonDepth
            });
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "The prepared projection envelope exceeds the result budget.", innerException: exception);
        }
        if (added.Count != 0)
        {
            var preparedDocument = CreateProjectionProbeDocument(prepared, document, readBudget);
            var indexed = added.Count > 1
                ? ReadExpandedProjectionMeanings(preparedDocument, plan.DocumentUri, contexts, readBudget, cancellationToken,
                    authoredMemberPointer: "")
                : null;
            foreach (var (map, expected) in added)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + map.Name.Length);
                var meaning = indexed is not null ? indexed.GetValueOrDefault(("", map.Name)) :
                    ReadExpandedProjectionMemberIri(preparedDocument, "", map.Name, plan.DocumentUri, contexts,
                        readBudget, cancellationToken);
                if (meaning != expected)
                {
                    throw FederationJson.Invalid("A new affordance map must have its expected meaning in the prepared context.");
                }
            }
        }
        return prepared;

        string[] DecodeMemberPath(string pointer)
        {
            readBudget.ChargeWork(1L + pointer.Length);
            var path = pointer.Length == 0 ? [] : pointer[1..].Split('/');
            for (var index = 0; index < path.Length; index++)
            {
                path[index] = DecodePointerToken(path[index], cancellationToken);
            }
            return path;
        }

        void WriteEditedBranch(Utf8JsonWriter writer, JsonElement value, string[] path, int segment,
            string name, int? removedTypeIndex = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork();
            if (value.ValueKind == JsonValueKind.Object)
            {
                var atMember = segment == path.Length;
                var selected = atMember ? name : path[segment];
                writer.WriteStartObject();
                foreach (var member in value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    if (member.NameEquals(selected))
                    {
                        if (atMember)
                        {
                            if (removedTypeIndex is { } index) { WriteRemainingTypes(writer, member, index); }
                        }
                        else
                        {
                            writer.WritePropertyName(member.Name);
                            WriteEditedBranch(writer, member.Value, path, segment + 1, name, removedTypeIndex);
                        }
                    }
                    else
                    {
                        FederationJson.CountWork(member.Value, readBudget, cancellationToken);
                        member.WriteTo(writer);
                    }
                }
                writer.WriteEndObject();
            }
            else if (value.ValueKind == JsonValueKind.Array && segment < path.Length &&
                int.TryParse(path[segment], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var selectedIndex))
            {
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (index++ == selectedIndex)
                    {
                        WriteEditedBranch(writer, item, path, segment + 1, name, removedTypeIndex);
                    }
                    else
                    {
                        FederationJson.CountWork(item, readBudget, cancellationToken);
                        item.WriteTo(writer);
                    }
                }
                writer.WriteEndArray();
            }
            else { throw FederationJson.Invalid("The authored projection path does not identify an object member."); }
        }

        JsonElement WithoutMarker(string[] path, string name, int removedIndex)
        {
            try
            {
                return RegistryJson.Create(writer => WriteEditedBranch(writer, authoredRoot, path, 0, name, removedIndex),
                    new RegistryJsonLimits
                    {
                        MaxBytes = readBudget.Limits.MaxObjectBytes,
                        MaxDepth = readBudget.Limits.MaxJsonDepth,
                        MaxNodes = (int)Math.Min(int.MaxValue, readBudget.Limits.MaxWork)
                    }).RootElement;
            }
            catch (RegistryException exception)
            {
                throw FederationJson.FromCore(exception);
            }
        }

        void WriteRemainingTypes(Utf8JsonWriter writer, JsonProperty member, int removedIndex)
        {
            if (member.Value.ValueKind != JsonValueKind.Array || member.Value.GetArrayLength() <= 1) { return; }
            writer.WriteStartArray(member.Name);
            var index = 0;
            foreach (var type in member.Value.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (index++ != removedIndex) { type.WriteTo(writer); }
            }
            writer.WriteEndArray();
        }

        JsonObject ExpandDirectRoot(JsonElement value)
        {
            var nodes = ExpandProjectionNodes(value, documentBase, contexts, readBudget, cancellationToken, authoredPointer: "");
            var expanded = GetExpandedProjectionNode(nodes, "", readBudget, cancellationToken);
            var counter = new ExpansionOutputCounter(readBudget, cancellationToken);
            _ = new ExpansionMeasurements(readBudget, counter, cancellationToken).Count(expanded, enclosingContainers: 0);
            readBudget.ChargeWork(counter.ByteCount);
            return expanded;
        }

    }
}
