// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace XRegistry.Federation;

public static partial class WotRegistryResolver
{
    private static readonly RegistryNumber s_unitDecimalStep = RegistryNumber.Parse("1");
    private sealed record CapturedVersionStructure(
        Dictionary<(string Category, string Name), bool> Affordances,
        HashSet<string> RootTypes,
        Dictionary<(string Category, string Name), CapturedAffordanceStructure> ComparableAffordances,
        Dictionary<string, CapturedSchemaShape?>? NamedSchemas,
        Dictionary<string, CapturedSchemaShape?>? RootUriVariables,
        Dictionary<string, WotCapturedDependencyNode?> NamedSubmodels);

    private sealed record CapturedAffordanceStructure(HashSet<string>? SemanticTypes, CapturedSchemaShape? Schema,
        PropertyAccess? Access, HashSet<string>? Operations, Dictionary<string, CapturedSchemaShape?>? Payloads,
        Dictionary<string, CapturedSchemaShape?>? UriVariables = null);
    private sealed record CapturedSchemaShape(CapturedPropertySchema? Bounded, ObjectMembers? Members, CapturedSchemaShape? Item,
        HashSet<string>? SemanticTypes = null, List<CapturedSchemaShape?>? TupleItems = null, bool IsUnrestricted = false,
        Dictionary<string, CapturedSchemaShape>? Alternatives = null);
    private readonly record struct CapturedSchemaLocation(WotCapturedDependencyNode Model, string DefinitionPointer, JsonElement Value);
    private sealed record ObjectMembers(Dictionary<string, CapturedSchemaShape?> Declared, HashSet<string> Required);
    private readonly record struct PropertyAccess(bool ReadOnly, bool WriteOnly, bool Observable);
    private sealed record CapturedPropertySchema(string Type, NumericEdge? Lower, NumericEdge? Upper,
        RegistryNumber? MultipleOf, JsonElement[]? Allowed);
    private sealed record NumericEdge(RegistryNumber Value, bool Exclusive);

    /// <summary>Captures the exact retained Version lineage and checks its supported structural compatibility rules.</summary>
    /// <remarks>
    /// Each retained Version needs a document base and an exact-Version DocumentBase association in the supplied identity
    /// index. Dependencies are resolved only from the authorized captured identities. The same read budget
    /// covers lineage acquisition, graph capture, and comparison. Success does not establish full compatibility.
    /// </remarks>
    public static ValueTask ValidateCapturedThingModelVersionStructureAsync(CapturedRegistryReadSource registry,
        string versionXid, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotCapturedUriIdentityIndex capturedIdentities, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        ValidateCapturedThingModelVersionStructureWithCaptureAsync(registry, versionXid, capturedContexts, capturedIdentities,
            CaptureDependencyGraphWithExpandedReferencesAsync,
            budget, cancellationToken);

    internal static ValueTask ValidateCapturedThingModelVersionStructureWithExpandedReferencesAsync(CapturedRegistryReadSource registry,
        string versionXid, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotCapturedUriIdentityIndex capturedIdentities, FederationReadBudget? budget,
        CancellationToken cancellationToken) =>
        ValidateCapturedThingModelVersionStructureWithCaptureAsync(registry, versionXid, capturedContexts, capturedIdentities,
            CaptureDependencyGraphWithExpandedReferencesAsync, budget, cancellationToken);

    private static async ValueTask ValidateCapturedThingModelVersionStructureWithCaptureAsync(CapturedRegistryReadSource registry,
        string versionXid, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, WotCapturedUriIdentityIndex capturedIdentities,
        Func<IReadOnlyList<WotCapturedGraphEntry>, IReadOnlyDictionary<Uri, FederationDocument>, WotCapturedUriIdentityIndex,
            FederationReadBudget, CancellationToken, ValueTask<WotCapturedDependencyGraph>> captureGraph,
        FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(capturedContexts, readBudget, cancellationToken);
        var lineage = await ReadCapturedThingModelVersionLineageAsync(registry, versionXid, readBudget, cancellationToken)
            .ConfigureAwait(false);
        var entries = new List<WotCapturedGraphEntry>(lineage.Count);
        foreach (var (xid, document) in lineage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.Base is not { } address)
            {
                throw FederationJson.Invalid("A Thing Model Version needs a retained document base for compatibility graph capture.");
            }
            readBudget.ChargeWork(1L + address.Length);
            var uri = FederationJson.AbsoluteUri(address);
            var identity = capturedIdentities.GetExactDocumentVersion(registry, xid, readBudget, cancellationToken);
            var selected = await ResolvePublicationEntryAsync(identity, readBudget, cancellationToken).ConfigureAwait(false);
            entries.Add(new(selected, uri));
        }
        var graph = await captureGraph(entries, contexts, capturedIdentities, readBudget, cancellationToken).ConfigureAwait(false);
        await CompareCapturedThingModelVersionStructureAsync(registry, graph, lineage, readBudget, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Checks affordance membership and selected authored types across a captured Thing Model Version lineage.</summary>
    /// <remarks>
    /// Every Version on the retained Core chain must be in the supplied graph with its exact Document.
    /// This checks removal of an affordance and introduction of a mandatory affordance, including an
    /// optional affordance becoming mandatory, and removal of expanded root types. It also compares
    /// unambiguous declarations along the captured extension chain when no ordinary reference
    /// overlaps them. It can also compare scalar overrides without reference composition.
    /// This covers semantic types, primitive types, and numeric bounds
    /// on number and integer properties or length bounds on strings. It also compares finite ancestor
    /// values against the candidate's supported type, bounds, multipleOf, enum and const constraints.
    /// Numeric ranges also support multipleOf inclusion and comparison with finite candidate sets.
    /// Direct property declarations must not add read-only or write-only restrictions or drop explicit observability.
    /// Direct affordances also retain recognized explicit Form operations and TD 1.1 defaults on concrete
    /// Forms and compare declared and required members on otherwise unconstrained objects, including
    /// supported constraints in nested object members and array items. The same
    /// comparison applies to directly authored action and event payload schemas and named schemas.
    /// Imported properties are compared in the terminal scope for pure <c>tm:ref</c> chains and
    /// scalar constraint patches that preserve the existing authored member names and meanings.
    /// It does not infer operations for incomplete Forms or compare endpoints, other constraints,
    /// or inherited root types. For matched named submodels it compares authored root types and affordance membership,
    /// plus the supported affordance and named schema comparisons in each child. Named matches
    /// are followed recursively within the shared read budget.
    /// </remarks>
    public static async ValueTask ValidateCapturedThingModelVersionStructureAsync(CapturedRegistryReadSource registry,
        string versionXid, WotCapturedDependencyGraph graph, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var readBudget = budget ?? new();
        var lineage = await ReadCapturedThingModelVersionLineageAsync(registry, versionXid, readBudget, cancellationToken)
            .ConfigureAwait(false);
        await CompareCapturedThingModelVersionStructureAsync(registry, graph, lineage, readBudget, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static async ValueTask CompareCapturedThingModelVersionStructureAsync(CapturedRegistryReadSource registry,
        WotCapturedDependencyGraph graph, IReadOnlyList<(string VersionXid, FederationDocument Document)> lineage,
        FederationReadBudget readBudget, CancellationToken cancellationToken,
        Func<WotCapturedDependencyNode, WotCapturedDependencyNode, FederationReadBudget, CancellationToken, ValueTask<bool>>? isCompatible = null)
    {
        var nodes = new Dictionary<string, WotCapturedDependencyNode>(StringComparer.Ordinal);
        foreach (var node in graph.Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + node.VersionXid.Length);
            if (node.Document.Context == registry.Context && !nodes.TryAdd(node.VersionXid, node))
            {
                throw FederationJson.Invalid("A captured Thing Model graph repeats a Version in the selected Registry.");
            }
        }
        var checkedDependencies = new HashSet<(CapturedRegistryReadSource Source, string Xid)>();
        var activeAncestorSubmodels = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
        var activeCurrentSubmodels = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);

        var candidate = await ReadStructureAsync(lineage[0]).ConfigureAwait(false);
        for (var index = 1; index < lineage.Count; index++)
        {
            var ancestor = await ReadStructureAsync(lineage[index]).ConfigureAwait(false);
            var ancestorXid = lineage[index].VersionXid;
            await CompareNamedSubmodelsAsync(ancestor, candidate, "", ancestorXid, 1).ConfigureAwait(false);
            CompareNamedSchemas(ancestor, candidate, "", ancestorXid);
            foreach (var type in ancestor.RootTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + type.Length);
                if (!candidate.RootTypes.Contains(type))
                {
                    throw FederationJson.Invalid($"The Thing Model removes root @type '{type}' from ancestor '{ancestorXid}'.");
                }
            }
            foreach (var ((category, name), optional) in ancestor.Affordances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + category.Length + name.Length);
                if (!candidate.Affordances.TryGetValue((category, name), out var currentOptional))
                {
                    throw FederationJson.Invalid($"The Thing Model removes affordance '{category}/{name}' from ancestor '{ancestorXid}'.");
                }
                if (optional && !currentOptional)
                {
                    throw FederationJson.Invalid($"The Thing Model makes affordance '{category}/{name}' mandatory relative to ancestor '{ancestorXid}'.");
                }
                if (ancestor.ComparableAffordances.TryGetValue((category, name), out var previous) &&
                    candidate.ComparableAffordances.TryGetValue((category, name), out var current))
                {
                    CompareAffordance(previous, current, ancestor.RootUriVariables, candidate.RootUriVariables,
                        $"{category}/{name}", ancestorXid);
                }
            }
            foreach (var ((category, name), optional) in candidate.Affordances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + category.Length + name.Length);
                if (!optional && !ancestor.Affordances.ContainsKey((category, name)))
                {
                    throw FederationJson.Invalid($"The Thing Model adds mandatory affordance '{category}/{name}' relative to ancestor '{ancestorXid}'.");
                }
            }
        }
        if (isCompatible is not null)
        {
            var revision = nodes[lineage[0].VersionXid];
            for (var index = 1; index < lineage.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var earlier = nodes[lineage[index].VersionXid];
                readBudget.ChargeWork();
                var pending = isCompatible(earlier, revision, readBudget, cancellationToken);
                var accepted = pending.IsCompletedSuccessfully ? pending.Result :
                    await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!accepted)
                {
                    throw FederationJson.Invalid($"Compatibility with '{earlier.VersionXid}' was not established. Use a successor Resource for a breaking revision.");
                }
            }
        }
        foreach (var (xid, _) in lineage)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + xid.Length);
            registry.CheckRetainedDocumentPolicy(xid, cancellationToken);
        }
        foreach (var (source, xid) in checkedDependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + xid.Length);
            source.CheckRetainedContextPolicy(cancellationToken);
            source.CheckRetainedDocumentPolicy(xid, cancellationToken);
        }
        registry.CheckRetainedContextPolicy(cancellationToken);

        void CompareNamedSchemas(CapturedVersionStructure earlier, CapturedVersionStructure current, string prefix, string ancestorXid)
        {
            CompareMap(earlier.NamedSchemas, current.NamedSchemas, "schemaDefinitions", "named DataSchema");
            CompareMap(earlier.RootUriVariables, current.RootUriVariables, "uriVariables", "root URI variable DataSchema");

            void CompareMap(Dictionary<string, CapturedSchemaShape?>? earlierSchemas,
                Dictionary<string, CapturedSchemaShape?>? currentSchemas, string mapName, string label)
            {
                if (earlierSchemas is null || currentSchemas is null) { return; }
                foreach (var (name, schema) in earlierSchemas)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + name.Length);
                    if (!currentSchemas.TryGetValue(name, out var currentSchema))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes {label} '{prefix}{name}' from ancestor '{ancestorXid}'.");
                    }
                    CompareShape(schema, currentSchema, $"{prefix}{mapName}/{name}", ancestorXid, depth: 1);
                }
            }
        }

        void CompareAffordance(CapturedAffordanceStructure previous, CapturedAffordanceStructure current,
            Dictionary<string, CapturedSchemaShape?>? earlierRootVariables, Dictionary<string, CapturedSchemaShape?>? currentRootVariables,
            string path, string ancestorXid)
        {
            if (previous.SemanticTypes is { } earlierTypes && current.SemanticTypes is { } currentTypes)
            {
                foreach (var type in earlierTypes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + type.Length);
                    if (!currentTypes.Contains(type))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes @type '{type}' from affordance '{path}' of ancestor '{ancestorXid}'.");
                    }
                }
            }
            if (previous.Access is { } earlierAccess && current.Access is { } currentAccess &&
                (!earlierAccess.ReadOnly && currentAccess.ReadOnly ||
                 !earlierAccess.WriteOnly && currentAccess.WriteOnly ||
                 earlierAccess.Observable && !currentAccess.Observable))
            {
                throw FederationJson.Invalid($"The Thing Model narrows declared access to '{path}' relative to ancestor '{ancestorXid}'.");
            }
            if (previous.Operations is { } earlierOperations && current.Operations is { } currentOperations)
            {
                foreach (var operation in earlierOperations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + operation.Length);
                    if (!currentOperations.Contains(operation))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes operation '{operation}' from '{path}' relative to ancestor '{ancestorXid}'.");
                    }
                }
            }
            CompareShape(previous.Schema, current.Schema, path, ancestorXid, depth: 1);
            CompareAffordanceUriVariables(previous.UriVariables, current.UriVariables, earlierRootVariables,
                currentRootVariables, path, ancestorXid);
            if (previous.Payloads is { } earlierPayloads)
            {
                foreach (var (slot, payload) in earlierPayloads)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + slot.Length);
                    if (current.Payloads?.TryGetValue(slot, out var currentPayload) != true)
                    {
                        throw FederationJson.Invalid($"The Thing Model removes DataSchema '{path}/{slot}' from ancestor '{ancestorXid}'.");
                    }
                    CompareShape(payload, currentPayload, $"{path}/{slot}", ancestorXid, depth: 1);
                }
            }
        }

        void CompareAffordanceUriVariables(Dictionary<string, CapturedSchemaShape?>? earlierLocal,
            Dictionary<string, CapturedSchemaShape?>? currentLocal, Dictionary<string, CapturedSchemaShape?>? earlierRoot,
            Dictionary<string, CapturedSchemaShape?>? currentRoot, string path, string ancestorXid)
        {
            if (earlierLocal is null || currentLocal is null) { return; }
            foreach (var (name, previous) in earlierLocal)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length);
                var subject = $"{path}/uriVariables/{name}";
                if (currentLocal.TryGetValue(name, out var current) ||
                    currentRoot?.TryGetValue(name, out current) == true)
                {
                    CompareShape(previous, current, subject, ancestorXid, depth: 1);
                }
                else if (currentRoot is not null)
                {
                    throw FederationJson.Invalid($"The Thing Model removes URI variable DataSchema '{subject}' from ancestor '{ancestorXid}'.");
                }
            }
            if (earlierRoot is null) { return; }
            foreach (var (name, current) in currentLocal)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length);
                if (!earlierLocal.ContainsKey(name) && earlierRoot.TryGetValue(name, out var previous))
                {
                    CompareShape(previous, current, $"{path}/uriVariables/{name}", ancestorXid, depth: 1);
                }
            }
        }

        async ValueTask CompareNamedSubmodelsAsync(CapturedVersionStructure earlier, CapturedVersionStructure current,
            string parentPath, string ancestorXid, int depth)
        {
            foreach (var (name, previousSubmodel) in earlier.NamedSubmodels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length + parentPath.Length);
                if (previousSubmodel is not null &&
                    current.NamedSubmodels.TryGetValue(name, out var currentSubmodel) &&
                    currentSubmodel is not null && !ReferenceEquals(previousSubmodel, currentSubmodel))
                {
                    await CompareSubmodelStructureAsync(previousSubmodel, currentSubmodel, name,
                        $"{parentPath}submodels/{name}/", ancestorXid, depth).ConfigureAwait(false);
                }
            }
        }

        async ValueTask CompareSubmodelStructureAsync(WotCapturedDependencyNode earlier, WotCapturedDependencyNode current,
            string instanceName, string prefix, string ancestorXid, int depth)
        {
            readBudget.CheckDepth(depth);
            readBudget.CheckHops(depth);
            if (!activeAncestorSubmodels.Add(earlier) || !activeCurrentSubmodels.Add(current))
            {
                throw FederationJson.Invalid($"A matched Thing Model submodel at '{prefix}' contains a composition cycle while comparing ancestor '{ancestorXid}'.");
            }
            CheckDependencyPolicy(earlier);
            CheckDependencyPolicy(current);
            var previous = await ReadCapturedStructureAsync(earlier).ConfigureAwait(false);
            var nextStructure = await ReadCapturedStructureAsync(current).ConfigureAwait(false);
            CompareNamedSchemas(previous, nextStructure, prefix, ancestorXid);
            foreach (var type in previous.RootTypes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + type.Length);
                if (!nextStructure.RootTypes.Contains(type))
                {
                    throw FederationJson.Invalid($"The Thing Model removes root @type '{type}' from submodel '{instanceName}' of ancestor '{ancestorXid}'.");
                }
            }
            foreach (var ((category, name), optional) in previous.Affordances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + category.Length + name.Length);
                if (!nextStructure.Affordances.TryGetValue((category, name), out var newOptional))
                {
                    throw FederationJson.Invalid($"The Thing Model removes affordance '{category}/{name}' from submodel '{instanceName}' of ancestor '{ancestorXid}'.");
                }
                if (optional && !newOptional)
                {
                    throw FederationJson.Invalid($"The Thing Model makes affordance '{category}/{name}' mandatory in submodel '{instanceName}' relative to ancestor '{ancestorXid}'.");
                }
                if (previous.ComparableAffordances.TryGetValue((category, name), out var affordance) &&
                    nextStructure.ComparableAffordances.TryGetValue((category, name), out var currentAffordance))
                {
                    CompareAffordance(affordance, currentAffordance, previous.RootUriVariables, nextStructure.RootUriVariables,
                        $"{prefix}{category}/{name}", ancestorXid);
                }
            }
            foreach (var ((category, name), optional) in nextStructure.Affordances)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + category.Length + name.Length);
                if (!optional && !previous.Affordances.ContainsKey((category, name)))
                {
                    throw FederationJson.Invalid($"The Thing Model adds mandatory affordance '{category}/{name}' in submodel '{instanceName}' relative to ancestor '{ancestorXid}'.");
                }
            }
            await CompareNamedSubmodelsAsync(previous, nextStructure, prefix, ancestorXid, depth + 1).ConfigureAwait(false);
            activeAncestorSubmodels.Remove(earlier);
            activeCurrentSubmodels.Remove(current);
        }

        void CheckDependencyPolicy(WotCapturedDependencyNode dependency)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + dependency.VersionXid.Length);
            var source = dependency.Document.RetainedPolicySource;
            if (source is not null) { CheckSource(source); }
            if (dependency.Document.Context == registry.Context && !ReferenceEquals(source, registry))
            {
                CheckSource(registry);
            }

            void CheckSource(CapturedRegistryReadSource owner)
            {
                owner.CheckRetainedContextPolicy(cancellationToken);
                owner.CheckRetainedDocumentPolicy(dependency.VersionXid, cancellationToken);
                checkedDependencies.Add((owner, dependency.VersionXid));
            }
        }

        void CompareShape(CapturedSchemaShape? earlier, CapturedSchemaShape? current, string subject, string ancestorXid,
            int depth, bool compareSemanticTypes = true)
        {
            if (earlier is null || current is null) { return; }
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(depth);
            readBudget.ChargeWork(1L + subject.Length);
            if (earlier.IsUnrestricted && NarrowsUnrestrictedValues(current, depth))
            {
                throw FederationJson.Invalid($"The Thing Model constrains previously unrestricted '{subject}' relative to ancestor '{ancestorXid}'.");
            }
            if (compareSemanticTypes && earlier.SemanticTypes is { } earlierTypes && current.SemanticTypes is { } currentTypes)
            {
                foreach (var type in earlierTypes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + type.Length);
                    if (!currentTypes.Contains(type))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes @type '{type}' from schema '{subject}' relative to ancestor '{ancestorXid}'.");
                    }
                }
            }
            if (earlier.Alternatives is { } earlierAlternatives)
            {
                var currentFamily = CapturedSchemaFamily(current);
                var untypedValueSet = current.Bounded is { Type: "any" };
                if (current.Alternatives is null && currentFamily is null && !untypedValueSet) { return; }
                foreach (var (family, alternative) in earlierAlternatives)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + family.Length);
                    var currentAlternative = current.Alternatives is { } currentAlternatives
                        ? currentAlternatives.GetValueOrDefault(family)
                        : currentFamily == family || untypedValueSet ? current : null;
                    if (currentAlternative is not null)
                    {
                        CompareShape(alternative, currentAlternative, $"{subject}/oneOf/{family}", ancestorXid, depth + 1,
                            compareSemanticTypes: current.Alternatives is not null);
                    }
                    else if (HasAdmittedValue(alternative, depth + 1))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes the '{family}' DataSchema alternative of '{subject}' relative to ancestor '{ancestorXid}'.");
                    }
                }
                return;
            }
            if (current.Alternatives is { } currentValueBranches &&
                earlier.Bounded is { Type: "any", Allowed: { } earlierValues })
            {
                foreach (var value in earlierValues)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    var family = value.ValueKind switch
                    {
                        JsonValueKind.Number => "numeric",
                        JsonValueKind.String => "string",
                        JsonValueKind.True or JsonValueKind.False => "boolean",
                        JsonValueKind.Null => "null",
                        _ => throw new InvalidOperationException("The captured scalar set contains a non-scalar value.")
                    };
                    if (!currentValueBranches.TryGetValue(family, out var branch) || branch.Bounded is not { } schema ||
                        !AcceptsScalarTypeAndConstraints(schema, value, readBudget, cancellationToken) ||
                        schema.Allowed is { } allowed && !ContainsScalarValue(allowed, value, readBudget, cancellationToken))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes an allowed value from '{subject}' relative to ancestor '{ancestorXid}'.");
                    }
                }
                return;
            }
            if (current.Alternatives is { } alternatives && CapturedSchemaFamily(earlier) is { } earlierFamily)
            {
                if (alternatives.TryGetValue(earlierFamily, out var alternative))
                {
                    CompareShape(earlier, alternative, $"{subject}/oneOf/{earlierFamily}", ancestorXid, depth + 1,
                        compareSemanticTypes: false);
                }
                else if (HasAdmittedValue(earlier, depth))
                {
                    throw FederationJson.Invalid($"The Thing Model excludes the '{earlierFamily}' DataSchema of '{subject}' relative to ancestor '{ancestorXid}'.");
                }
                return;
            }
            if (earlier.Members is { } earlierMembers && current.Members is { } currentMembers)
            {
                foreach (var (member, memberSchema) in earlierMembers.Declared)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Length);
                    if (!currentMembers.Declared.TryGetValue(member, out var currentMemberSchema))
                    {
                        throw FederationJson.Invalid($"The Thing Model removes object member '{member}' from '{subject}' relative to ancestor '{ancestorXid}'.");
                    }
                    CompareShape(memberSchema, currentMemberSchema, $"{subject}/{member}", ancestorXid, depth + 1);
                }
                bool? earlierIsEmpty = null;
                foreach (var member in currentMembers.Required)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Length);
                    if (!earlierMembers.Required.Contains(member) &&
                        !(earlierIsEmpty ??= IsProvablyEmpty(earlier, depth)))
                    {
                        throw FederationJson.Invalid($"The Thing Model requires new object member '{member}' in '{subject}' relative to ancestor '{ancestorXid}'.");
                    }
                }
                bool? earlierAdmitsObject = null;
                foreach (var (member, memberSchema) in currentMembers.Declared)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Length);
                    if (!earlierMembers.Declared.ContainsKey(member) &&
                        NarrowsUnrestrictedValues(memberSchema, depth + 1) &&
                        (earlierAdmitsObject ??= HasAdmittedValue(earlier, depth)))
                    {
                        throw FederationJson.Invalid($"The Thing Model constrains previously unrestricted '{subject}/{member}' relative to ancestor '{ancestorXid}'.");
                    }
                }
            }
            CompareSchema(earlier, current, subject, ancestorXid, depth);
            if (earlier.Bounded is { Type: "array" } previousArray && current.Bounded is { Type: "array" } &&
                previousArray.Upper?.Value.Significand.IsZero != true)
            {
                var previouslyDeclaredItems = earlier.Item is not null || earlier.TupleItems is not null;
                var currentlyDeclaredItems = current.Item is not null || current.TupleItems is not null;
                if (previouslyDeclaredItems && !currentlyDeclaredItems &&
                    !ArrayCannotReachLength(earlier, BigInteger.Max(BigInteger.One,
                        previousArray.Lower?.Value.ToBigInteger() ?? BigInteger.Zero), depth))
                {
                    throw FederationJson.Invalid($"The Thing Model removes the item DataSchema of '{subject}' relative to ancestor '{ancestorXid}'.");
                }
                if (!previouslyDeclaredItems)
                {
                    if (NarrowsUnrestrictedValues(current.Item, depth + 1)) { RejectAddedItemType($"{subject}/items"); }
                    if (current.TupleItems is { } tuple)
                    {
                        var limit = previousArray.Upper?.Value.ToBigInteger() ?? tuple.Count;
                        for (var index = 0; index < tuple.Count && index < limit; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork();
                            if (NarrowsUnrestrictedValues(tuple[index], depth + 1))
                            {
                                RejectAddedItemType($"{subject}/items/{index.ToString(CultureInfo.InvariantCulture)}");
                            }
                        }
                    }
                }
            }
            if (earlier.Item is not null && current.Item is not null &&
                earlier.Bounded?.Upper?.Value.Significand.IsZero != true &&
                !IsProvablyEmpty(earlier.Item, depth + 1))
            {
                CompareShape(earlier.Item, current.Item, $"{subject}/items", ancestorXid, depth + 1);
            }
            if (earlier.TupleItems is not null || current.TupleItems is not null)
            {
                var previousTuple = earlier.TupleItems;
                var currentTuple = current.TupleItems;
                if (previousTuple is null && earlier.Item is null || currentTuple is null && current.Item is null) { return; }
                var earlierMaximum = earlier.Bounded?.Upper?.Value.ToBigInteger();
                var commonArity = Math.Min(previousTuple?.Count ?? int.MaxValue, currentTuple?.Count ?? int.MaxValue);
                var limit = (int)BigInteger.Min(earlierMaximum ?? commonArity, commonArity);
                if (previousTuple is null)
                {
                    if (!HasAdmittedValue(earlier.Item, depth + 1)) { return; }
                }
                else
                {
                    var minimum = earlier.Bounded?.Lower?.Value.ToBigInteger() ?? BigInteger.Zero;
                    var requiredPrefix = (int)BigInteger.Min(minimum, previousTuple.Count);
                    var addedLimit = currentTuple is null ? 0 :
                        (int)BigInteger.Min(earlierMaximum ?? currentTuple.Count, currentTuple.Count);
                    var checkRemovedPosition = currentTuple is not null && currentTuple.Count < previousTuple.Count &&
                        (earlierMaximum is null || earlierMaximum > currentTuple.Count);
                    var witnessLength = addedLimit > previousTuple.Count
                        ? previousTuple.Count : Math.Max(requiredPrefix, limit + (checkRemovedPosition ? 1 : 0));
                    var reachable = 0;
                    while (reachable < witnessLength && HasAdmittedValue(previousTuple[reachable], depth + 1))
                    {
                        reachable++;
                    }
                    if (reachable < requiredPrefix) { return; }
                    if (checkRemovedPosition && currentTuple is not null && reachable > currentTuple.Count)
                    {
                        RejectRemovedItemSchema(currentTuple.Count);
                    }
                    limit = Math.Min(limit, reachable);
                    if (currentTuple is not null && reachable == previousTuple.Count)
                    {
                        for (var index = previousTuple.Count; index < addedLimit; index++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork();
                            if (NarrowsUnrestrictedValues(currentTuple[index], depth + 1))
                            {
                                RejectAddedItemType($"{subject}/items/{index.ToString(CultureInfo.InvariantCulture)}");
                            }
                        }
                    }
                }
                for (var index = 0; index < limit; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    var position = index.ToString(CultureInfo.InvariantCulture);
                    CompareShape(previousTuple is null ? earlier.Item : previousTuple[index],
                        currentTuple is null ? current.Item : currentTuple[index],
                        $"{subject}/items/{position}", ancestorXid, depth + 1);
                }
                if (previousTuple is not null && currentTuple is null && limit == previousTuple.Count &&
                    (earlierMaximum is null || earlierMaximum > limit) &&
                    NarrowsUnrestrictedValues(current.Item, depth + 1))
                {
                    RejectAddedItemType($"{subject}/items/{limit.ToString(CultureInfo.InvariantCulture)}");
                }
                if (previousTuple is null && currentTuple is not null &&
                    (earlierMaximum is null || earlierMaximum > currentTuple.Count))
                {
                    RejectRemovedItemSchema(currentTuple.Count);
                }
            }

            void RejectAddedItemType(string path) =>
                throw FederationJson.Invalid($"The Thing Model constrains previously unrestricted '{path}' relative to ancestor '{ancestorXid}'.");

            void RejectRemovedItemSchema(int index) =>
                throw FederationJson.Invalid($"The Thing Model removes the item DataSchema of '{subject}/items/{index.ToString(CultureInfo.InvariantCulture)}' relative to ancestor '{ancestorXid}'.");
        }

        bool NarrowsUnrestrictedValues(CapturedSchemaShape? shape, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(depth);
            readBudget.ChargeWork();
            if (shape?.Bounded is not null || shape?.Members is not null) { return true; }
            if (shape?.Alternatives is not { } alternatives) { return false; }
            if (alternatives.Count < 6) { return true; }
            foreach (var alternative in alternatives.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (alternative.Members is { Required.Count: > 0 } ||
                    alternative.Bounded is { Type: "integer" } or { Lower: not null } or { Upper: not null } or { MultipleOf: not null })
                {
                    return true;
                }
                if (alternative.Bounded is { Allowed: { } allowed } bounded &&
                    (bounded.Type == "string" || LosesValuesWhenMadeFinite(bounded, bounded, allowed)))
                {
                    return true;
                }
                if (alternative.Members is { } members &&
                    members.Declared.Values.Any(member => NarrowsUnrestrictedValues(member, depth + 2)) ||
                    alternative.Item is { } item && NarrowsUnrestrictedValues(item, depth + 2) ||
                    alternative.TupleItems is { } tuple && tuple.Any(item => NarrowsUnrestrictedValues(item, depth + 2)))
                {
                    return true;
                }
            }
            return false;
        }

        void CompareSchema(CapturedSchemaShape earlierShape, CapturedSchemaShape currentShape, string subject, string ancestorXid,
            int depth)
        {
            if (earlierShape.Members is not null && currentShape.Bounded is { } nonObject &&
                HasAdmittedValue(earlierShape, depth))
            {
                RejectTypeChange("object", nonObject.Type);
            }
            if (earlierShape.Bounded is not { } earlier) { return; }
            if (currentShape.Members is not null && HasAdmittedValue(earlierShape, depth))
            {
                RejectTypeChange(earlier.Type, "object");
            }
            if (currentShape.Bounded is not { } current) { return; }
            if (earlier.Type != current.Type && (current.Type != "any" || earlier.Type == "array") &&
                !(earlier.Type is ("integer" or "number") && current.Type is ("integer" or "number")) &&
                earlier.Allowed is null && HasAdmittedValue(earlierShape, depth))
            {
                RejectTypeChange(earlier.Type, current.Type);
            }
            if (earlier is { Type: "number", Lower: null, Upper: null, MultipleOf: null, Allowed: null } &&
                current is { Type: "integer", Lower: null, Upper: null, MultipleOf: null, Allowed: null })
            {
                throw FederationJson.Invalid($"The Thing Model narrows the DataSchema type of '{subject}' from 'number' to 'integer' relative to ancestor '{ancestorXid}'.");
            }
            string? narrowed = null;
            if (earlier.Allowed is null && current.Allowed is null)
            {
                if (current.Type is "number" or "integer")
                {
                    narrowed = earlier.Type switch
                    {
                        "number" => CompareDecimalValues(earlier, current),
                        "integer" => CompareIntegerValues(earlier, current),
                        _ => null
                    };
                }
                else if (earlier.Type == current.Type && current.Type is ("string" or "array") &&
                    TightensLengthBounds(earlierShape, earlier, current, depth))
                {
                    narrowed = current.Type == "string" ? "string length" : "array length";
                }
            }
            if (narrowed is not null)
            {
                throw FederationJson.Invalid($"The Thing Model narrows the {narrowed} of '{subject}' relative to ancestor '{ancestorXid}'.");
            }
            if (earlier.Allowed is { } oldValues
                ? oldValues.Any(value => AcceptsScalarTypeAndConstraints(earlier, value, readBudget, cancellationToken) &&
                    (!AcceptsScalarTypeAndConstraints(current, value, readBudget, cancellationToken) ||
                     current.Allowed is { } newValues && !ContainsScalarValue(newValues, value, readBudget, cancellationToken)))
                : current.Allowed is { } explicitValues && LosesValuesWhenMadeFinite(earlier, current, explicitValues))
            {
                throw FederationJson.Invalid($"The Thing Model removes an allowed value from '{subject}' relative to ancestor '{ancestorXid}'.");
            }

            void RejectTypeChange(string previousType, string currentType)
            {
                var previous = previousType == "any" ? "scalar value set" : previousType;
                var next = currentType == "any" ? "scalar value set" : currentType;
                throw FederationJson.Invalid($"The Thing Model narrows the DataSchema type of '{subject}' from '{previous}' to '{next}' relative to ancestor '{ancestorXid}'.");
            }
        }

        bool TightensLengthBounds(CapturedSchemaShape earlierShape, CapturedPropertySchema earlier,
            CapturedPropertySchema current, int depth)
        {
            var raisesMinimum = Tightens(current.Lower, earlier.Lower, lower: true, readBudget);
            var lowersMaximum = !raisesMinimum && Tightens(current.Upper, earlier.Upper, lower: false, readBudget);
            if (current.Type == "string") { return raisesMinimum || lowersMaximum; }
            if ((raisesMinimum || lowersMaximum) && earlier.Lower is { } oldMinimum &&
                ArrayCannotReachLength(earlierShape, oldMinimum.Value.ToBigInteger(), depth))
            {
                return false;
            }
            return raisesMinimum || lowersMaximum && current.Upper is { } maximum &&
                !ArrayCannotReachLength(earlierShape, maximum.Value.ToBigInteger() + BigInteger.One, depth);
        }

        bool ArrayCannotReachLength(CapturedSchemaShape shape, BigInteger length, int depth)
        {
            if (shape.TupleItems is not { } tuple) { return HasEmptyItemDomain(shape.Item); }
            for (var index = 0; index < tuple.Count && index < length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                if (HasEmptyItemDomain(tuple[index])) { return true; }
            }
            return false;

            bool HasEmptyItemDomain(CapturedSchemaShape? item) =>
                item is not null && IsProvablyEmpty(item, depth + 1);
        }

        bool IsProvablyEmpty(CapturedSchemaShape? shape, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(depth);
            readBudget.ChargeWork();
            if (shape?.Bounded is { } scalar && IsScalarPropertyType(scalar.Type))
            {
                return !HasAdmittedValue(shape, depth);
            }
            if (shape?.Bounded is { Type: "array", Lower: { } minimum })
            {
                return ArrayCannotReachLength(shape, minimum.Value.ToBigInteger(), depth);
            }
            if (shape?.Alternatives is { } alternatives)
            {
                return alternatives.Values.All(alternative => IsProvablyEmpty(alternative, depth + 1));
            }
            if (shape?.Members is { } members)
            {
                foreach (var name in members.Required)
                {
                    readBudget.ChargeWork(1L + name.Length);
                    if (members.Declared.TryGetValue(name, out var member) && IsProvablyEmpty(member, depth + 1))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        bool HasAdmittedValue(CapturedSchemaShape? shape, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(depth);
            readBudget.ChargeWork();
            if (shape is null) { return false; }
            if (shape.IsUnrestricted) { return true; }
            if (shape.Alternatives is { } alternatives)
            {
                return alternatives.Values.Any(alternative => HasAdmittedValue(alternative, depth + 1));
            }
            if (shape.Members is { } members)
            {
                foreach (var name in members.Required)
                {
                    readBudget.ChargeWork(1L + name.Length);
                    if (members.Declared.TryGetValue(name, out var member) && !HasAdmittedValue(member, depth + 1))
                    {
                        return false;
                    }
                }
                return true;
            }
            if (shape.Bounded is not { } schema) { return false; }
            if (schema.Allowed is { } allowed)
            {
                return allowed.Any(value => AcceptsScalarTypeAndConstraints(schema, value, readBudget, cancellationToken));
            }
            if (schema.Type == "integer")
            {
                var period = IntegerPeriod(schema);
                var first = AlignIntegerBoundToPeriod(IntegerBound(schema.Lower, true), period, true);
                var last = AlignIntegerBoundToPeriod(IntegerBound(schema.Upper, false), period, false);
                return !(first > last);
            }
            if (schema.Type == "number" && schema.MultipleOf is { } step)
            {
                return !(DecimalIndex(schema.Lower, step, true) > DecimalIndex(schema.Upper, step, false));
            }
            // These scalar schemas have already passed type and bound validation.
            if (schema.Type != "array") { return IsScalarPropertyType(schema.Type); }
            if (schema.Lower is null) { return true; }
            if (shape.TupleItems is { } tuple)
            {
                var minimum = schema.Lower.Value.ToBigInteger();
                for (var index = 0; index < tuple.Count && index < minimum; index++)
                {
                    if (!HasAdmittedValue(tuple[index], depth + 1)) { return false; }
                }
                return true;
            }
            return shape.Item is null || HasAdmittedValue(shape.Item, depth + 1);
        }

        string? CompareDecimalValues(CapturedPropertySchema earlier, CapturedPropertySchema current)
        {
            if (earlier.MultipleOf is not { } step)
            {
                if (Tightens(current.Lower, earlier.Lower, lower: true, readBudget) ||
                    Tightens(current.Upper, earlier.Upper, lower: false, readBudget))
                {
                    return "numeric range";
                }
                var point = earlier.Lower is { } low && low.Value.Equals(earlier.Upper?.Value) ? low.Value : null;
                if (current.Type == "integer" && point?.IsInteger != true) { return "numeric type"; }
                if (current.MultipleOf is null) { return null; }
                return point is not null &&
                    CapturedDecimalIsMultiple(point, current.MultipleOf, readBudget, cancellationToken)
                    ? null : "allowed multiples";
            }

            var first = DecimalIndex(earlier.Lower, step, lower: true);
            var last = DecimalIndex(earlier.Upper, step, lower: false);
            if (first > last) { return null; }
            if (DecimalIndex(current.Lower, step, lower: true) is { } lower && (first is null || first.Value < lower) ||
                DecimalIndex(current.Upper, step, lower: false) is { } upper && (last is null || last.Value > upper))
            {
                return "numeric range";
            }
            var singletonIndex = first == last ? first : null;
            if (current.Type == "integer" && !PreservesStep(s_unitDecimalStep)) { return "numeric type"; }
            return current.MultipleOf is { } targetStep && !PreservesStep(targetStep) ? "allowed multiples" : null;

            bool PreservesStep(RegistryNumber target)
            {
                if (singletonIndex is not { } only)
                {
                    return CapturedDecimalIsMultiple(step, target, readBudget, cancellationToken);
                }
                var (numerator, denominator) = CapturedDecimalRatio(step, target, readBudget, cancellationToken);
                var indexPeriod = denominator / BigInteger.GreatestCommonDivisor(numerator, denominator);
                readBudget.ChargeWork(1L + only.GetByteCount() + indexPeriod.GetByteCount());
                return only % indexPeriod == BigInteger.Zero;
            }
        }

        BigInteger? DecimalIndex(NumericEdge? edge, RegistryNumber step, bool lower)
        {
            if (edge is null) { return null; }
            var (numerator, denominator) = CapturedDecimalRatio(edge.Value, step, readBudget, cancellationToken);
            var quotient = BigInteger.DivRem(numerator, denominator, out var remainder);
            return quotient + (remainder.IsZero ? edge.Exclusive ? lower ? 1 : -1 : 0 :
                lower ? Math.Max(0, remainder.Sign) : Math.Min(0, remainder.Sign));
        }

        string? CompareIntegerValues(CapturedPropertySchema earlier, CapturedPropertySchema current)
        {
            var period = IntegerPeriod(earlier);
            var first = AlignIntegerBoundToPeriod(IntegerBound(earlier.Lower, true), period, true);
            var last = AlignIntegerBoundToPeriod(IntegerBound(earlier.Upper, false), period, false);
            if (first > last) { return null; }
            if (IntegerBound(current.Lower, true) is { } lower && (first is null || first.Value < lower) ||
                IntegerBound(current.Upper, false) is { } upper && (last is null || last.Value > upper))
            {
                return "integer range";
            }
            var targetPeriod = IntegerPeriod(current);
            var single = first is not null && first == last;
            // With two or more retained multiples, the target step must divide their spacing.
            var divisorTest = single ? first.GetValueOrDefault() : period;
            readBudget.ChargeWork(1L + divisorTest.GetByteCount() + targetPeriod.GetByteCount());
            return divisorTest % targetPeriod == BigInteger.Zero ? null : "allowed multiples";

        }

        BigInteger IntegerPeriod(CapturedPropertySchema schema) => schema.MultipleOf is { } step
            ? CapturedIntegerPeriod(step, readBudget, cancellationToken) : BigInteger.One;
        BigInteger? IntegerBound(NumericEdge? edge, bool lower) => edge is null ? null :
            CapturedIntegerBound(edge.Value, edge.Exclusive, lower, readBudget, cancellationToken);

        bool LosesValuesWhenMadeFinite(CapturedPropertySchema earlier, CapturedPropertySchema current, JsonElement[] values)
        {
            BigInteger count;
            if (earlier.Type == "integer")
            {
                var period = IntegerPeriod(earlier);
                var first = AlignIntegerBoundToPeriod(IntegerBound(earlier.Lower, true), period, true);
                var last = AlignIntegerBoundToPeriod(IntegerBound(earlier.Upper, false), period, false);
                if (first is null || last is null) { return true; }
                count = (last.Value - first.Value) / period + 1;
            }
            else if (earlier.Type == "number")
            {
                if (earlier.MultipleOf is { } step)
                {
                    var first = DecimalIndex(earlier.Lower, step, true);
                    var last = DecimalIndex(earlier.Upper, step, false);
                    if (first is null || last is null) { return true; }
                    count = last.Value - first.Value + 1;
                }
                else
                {
                    if (earlier.Lower is not { } point || !point.Value.Equals(earlier.Upper?.Value)) { return true; }
                    count = 1;
                }
            }
            else if (earlier.Type == "boolean") { count = 2; }
            else if (earlier.Type == "null") { count = 1; }
            else if (earlier.Type == "string")
            {
                var maximum = earlier.Upper?.Value.ToBigInteger();
                // Two Unicode scalar positions already exceed the capacity of a JSON element array.
                if (maximum is null || maximum > 1) { return true; }
                const int unicodeScalarCount = 0x110000 - 0x800;
                count = maximum == BigInteger.Zero ? 1 : unicodeScalarCount + (earlier.Lower is null ? 1 : 0);
            }
            else { return false; }

            if (count <= 0) { return false; }
            if (count > values.Length) { return true; }
            var retained = new List<JsonElement>();
            foreach (var value in values)
            {
                if (AcceptsScalarTypeAndConstraints(earlier, value, readBudget, cancellationToken) &&
                    AcceptsScalarTypeAndConstraints(current, value, readBudget, cancellationToken) &&
                    !ContainsScalarValue(retained, value, readBudget, cancellationToken))
                {
                    retained.Add(value);
                }
            }
            return retained.Count < count;
        }

        async ValueTask<CapturedVersionStructure> ReadStructureAsync(
            (string VersionXid, FederationDocument Document) revision)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!nodes.TryGetValue(revision.VersionXid, out var node))
            {
                throw FederationJson.Invalid("The captured Thing Model graph must include every exact Version on the retained lineage.");
            }
            var document = node.Document.Document;
            readBudget.ChargeWork(1L + (document.Base?.Length ?? 0) + (revision.Document.Base?.Length ?? 0));
            if (!ReferenceEquals(document, revision.Document))
            {
                readBudget.ChargeWork(1L + Math.Min(document.Length, revision.Document.Length));
                if (!StringComparer.Ordinal.Equals(document.Base, revision.Document.Base) ||
                    !document.ExactBytes.SequenceEqual(revision.Document.ExactBytes))
                {
                    throw FederationJson.Invalid("The captured Thing Model graph disagrees with the retained Version's bytes or base.");
                }
            }
            return await ReadCapturedStructureAsync(node).ConfigureAwait(false);
        }

        async ValueTask<CapturedVersionStructure> ReadCapturedStructureAsync(WotCapturedDependencyNode node)
        {
            var document = node.Document.Document;
            var extensionChain = ReadCapturedThingModelAncestors(graph, node, readBudget, cancellationToken);
            foreach (var dependency in extensionChain) { CheckDependencyPolicy(dependency); }
            var requirements = await ReadCapturedAffordanceRequirementsAsync(graph, node, readBudget, cancellationToken)
                .ConfigureAwait(false);
            var result = new Dictionary<(string Category, string Name), bool>();
            foreach (var requirement in requirements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + requirement.Category.Length + requirement.Name.Length);
                result.Add((requirement.Category, requirement.Name), requirement.IsOptional);
            }
            var rootTypes = await node.Inventory.Readers.ReadTypes(document, "", node.DocumentUri,
               graph.Contexts, readBudget, cancellationToken).ConfigureAwait(false);
            var namedSubmodels = new Dictionary<string, WotCapturedDependencyNode?>(StringComparer.Ordinal);
            for (var index = extensionChain.Count - 1; index >= -1; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var owner = index < 0 ? node : extensionChain[index];
                if (HasOverlappingOrdinaryReference(owner, "", includeDescendants: false))
                {
                    namedSubmodels.Clear();
                    break;
                }
                readBudget.ChargeWork(1L + owner.Inventory.Links.Count);
                if (!owner.Inventory.Links.Any(static link => link.Operator == "tm:submodel")) { continue; }
                var children = await ReadCapturedSubmodelsAsync(graph, owner, readBudget, cancellationToken).ConfigureAwait(false);
                foreach (var child in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CheckDependencyPolicy(child.Model);
                    if (child.InstanceName is not { Length: > 0 } name) { continue; }
                    readBudget.ChargeWork(1L + name.Length);
                    if (!namedSubmodels.TryAdd(name, child.Model)) { namedSubmodels[name] = null; }
                }
            }
            var direct = new Dictionary<(string Category, string Name), CapturedAffordanceStructure>();
            Dictionary<string, CapturedSchemaShape?>? namedSchemas = null;
            Dictionary<string, CapturedSchemaShape?>? rootUriVariables = null;
            if (!HasOverlappingOrdinaryReference(node, "", includeDescendants: false))
            {
                var modelsWithReferences = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
                if (node.Inventory.OrdinaryReferences.Count != 0) { modelsWithReferences.Add(node); }
                foreach (var owner in extensionChain)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork();
                    if (owner.Inventory.OrdinaryReferences.Count != 0) { modelsWithReferences.Add(owner); }
                }
                namedSchemas = new(StringComparer.Ordinal);
                rootUriVariables = new(StringComparer.Ordinal);
                var rootMemberMeanings = new Dictionary<string, string?>(StringComparer.Ordinal);
                var rootVariableLocations = new Dictionary<string, List<CapturedSchemaLocation?>>(StringComparer.Ordinal);
                for (var index = extensionChain.Count - 1; index >= -1; index--)
                {
                    var owner = index < 0 ? node : extensionChain[index];
                    var members = await ReadRootSchemaMembersAsync(owner, graph.Contexts, readBudget, cancellationToken)
                        .ConfigureAwait(false);
                    if (members is null)
                    {
                        namedSchemas = null;
                        rootUriVariables = null;
                        break;
                    }
                    if (namedSchemas is not null &&
                        !await ReadSchemaMapAsync(owner, "", members, namedSchemas, "schemaDefinitions",
                            ReadComparableSchemaShapeAsync, readBudget, cancellationToken).ConfigureAwait(false))
                    {
                        namedSchemas = null;
                    }
                    if (rootUriVariables is not null)
                    {
                        var declared = new Dictionary<string, CapturedSchemaShape?>(StringComparer.Ordinal);
                        if (!await ReadSchemaMapAsync(owner, "", members, declared, "uriVariables",
                            ReadComparableSchemaShapeAsync, readBudget, cancellationToken,
                            RecordRootVariableLocation).ConfigureAwait(false))
                        {
                            rootUriVariables = null;
                        }
                        else
                        {
                            foreach (var (name, schema) in declared)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                readBudget.ChargeWork(1L + name.Length);
                                if (!rootUriVariables.TryAdd(name, schema)) { rootUriVariables[name] = null; }
                            }
                        }
                        foreach (var (member, iri) in members)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + member.Name.Length + (iri?.Length ?? 0));
                            if (rootMemberMeanings.TryAdd(member.Name, iri)) { continue; }
                            var inheritedIri = rootMemberMeanings[member.Name];
                            if (inheritedIri == iri) { continue; }
                            if (inheritedIri == ProjectionUriVariablesIri || iri == ProjectionUriVariablesIri)
                            {
                                rootUriVariables = null;
                            }
                            if (inheritedIri == NamedDataSchemaMapIri || iri == NamedDataSchemaMapIri)
                            {
                                namedSchemas = null;
                            }
                        }
                    }
                    if (namedSchemas is null && rootUriVariables is null) { break; }
                }
                if (rootUriVariables is not null)
                {
                    await CompareRepeatedVariableDeclarationsAsync(rootUriVariables, rootVariableLocations).ConfigureAwait(false);
                }
                var layers = await ReadCapturedThingModelAffordanceLayersAsync(graph, node, readBudget, cancellationToken)
                    .ConfigureAwait(false);
                var byAffordance = new Dictionary<(string Category, string Name), List<WotCapturedThingModelAffordance>>();
                var authoredLocations = new Dictionary<WotCapturedDependencyNode,
                    Dictionary<string, (string Category, string Name)>>(ReferenceEqualityComparer.Instance);
                foreach (var layer in layers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + layer.Category.Length + layer.Name.Length);
                    var key = (layer.Category, layer.Name);
                    if (!byAffordance.TryGetValue(key, out var definitions)) { byAffordance.Add(key, definitions = []); }
                    definitions.Add(layer);
                    if (modelsWithReferences.Contains(layer.Model))
                    {
                        readBudget.ChargeWork(1L + layer.DefinitionPointer.Length);
                        if (!authoredLocations.TryGetValue(layer.Model, out var locations))
                        {
                            authoredLocations.Add(layer.Model, locations = new(StringComparer.Ordinal));
                        }
                        locations.TryAdd(layer.DefinitionPointer, key);
                    }
                }
                var unscopedReferences = new HashSet<WotCapturedDependencyNode>(ReferenceEqualityComparer.Instance);
                var scopedReferences = new Dictionary<(string Category, string Name), HashSet<WotCapturedDependencyNode>>();
                foreach (var owner in modelsWithReferences)
                {
                    if (!authoredLocations.TryGetValue(owner, out var locations))
                    {
                        unscopedReferences.Add(owner);
                        continue;
                    }
                    foreach (var reference in owner.Inventory.OrdinaryReferences)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var pointer = reference.SourcePointer;
                        while (pointer.Length != 0)
                        {
                            readBudget.ChargeWork(1L + pointer.Length);
                            if (locations.TryGetValue(pointer, out var key))
                            {
                                if (!scopedReferences.TryGetValue(key, out var owners))
                                {
                                    scopedReferences.Add(key, owners = new(ReferenceEqualityComparer.Instance));
                                }
                                owners.Add(owner);
                                break;
                            }
                            pointer = pointer[..pointer.LastIndexOf('/')];
                        }
                        if (pointer.Length == 0) { unscopedReferences.Add(owner); }
                    }
                }
                foreach (var (key, definitions) in byAffordance)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + key.Category.Length + key.Name.Length);
                    if (definitions.Count > 1)
                    {
                        if (unscopedReferences.Count != 0 || scopedReferences.ContainsKey(key)) { continue; }
                        if (await HasOnlyPresentationChangesAsync(definitions).ConfigureAwait(false))
                        {
                            direct.Add(key, await ReadAuthoredAffordanceAsync(definitions[0]).ConfigureAwait(false));
                        }
                        else if (key.Category == "properties" &&
                            await ReadBoundedOverrideShapeAsync(definitions.Select(static definition =>
                                new CapturedSchemaLocation(definition.Model, definition.DefinitionPointer, definition.Value)).ToArray())
                                .ConfigureAwait(false) is { } merged)
                        {
                            direct.Add(key, new(merged.SemanticTypes, merged.Schema, merged.Access, merged.Operations,
                                null, merged.LocalVariables));
                        }
                        continue;
                    }
                    var layer = definitions[0];
                    var declaringNode = layer.Model;
                    if (HasForeignOwner(unscopedReferences, declaringNode) ||
                        scopedReferences.TryGetValue(key, out var owners) && HasForeignOwner(owners, declaringNode)) { continue; }
                    if (HasOverlappingOrdinaryReference(declaringNode, layer.DefinitionPointer, includeDescendants: true))
                    {
                        if (layer.Category == "properties")
                        {
                            var source = new CapturedSchemaLocation(declaringNode, layer.DefinitionPointer, layer.Value);
                            if (await ResolveSchemaImportAsync(source, allowPatches: true).ConfigureAwait(false) is { } import)
                            {
                                if (import.Patches.Count == 0 &&
                                    await MatchTerminalAffordanceAsync(layer, import.Terminal).ConfigureAwait(false) is { } matching)
                                {
                                    direct.Add(key, await ReadAuthoredAffordanceAsync(matching).ConfigureAwait(false));
                                }
                                else if (await ReadResolvedImportedSchemaShapeAsync(import.Terminal, import.Patches,
                                    includeSemanticTypes: false).ConfigureAwait(false) is { } schema)
                                {
                                    direct.Add(key, new(null, schema, null, null, null));
                                }
                            }
                        }
                        else if (layer.Category is ("actions" or "events") &&
                            !HasOverlappingOrdinaryReference(declaringNode, layer.DefinitionPointer, includeDescendants: false))
                        {
                            var authored = new CapturedSchemaLocation(declaringNode, layer.DefinitionPointer, layer.Value);
                            var payloadMembers = await ReadSchemaMembersAsync(authored, graph.Contexts, readBudget,
                                cancellationToken).ConfigureAwait(false);
                            var importedPayloads = await ReadAffordancePayloadsAsync(layer, payloadMembers,
                                ReadComparableSchemaShapeAsync, readBudget, cancellationToken).ConfigureAwait(false);
                            direct.Add(key, new(null, null, null, null, importedPayloads));
                        }
                        else if (layer.Category is ("actions" or "events") &&
                            await ResolvePureAffordanceImportAsync(layer).ConfigureAwait(false) is { } terminal)
                        {
                            direct.Add(key, await ReadAuthoredAffordanceAsync(terminal).ConfigureAwait(false));
                        }
                        continue;
                    }
                    direct.Add(key, await ReadAuthoredAffordanceAsync(layer).ConfigureAwait(false));
                }

                static bool HasForeignOwner(HashSet<WotCapturedDependencyNode> owners, WotCapturedDependencyNode declaringNode) =>
                    owners.Count > (owners.Contains(declaringNode) ? 1 : 0);

                void RecordRootVariableLocation(string name, CapturedSchemaLocation? location)
                {
                    if (!rootVariableLocations.TryGetValue(name, out var locations))
                    {
                        rootVariableLocations.Add(name, locations = []);
                    }
                    locations.Add(location);
                }
            }
            return new(result, rootTypes, direct, namedSchemas, rootUriVariables, namedSubmodels);
        }

        async ValueTask<bool> HasOnlyPresentationChangesAsync(IReadOnlyList<WotCapturedThingModelAffordance> definitions)
        {
            var inherited = definitions[0];
            var inheritedMeanings = new Dictionary<string, string?>(StringComparer.Ordinal);
            for (var index = 1; index < definitions.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var layer = definitions[index];
                if (layer.Value.TryGetProperty("type", out _) || layer.Value.TryGetProperty("@type", out _)) { return false; }
                var members = await ReadSchemaMembersAsync(new(layer.Model, layer.DefinitionPointer, layer.Value),
                    graph.Contexts, readBudget, cancellationToken).ConfigureAwait(false);
                foreach (var (member, iri) in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length + (iri?.Length ?? 0));
                    if (iri is null || !WotJsonLdBaseResolver.IsWotPresentationAnnotation(iri))
                    {
                        return false;
                    }
                    if (!inherited.Value.TryGetProperty(member.Name, out _)) { continue; }
                    if (!inheritedMeanings.TryGetValue(member.Name, out var previousIri))
                    {
                        previousIri = await ReadGraphMemberMeaningAsync(inherited.Model, inherited.DefinitionPointer,
                            member.Name, graph.Contexts, readBudget, cancellationToken).ConfigureAwait(false);
                        inheritedMeanings.Add(member.Name, previousIri);
                    }
                    if (previousIri != iri) { return false; }
                }
            }
            return true;
        }

        async ValueTask<CapturedAffordanceStructure> ReadAuthoredAffordanceAsync(WotCapturedThingModelAffordance layer)
        {
            var owner = layer.Model;
            var (types, operations, hasDefaultOperation) = await owner.Inventory.Readers.ReadFormShape(
                owner.Document.Document, layer.DefinitionPointer, owner.DocumentUri, graph.Contexts,
                readBudget, cancellationToken).ConfigureAwait(false);
            CapturedSchemaShape? schema = null;
            Dictionary<string, CapturedSchemaShape?>? payloads = null;
            PropertyAccess access = default;
            var location = new CapturedSchemaLocation(owner, layer.DefinitionPointer, layer.Value);
            var members = await ReadSchemaMembersAsync(location, graph.Contexts, readBudget, cancellationToken).ConfigureAwait(false);
            Dictionary<string, CapturedSchemaShape?>? uriVariables = new(StringComparer.Ordinal);
            if (!await ReadSchemaMapAsync(owner, layer.DefinitionPointer, members, uriVariables, "uriVariables",
                ReadComparableSchemaShapeAsync, readBudget, cancellationToken).ConfigureAwait(false))
            {
                uriVariables = null;
            }
            if (layer.Category == "properties")
            {
                access = ReadPropertyAccess(layer.DefinitionPointer, members, readBudget, cancellationToken);
                members.RemoveAll(static entry => entry.Iri == ProjectionUriVariablesIri);
                schema = await ReadSchemaShapeAsync(location, types, members, graph.Contexts, readBudget,
                    1, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                payloads = await ReadAffordancePayloadsAsync(layer, members, ReadComparableSchemaShapeAsync,
                    readBudget, cancellationToken).ConfigureAwait(false);
            }
            if (hasDefaultOperation && operations is not null)
            {
                operations = ApplyDefaultFormOperations(layer.Category, access, operations);
            }
            return new(KeepSchemaSemanticTypes(types, readBudget), schema, access, operations, payloads, uriVariables);
        }

        async ValueTask<WotCapturedThingModelAffordance?> ResolvePureAffordanceImportAsync(WotCapturedThingModelAffordance layer)
        {
            var source = new CapturedSchemaLocation(layer.Model, layer.DefinitionPointer, layer.Value);
            return await ResolveSchemaImportAsync(source, allowPatches: false).ConfigureAwait(false) is { } import
                ? await MatchTerminalAffordanceAsync(layer, import.Terminal).ConfigureAwait(false) : null;
        }

        async ValueTask<WotCapturedThingModelAffordance?> MatchTerminalAffordanceAsync(
            WotCapturedThingModelAffordance layer, CapturedSchemaLocation terminal)
        {
            var root = await ParseAcquiredDocumentAsync(terminal.Model.Document, readBudget, cancellationToken).ConfigureAwait(false);
            var maps = await ReadGraphAffordanceMapsAsync(terminal.Model, root, graph.Contexts,
                readBudget, cancellationToken).ConfigureAwait(false);
            if (!maps.TryGetValue(layer.Category, out var map)) { return null; }
            foreach (var field in map.Value.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ProjectionPointer(map.Name, field.Name, readBudget, cancellationToken) == terminal.DefinitionPointer)
                {
                    return layer with { Model = terminal.Model, DefinitionPointer = terminal.DefinitionPointer, Value = terminal.Value };
                }
            }
            return null;
        }

        async ValueTask CompareRepeatedVariableDeclarationsAsync(Dictionary<string, CapturedSchemaShape?> variables,
            Dictionary<string, List<CapturedSchemaLocation?>> locationsByName)
        {
            foreach (var (name, locations) in locationsByName)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork(1L + name.Length + locations.Count);
                if (locations.Count < 2) { continue; }
                var comparable = new List<CapturedSchemaLocation>(locations.Count);
                string? mapPointer = null;
                foreach (var location in locations)
                {
                    if (location is not { } entry ||
                        HasOverlappingOrdinaryReference(entry.Model, entry.DefinitionPointer, includeDescendants: true))
                    {
                        break;
                    }
                    readBudget.ChargeWork(1L + entry.DefinitionPointer.Length);
                    var authoredMap = entry.DefinitionPointer[..entry.DefinitionPointer.LastIndexOf('/')];
                    if (mapPointer is not null && mapPointer != authoredMap) { break; }
                    mapPointer = authoredMap;
                    comparable.Add(entry);
                }
                if (comparable.Count == locations.Count)
                {
                    var merged = await ReadBoundedOverrideShapeAsync(comparable, uriVariable: true).ConfigureAwait(false);
                    variables[name] = merged?.Schema;
                }
            }
        }

        async ValueTask<(CapturedSchemaShape Schema, Dictionary<string, CapturedSchemaShape?>? LocalVariables,
            PropertyAccess? Access, HashSet<string>? Operations, HashSet<string>? SemanticTypes)?>
            ReadBoundedOverrideShapeAsync(IReadOnlyList<CapturedSchemaLocation> definitions, bool uriVariable = false)
        {
            var baseLocation = definitions[0];
            var types = await ReadTypesAsync(baseLocation).ConfigureAwait(false);
            if (uriVariable && HasCustomSchemaTypes(types)) { return null; }
            var preservesTypes = !uriVariable;
            var baseMembers = await ReadSchemaMembersAsync(baseLocation, graph.Contexts, readBudget, cancellationToken)
                .ConfigureAwait(false);
            Dictionary<string, CapturedSchemaShape?>? localVariables = uriVariable ? null : new(StringComparer.Ordinal);
            Dictionary<string, List<CapturedSchemaLocation?>> localLocations = new(StringComparer.Ordinal);
            Dictionary<string, bool>? localMemberKinds = uriVariable ? null : new(StringComparer.Ordinal);
            if (!await CollectLocalVariablesAsync(baseLocation, baseMembers).ConfigureAwait(false)) { return null; }
            var baseline = ReadBoundedPropertySchema(baseLocation, types, baseMembers, readBudget, cancellationToken, out var baseItems);
            if (baseline is null && !uriVariable && types.Contains(ProjectionSchemaVocabulary + "ObjectSchema"))
            {
                var objectShape = await ReadObjectOverrideAsync().ConfigureAwait(false);
                if (objectShape is null) { return null; }
                await CompleteLocalVariablesAsync().ConfigureAwait(false);
                var objectAccess = ReadPropertyAccess(baseLocation.DefinitionPointer, baseMembers, readBudget, cancellationToken);
                var objectOperations = baseMembers.Any(static entry => entry.Iri == ProjectionFormIri)
                    ? await ReadInheritedFormOperationsAsync(objectAccess).ConfigureAwait(false) : null;
                return (objectShape, localVariables, objectAccess, objectOperations, ReadInheritedSemanticTypes());
            }
            if (baseline is null || !IsScalarPropertyType(baseline.Type) &&
                (uriVariable || baseline.Type != "array")) { return null; }
            var preservesAccess = !uriVariable;
            var preservesForms = !uriVariable && baseMembers.Any(static entry => entry.Iri == ProjectionFormIri);
            var itemOwner = baseLocation;
            var hasItems = baseItems is not null;

            var effective = new Dictionary<string, (JsonProperty Member, string? Iri)>(StringComparer.Ordinal);
            var constraintIris = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in baseMembers)
            {
                readBudget.ChargeWork(1L + member.Member.Name.Length);
                effective.Add(member.Member.Name, member);
                if (member.Iri is { } iri && IsOverrideConstraint(iri))
                {
                    readBudget.ChargeWork(1L + iri.Length);
                    constraintIris.Add(iri);
                }
            }
            for (var index = 1; index < definitions.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.ChargeWork();
                var location = definitions[index];
                if (location.Value.TryGetProperty("type", out var type) &&
                    (type.ValueKind != JsonValueKind.String || !type.ValueEquals(baseline.Type))) { return null; }
                var declaredTypes = await ReadTypesAsync(location).ConfigureAwait(false);
                if (uriVariable && HasCustomSchemaTypes(declaredTypes)) { return null; }
                if (declaredTypes.Any(iri => CapturedDataSchemaType(iri) is { } value && value != baseline.Type)) { return null; }
                CheckTypeReplacement(location, declaredTypes);
                var members = await ReadSchemaMembersAsync(location, graph.Contexts, readBudget, cancellationToken)
                    .ConfigureAwait(false);
                if (!await CollectLocalVariablesAsync(location, members).ConfigureAwait(false)) { return null; }
                foreach (var (member, iri) in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length + (iri?.Length ?? 0));
                    if (baseline.Type == "array" && iri == ProjectionSchemaVocabulary + "items")
                    {
                        if (hasItems || member.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) ||
                            !effective.TryAdd(member.Name, (member, iri))) { return null; }
                        hasItems = true;
                        itemOwner = location;
                        continue;
                    }
                    if (iri is not null && WotJsonLdBaseResolver.IsWotPresentationAnnotation(iri))
                    {
                        if (effective.TryGetValue(member.Name, out var shadowed))
                        {
                            if (shadowed.Iri != iri &&
                                (baseline.Type == "array" || shadowed.Iri is { } inheritedIri && IsOverrideConstraint(inheritedIri)))
                            {
                                return null;
                            }
                            if (shadowed.Iri is PropertyReadOnly or PropertyWriteOnly or PropertyObservable) { preservesAccess = false; }
                            if (shadowed.Iri == ProjectionFormIri) { preservesForms = false; }
                        }
                        continue;
                    }
                    if (iri is null || !IsOverrideConstraint(iri) ||
                        member.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Null)
                    {
                        return null;
                    }
                    if (effective.TryGetValue(member.Name, out var former))
                    {
                        if (former.Iri != iri) { return null; }
                    }
                    else if (!constraintIris.Add(iri)) { return null; }
                    effective[member.Name] = (member, iri);
                }
            }
            var effectiveMembers = effective.Values.ToList();
            var schema = ReadBoundedPropertySchema(baseLocation, types, effectiveMembers, readBudget, cancellationToken, out var items);
            if (schema is null) { return null; }
            var (itemShape, tuple) = items is { } declaration
                ? await ReadArrayItemShapesAsync(itemOwner, declaration, graph.Contexts, readBudget, 1, cancellationToken)
                    .ConfigureAwait(false) : default;
            readBudget.ChargeObject();
            var shape = new CapturedSchemaShape(schema, null, itemShape,
                SemanticTypes: uriVariable ? new(StringComparer.Ordinal) : null, TupleItems: tuple);
            var access = preservesAccess
                ? (PropertyAccess?)ReadPropertyAccess(baseLocation.DefinitionPointer, baseMembers, readBudget, cancellationToken)
                : null;
            var operations = preservesForms ? await ReadInheritedFormOperationsAsync(access).ConfigureAwait(false) : null;
            await CompleteLocalVariablesAsync().ConfigureAwait(false);
            return (shape, localVariables, access, operations, ReadInheritedSemanticTypes());

            async ValueTask CompleteLocalVariablesAsync()
            {
                if (localVariables is not null)
                {
                    await CompareRepeatedVariableDeclarationsAsync(localVariables, localLocations).ConfigureAwait(false);
                }
            }

            void CheckTypeReplacement(CapturedSchemaLocation location, HashSet<string> declaredTypes)
            {
                if (!preservesTypes || !location.Value.TryGetProperty("@type", out _)) { return; }
                readBudget.ChargeWork(1L + types.Count + declaredTypes.Count);
                preservesTypes = types.SetEquals(declaredTypes);
            }

            HashSet<string>? ReadInheritedSemanticTypes() =>
                preservesTypes ? KeepSchemaSemanticTypes(types, readBudget) : null;

            async ValueTask<HashSet<string>?> ReadInheritedFormOperationsAsync(PropertyAccess? propertyAccess)
            {
                var (_, declaredOperations, hasDefaultOperation) = await baseLocation.Model.Inventory.Readers.ReadFormShape(
                    baseLocation.Model.Document.Document, baseLocation.DefinitionPointer, baseLocation.Model.DocumentUri,
                    graph.Contexts, readBudget, cancellationToken)
                    .ConfigureAwait(false);
                return hasDefaultOperation
                    ? propertyAccess is { } known && declaredOperations is not null
                        ? ApplyDefaultFormOperations("properties", known, declaredOperations) : null
                    : declaredOperations;
            }

            bool IsOverrideConstraint(string iri) => baseline.Type == "array"
                ? iri is ProjectionSchemaVocabulary + "minItems" or ProjectionSchemaVocabulary + "maxItems"
                : IsScalarConstraintIri(iri);

            async ValueTask<CapturedSchemaShape?> ReadObjectOverrideAsync()
            {
                const string propertiesIri = ProjectionSchemaVocabulary + "properties";
                const string requiredIri = ProjectionSchemaVocabulary + "required";
                var fields = await ReadObjectMembersAsync(baseLocation, baseMembers, graph.Contexts, readBudget, 1,
                    cancellationToken).ConfigureAwait(false);
                if (fields is null) { return null; }
                var meanings = new Dictionary<string, string?>(StringComparer.Ordinal);
                var terms = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (member, iri) in baseMembers)
                {
                    readBudget.ChargeWork(1L + member.Name.Length);
                    meanings.Add(member.Name, iri);
                    if (iri is propertiesIri or requiredIri) { terms.Add(iri, member.Name); }
                }
                var required = fields.Required;
                for (var index = 1; index < definitions.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var location = definitions[index];
                    if (location.Value.TryGetProperty("type", out var type) &&
                        (type.ValueKind != JsonValueKind.String || !type.ValueEquals("object"))) { return null; }
                    var declaredTypes = await ReadTypesAsync(location).ConfigureAwait(false);
                    if (declaredTypes.Any(iri => CapturedDataSchemaType(iri) is { } kind && kind != "object")) { return null; }
                    CheckTypeReplacement(location, declaredTypes);
                    var members = await ReadSchemaMembersAsync(location, graph.Contexts, readBudget, cancellationToken)
                        .ConfigureAwait(false);
                    if (!await CollectLocalVariablesAsync(location, members).ConfigureAwait(false)) { return null; }
                    var declaresRequired = false;
                    foreach (var (member, iri) in members)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + member.Name.Length + (iri?.Length ?? 0));
                        if (iri is null || (iri is not (propertiesIri or requiredIri) &&
                            !WotJsonLdBaseResolver.IsWotPresentationAnnotation(iri)) ||
                            meanings.TryGetValue(member.Name, out var prior) && prior != iri)
                        {
                            return null;
                        }
                        if (iri is propertiesIri or requiredIri &&
                            !terms.TryAdd(iri, member.Name) && terms[iri] != member.Name) { return null; }
                        meanings[member.Name] = iri;
                        declaresRequired |= iri == requiredIri;
                    }
                    var overlay = await ReadObjectMembersAsync(location, members, graph.Contexts, readBudget, 1,
                        cancellationToken).ConfigureAwait(false);
                    if (overlay is null) { return null; }
                    foreach (var (name, value) in overlay.Declared)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        readBudget.ChargeWork(1L + name.Length);
                        if (!fields.Declared.TryAdd(name, value)) { return null; }
                    }
                    if (declaresRequired)
                    {
                        readBudget.ChargeWork(1L + required.Count);
                        if (!required.IsSubsetOf(overlay.Required)) { return null; }
                        required = overlay.Required;
                    }
                }
                readBudget.ChargeObject();
                return new(null, new(fields.Declared, required), null);
            }

            async ValueTask<bool> CollectLocalVariablesAsync(CapturedSchemaLocation location,
                List<(JsonProperty Member, string? Iri)> members)
            {
                if (localMemberKinds is null) { return true; }
                var hasVariables = false;
                foreach (var (member, iri) in members)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + member.Name.Length);
                    var isVariableMap = iri == ProjectionUriVariablesIri;
                    if (!localMemberKinds.TryAdd(member.Name, isVariableMap) &&
                        localMemberKinds[member.Name] != isVariableMap) { return false; }
                    hasVariables |= isVariableMap;
                }
                if (localVariables is not null && hasVariables)
                {
                    var declared = new Dictionary<string, CapturedSchemaShape?>(StringComparer.Ordinal);
                    if (!await ReadSchemaMapAsync(location.Model, location.DefinitionPointer, members, declared, "uriVariables",
                        ReadComparableSchemaShapeAsync, readBudget, cancellationToken, RecordLocalLocation).ConfigureAwait(false))
                    {
                        localVariables = null;
                    }
                    else
                    {
                        foreach (var (name, value) in declared)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            readBudget.ChargeWork(1L + name.Length);
                            if (!localVariables.TryAdd(name, value)) { localVariables[name] = null; }
                        }
                    }
                }
                if (hasVariables) { members.RemoveAll(static entry => entry.Iri == ProjectionUriVariablesIri); }
                return true;
            }

            void RecordLocalLocation(string name, CapturedSchemaLocation? location)
            {
                if (!localLocations.TryGetValue(name, out var locations)) { localLocations.Add(name, locations = []); }
                locations.Add(location);
            }

            bool HasCustomSchemaTypes(HashSet<string> expandedTypes)
            {
                readBudget.ChargeWork(expandedTypes.Count);
                return expandedTypes.Any(static type => CapturedDataSchemaType(type) is null &&
                    type != ProjectionSchemaVocabulary + "DataSchema");
            }

            ValueTask<HashSet<string>> ReadTypesAsync(CapturedSchemaLocation location) =>
                location.Model.Inventory.Readers.ReadTypes(location.Model.Document.Document,
                    location.DefinitionPointer, location.Model.DocumentUri, graph.Contexts, readBudget, cancellationToken);
        }

        ValueTask<CapturedSchemaShape?> ReadComparableSchemaShapeAsync(CapturedSchemaLocation location) =>
            HasOverlappingOrdinaryReference(location.Model, location.DefinitionPointer, includeDescendants: true)
                ? ReadImportedSchemaShapeAsync(location, includeSemanticTypes: true)
                : ReadNestedSchemaAtPathAsync(location.Model, location.Value, location.DefinitionPointer,
                    graph.Contexts, readBudget, 1, cancellationToken);

        async ValueTask<(CapturedSchemaLocation Terminal, List<(JsonProperty Member, string Iri)> Patches)?>
            ResolveSchemaImportAsync(CapturedSchemaLocation location, bool allowPatches)
        {
            var visited = new HashSet<(WotCapturedDependencyNode Node, string Pointer)>(new GraphObjectIdentityComparer());
            var patches = new List<(JsonProperty Member, string Iri)>();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                readBudget.CheckHops(visited.Count);
                readBudget.CheckDepth(visited.Count);
                readBudget.ChargeWork(1L + location.DefinitionPointer.Length);
                if (!visited.Add((location.Model, location.DefinitionPointer)))
                {
                    throw FederationJson.Invalid("A captured compatibility import contains a cycle.");
                }
                WotAuthoredReferenceOccurrence? import = null;
                foreach (var reference in location.Model.Inventory.OrdinaryReferences)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + reference.SourcePointer.Length + location.DefinitionPointer.Length);
                    if (!PointerContains(reference.SourcePointer, location.DefinitionPointer) &&
                        !PointerContains(location.DefinitionPointer, reference.SourcePointer)) { continue; }
                    if (import is not null || reference.SourcePointer != location.DefinitionPointer ||
                        reference.Operator != "tm:ref" || reference.Target.Fragment is null)
                    {
                        return null;
                    }
                    import = reference;
                }
                if (import is null) { break; }
                readBudget.ChargeWork(location.Model.Inventory.ProjectionSelectors.Count);
                if (location.Model.Inventory.ProjectionSelectors.Any(selector => ReferenceEquals(selector.Reference, import)))
                {
                    return null;
                }
                foreach (var member in location.Value.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readBudget.ChargeWork(1L + location.DefinitionPointer.Length + member.Name.Length);
                    if (member.Name == import.PropertyName ||
                        location.Model.Inventory.FloorMembers.Contains((location.DefinitionPointer, member.Name))) { continue; }
                    if (!allowPatches || member.Name.StartsWith('@') || member.Name == "type") { return null; }
                    var meaning = await ReadGraphMemberMeaningAsync(location.Model, location.DefinitionPointer,
                        member.Name, graph.Contexts, readBudget, cancellationToken).ConfigureAwait(false);
                    if (meaning is null || !IsScalarConstraintIri(meaning) || member.Value.ValueKind == JsonValueKind.Object)
                    {
                        return null;
                    }
                    patches.Add((member, meaning));
                }
                readBudget.CheckHops(visited.Count);
                readBudget.CheckDepth(visited.Count);
                var (target, fragment) = FindGraphReference(graph, location.Model, location.DefinitionPointer,
                    import.PropertyName, "tm:ref", readBudget, cancellationToken);
                CheckDependencyPolicy(target);
                var definition = await SelectFragmentAsync(target.Document, fragment, readBudget, cancellationToken).ConfigureAwait(false);
                if (definition.Value.ValueKind != JsonValueKind.Object) { return null; }
                location = new(target, DecodeFragment(fragment, readBudget, cancellationToken), definition.Value);
            }
            return (location, patches);
        }

        async ValueTask<CapturedSchemaShape?> ReadImportedSchemaShapeAsync(CapturedSchemaLocation source, bool includeSemanticTypes)
        {
            return await ResolveSchemaImportAsync(source, allowPatches: true).ConfigureAwait(false) is { } import
                ? await ReadResolvedImportedSchemaShapeAsync(import.Terminal, import.Patches, includeSemanticTypes)
                    .ConfigureAwait(false) : null;
        }

        async ValueTask<CapturedSchemaShape?> ReadResolvedImportedSchemaShapeAsync(CapturedSchemaLocation location,
            List<(JsonProperty Member, string Iri)> patches, bool includeSemanticTypes)
        {
            if (includeSemanticTypes && patches.Count == 0)
            {
                return await ReadNestedSchemaAtPathAsync(location.Model, location.Value, location.DefinitionPointer,
                    graph.Contexts, readBudget, 1, cancellationToken).ConfigureAwait(false);
            }
            var types = await location.Model.Inventory.Readers.ReadTypes(location.Model.Document.Document,
                location.DefinitionPointer, location.Model.DocumentUri, graph.Contexts, readBudget, cancellationToken)
                .ConfigureAwait(false);
            var members = await ReadSchemaMembersAsync(location, graph.Contexts, readBudget, cancellationToken).ConfigureAwait(false);
            if (patches.Count == 0)
            {
                return await ReadSchemaShapeAsync(location, types, members, graph.Contexts, readBudget, 1, cancellationToken)
                    .ConfigureAwait(false);
            }
            var terminal = new Dictionary<string, (JsonProperty Member, string? Iri)>(StringComparer.Ordinal);
            foreach (var member in members)
            {
                readBudget.ChargeWork(1L + member.Member.Name.Length);
                terminal.Add(member.Member.Name, member);
            }
            var effective = new Dictionary<string, (JsonProperty Member, string? Iri)>(terminal, StringComparer.Ordinal);
            // JSON Merge Patch applies by authored member name, from the terminal definition back to the importing site.
            for (var index = patches.Count - 1; index >= 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (member, iri) = patches[index];
                readBudget.ChargeWork(1L + member.Name.Length + iri.Length);
                if (!terminal.TryGetValue(member.Name, out var original) || original.Iri != iri) { return null; }
                if (member.Value.ValueKind == JsonValueKind.Null) { effective.Remove(member.Name); }
                else { effective[member.Name] = (member, iri); }
            }
            var schema = ReadBoundedPropertySchema(location, types, effective.Values.ToList(), readBudget, cancellationToken, out _);
            if (schema is null || !IsScalarPropertyType(schema.Type)) { return null; }
            readBudget.ChargeObject();
            return new(schema, null, null, includeSemanticTypes ? KeepSchemaSemanticTypes(types, readBudget) : null);
        }

        bool HasOverlappingOrdinaryReference(WotCapturedDependencyNode owner, string pointer, bool includeDescendants)
        {
            foreach (var reference in owner.Inventory.OrdinaryReferences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = reference.SourcePointer;
                readBudget.ChargeWork(1L + source.Length + pointer.Length);
                if (PointerContains(pointer, source) || includeDescendants && PointerContains(source, pointer))
                {
                    return true;
                }
            }
            return false;

        }

    }

    private static bool PointerContains(string child, string parent) =>
        child.StartsWith(parent, StringComparison.Ordinal) &&
        (child.Length == parent.Length || child[parent.Length] == '/');

    private const string NamedDataSchemaMapIri = "https://www.w3.org/2019/wot/td#schemaDefinitions";
    private const string PropertyReadOnly = ProjectionSchemaVocabulary + "readOnly";
    private const string PropertyWriteOnly = ProjectionSchemaVocabulary + "writeOnly";
    private const string PropertyObservable = "https://www.w3.org/2019/wot/td#isObservable";

    private static bool IsNonValueSchemaMember(string iri) =>
        iri is PropertyReadOnly or PropertyWriteOnly or PropertyObservable or ProjectionFormIri or ProjectionSecurityIri or
            ProjectionSchemaVocabulary + "default" ||
        WotJsonLdBaseResolver.IsWotPresentationAnnotation(iri);

    private static bool IsScalarConstraintIri(string? iri) => iri is
        ProjectionSchemaVocabulary + "minimum" or ProjectionSchemaVocabulary + "maximum" or
        ProjectionSchemaVocabulary + "exclusiveMinimum" or ProjectionSchemaVocabulary + "exclusiveMaximum" or
        ProjectionSchemaVocabulary + "multipleOf" or ProjectionSchemaVocabulary + "minLength" or
        ProjectionSchemaVocabulary + "maxLength" or ProjectionSchemaVocabulary + "enum" or ProjectionSchemaVocabulary + "const";

    private static HashSet<string>? ApplyDefaultFormOperations(string category, PropertyAccess access, HashSet<string> operations)
    {
        const string td = "https://www.w3.org/2019/wot/td#";
        switch (category)
        {
            case "properties" when !access.ReadOnly || !access.WriteOnly:
                if (!access.WriteOnly) { operations.Add(td + "readProperty"); }
                if (!access.ReadOnly) { operations.Add(td + "writeProperty"); }
                break;
            case "actions":
                operations.Add(td + "invokeAction");
                break;
            case "events":
                operations.Add(td + "subscribeEvent");
                operations.Add(td + "unsubscribeEvent");
                break;
            default:
                return null;
        }
        return operations;
    }

    private static PropertyAccess ReadPropertyAccess(string pointer,
        List<(JsonProperty Member, string? Iri)> members, FederationReadBudget budget, CancellationToken token)
    {
        var access = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (member, iri) in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (iri is not (PropertyReadOnly or PropertyWriteOnly or PropertyObservable)) { continue; }
            if (member.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !access.TryAdd(iri, member.Value.GetBoolean()))
            {
                throw FederationJson.Invalid($"The Thing Model property at '{pointer}' requires a single boolean for '{member.Name}'.");
            }
        }
        return new(access.GetValueOrDefault(PropertyReadOnly), access.GetValueOrDefault(PropertyWriteOnly),
            access.GetValueOrDefault(PropertyObservable));
    }

    private static ValueTask<string?> ReadGraphMemberMeaningAsync(WotCapturedDependencyNode model,
        string pointer, string name, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token) =>
        model.Inventory.Readers.ReadMember(model.Document.Document, pointer, name, model.DocumentUri, contexts, budget, token);

    private static async ValueTask<List<(JsonProperty Member, string? Iri)>> ReadSchemaMembersAsync(
        CapturedSchemaLocation layer, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token)
    {
        var members = new List<(JsonProperty Member, string? Iri)>();
        Dictionary<(string Pointer, string Name), string>? meanings = null;
        foreach (var member in layer.Value.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + member.Name.Length);
            if (member.Name is "type" or "@type" or "@context") { continue; }
            string? iri;
            if (layer.Model.Inventory.Readers.IndexMembers is { } index)
            {
                meanings ??= index(layer.Model.Document.Document, layer.Model.DocumentUri, contexts, budget, token);
                budget.ChargeWork(1L + layer.DefinitionPointer.Length + member.Name.Length);
                iri = meanings.GetValueOrDefault((layer.DefinitionPointer, member.Name));
            }
            else
            {
                iri = await ReadGraphMemberMeaningAsync(layer.Model, layer.DefinitionPointer, member.Name, contexts, budget, token)
                    .ConfigureAwait(false);
            }
            members.Add((member, iri));
        }
        return members;
    }

    private static async ValueTask<List<(JsonProperty Member, string? Iri)>?> ReadRootSchemaMembersAsync(
        WotCapturedDependencyNode node,
        IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, CancellationToken token)
    {
        foreach (var reference in node.Inventory.OrdinaryReferences)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (reference.SourcePointer.Length == 0) { return null; }
        }
        var root = await ParseAcquiredDocumentAsync(node.Document, budget, token).ConfigureAwait(false);
        return await ReadSchemaMembersAsync(new(node, "", root), contexts, budget, token).ConfigureAwait(false);
    }

    private static async ValueTask<bool> ReadSchemaMapAsync(
        WotCapturedDependencyNode node, string ownerPointer, List<(JsonProperty Member, string? Iri)> members,
        Dictionary<string, CapturedSchemaShape?> schemas, string mapName,
        Func<CapturedSchemaLocation, ValueTask<CapturedSchemaShape?>> readShape,
        FederationReadBudget budget, CancellationToken token, Action<string, CapturedSchemaLocation?>? recordLocation = null)
    {
        var uriVariables = mapName == "uriVariables";
        var mapIri = uriVariables ? ProjectionUriVariablesIri : NamedDataSchemaMapIri;
        var found = false;
        foreach (var (member, iri) in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (iri != mapIri) { continue; }
            if (found || member.Value.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid(uriVariables
                    ? $"A Thing Model must declare its URI variables at '{ownerPointer}' in one object map."
                    : "A Thing Model must declare its named DataSchemas in one object map.");
            }
            found = true;
            var mapPath = WotJsonLdBaseResolver.AppendPointer(ownerPointer, member.Name, budget, token);
            foreach (var reference in node.Inventory.OrdinaryReferences)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + mapPath.Length + reference.SourcePointer.Length);
                if (PointerContains(mapPath, reference.SourcePointer)) { return false; }
            }
            foreach (var schema in member.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + schema.Name.Length);
                if (!schemas.TryAdd(schema.Name, null))
                {
                    throw FederationJson.Invalid(uriVariables
                        ? $"A Thing Model repeats URI variable '{schema.Name}' at '{ownerPointer}'."
                        : $"A Thing Model cannot replace named DataSchema '{schema.Name}' along its captured extension chain.");
                }
                if (schema.Value.ValueKind == JsonValueKind.Object)
                {
                    var path = WotJsonLdBaseResolver.AppendPointer(mapPath, schema.Name, budget, token);
                    var location = new CapturedSchemaLocation(node, path, schema.Value);
                    recordLocation?.Invoke(schema.Name, location);
                    schemas[schema.Name] = await readShape(location).ConfigureAwait(false);
                }
                else { recordLocation?.Invoke(schema.Name, null); }
            }
        }
        return true;
    }

    private static async ValueTask<Dictionary<string, CapturedSchemaShape?>?> ReadAffordancePayloadsAsync(
        WotCapturedThingModelAffordance layer, List<(JsonProperty Member, string? Iri)> members,
        Func<CapturedSchemaLocation, ValueTask<CapturedSchemaShape?>> readShape,
        FederationReadBudget budget, CancellationToken token)
    {
        const string td = "https://www.w3.org/2019/wot/td#";
        Dictionary<string, CapturedSchemaShape?>? payloads = null;
        foreach (var (member, iri) in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + (iri?.Length ?? 0));
            var slot = (layer.Category, iri) switch
            {
                ("actions", td + "hasInputSchema") => "input",
                ("actions", td + "hasOutputSchema") => "output",
                ("events", td + "hasSubscriptionSchema") => "subscription",
                ("events", td + "hasNotificationSchema") => "data",
                ("events", td + "hasNotificationResponseSchema") => "dataResponse",
                ("events", td + "hasCancellationSchema") => "cancellation",
                _ => null
            };
            if (slot is null) { continue; }
            payloads ??= new(StringComparer.Ordinal);
            if (!payloads.TryAdd(slot, null))
            {
                throw FederationJson.Invalid($"The Thing Model affordance at '{layer.DefinitionPointer}' repeats the '{slot}' DataSchema.");
            }
            if (member.Value.ValueKind == JsonValueKind.Object)
            {
                var path = WotJsonLdBaseResolver.AppendPointer(layer.DefinitionPointer, member.Name, budget, token);
                payloads[slot] = await readShape(new(layer.Model, path, member.Value)).ConfigureAwait(false);
            }
        }
        return payloads;
    }

    private static async ValueTask<CapturedSchemaShape?> ReadSchemaShapeAsync(CapturedSchemaLocation layer,
        HashSet<string> types, List<(JsonProperty Member, string? Iri)> members,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.CheckDepth(depth);
        if (!layer.Value.EnumerateObject().MoveNext())
        {
            budget.ChargeObject();
            return new(null, null, null, IsUnrestricted: true);
        }
        budget.ChargeWork();
        if (await ReadSchemaAlternativesAsync(layer, types, members, contexts, budget, depth, token)
            .ConfigureAwait(false) is { } alternatives)
        {
            return alternatives;
        }
        var bounded = ReadBoundedPropertySchema(layer, types, members, budget, token, out var item);
        var fields = types.Contains(ProjectionSchemaVocabulary + "ObjectSchema")
            ? await ReadObjectMembersAsync(layer, members, contexts, budget, depth, token).ConfigureAwait(false)
            : null;
        if (bounded is null && fields is null)
        {
            if (layer.Value.TryGetProperty("type", out _)) { return null; }
            foreach (var type in types)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + type.Length);
                if (type != ProjectionSchemaVocabulary + "DataSchema") { return null; }
            }
            foreach (var (_, iri) in members)
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork(1L + (iri?.Length ?? 0));
                if (iri is null || !IsNonValueSchemaMember(iri)) { return null; }
            }
            budget.ChargeObject();
            return new(null, null, null, IsUnrestricted: true);
        }
        var (itemShape, tuple) = bounded is not null && item is { } declaration
            ? await ReadArrayItemShapesAsync(layer, declaration, contexts, budget, depth, token).ConfigureAwait(false)
            : default;
        budget.ChargeObject();
        return new(bounded, fields, itemShape, TupleItems: tuple);
    }

    private static async ValueTask<(CapturedSchemaShape? Item, List<CapturedSchemaShape?>? Tuple)> ReadArrayItemShapesAsync(
        CapturedSchemaLocation layer, JsonProperty declaration, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, int depth, CancellationToken token)
    {
        if (declaration.Value.ValueKind == JsonValueKind.Object)
        {
            var item = await ReadNestedSchemaShapeAsync(layer.Model, declaration, layer.DefinitionPointer, contexts,
                budget, depth + 1, token).ConfigureAwait(false);
            return (item, null);
        }
        var tuple = new List<CapturedSchemaShape?>();
        var mapPath = WotJsonLdBaseResolver.AppendPointer(layer.DefinitionPointer, declaration.Name, budget, token);
        foreach (var element in declaration.Value.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires a DataSchema object at each tuple position.");
            }
            var index = tuple.Count.ToString(CultureInfo.InvariantCulture);
            var path = WotJsonLdBaseResolver.AppendPointer(mapPath, index, budget, token);
            tuple.Add(await ReadNestedSchemaAtPathAsync(layer.Model, element, path, contexts, budget, depth + 1, token)
                .ConfigureAwait(false));
        }
        return (null, tuple);
    }

    private static async ValueTask<CapturedSchemaShape?> ReadSchemaAlternativesAsync(
        CapturedSchemaLocation layer, HashSet<string> types, List<(JsonProperty Member, string? Iri)> members,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, int depth, CancellationToken token)
    {
        JsonProperty? oneOf = null;
        foreach (var (member, iri) in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (iri is not null && IsNonValueSchemaMember(iri)) { continue; }
            if (iri != ProjectionSchemaOneOf || oneOf is not null) { return null; }
            oneOf = member;
        }
        if (oneOf is not { Value.ValueKind: JsonValueKind.Array } declaration || declaration.Value.GetArrayLength() == 0 ||
            layer.Value.TryGetProperty("type", out _))
        {
            return null;
        }
        foreach (var type in types)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + type.Length);
            if (CapturedDataSchemaType(type) is not null) { return null; }
        }
        budget.ChargeObject();
        var alternatives = new Dictionary<string, CapturedSchemaShape>(StringComparer.Ordinal);
        var finiteBranches = new List<CapturedPropertySchema>();
        var disjoint = true;
        var finite = true;
        var index = 0;
        var arrayPath = WotJsonLdBaseResolver.AppendPointer(layer.DefinitionPointer, declaration.Name, budget, token);
        foreach (var element in declaration.Value.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (element.ValueKind != JsonValueKind.Object) { return null; }
            var path = WotJsonLdBaseResolver.AppendPointer(arrayPath, index.ToString(CultureInfo.InvariantCulture), budget, token);
            index++;
            var alternative = await ReadNestedSchemaAtPathAsync(layer.Model, element, path, contexts, budget, depth + 1, token)
                .ConfigureAwait(false);
            if (alternative is null) { return null; }
            var family = CapturedSchemaFamily(alternative);
            disjoint &= family is not null && alternatives.TryAdd(family, alternative);
            if (finite && alternative.Bounded is { Allowed: not null } bounded &&
                alternative.SemanticTypes is { Count: 0 })
            {
                finiteBranches.Add(bounded);
            }
            else
            {
                finite = false;
            }
            if (!disjoint && !finite) { return null; }
        }
        budget.ChargeObject();
        return disjoint ? new(null, null, null, Alternatives: alternatives) :
            new(new("any", null, null, null, ReadExactlyOneScalarValues(finiteBranches, budget, token)), null, null);
    }

    private static JsonElement[] ReadExactlyOneScalarValues(List<CapturedPropertySchema> branches,
        FederationReadBudget budget, CancellationToken token)
    {
        var values = new List<(JsonElement Value, int FirstBranch, bool Shared)>();
        for (var branchIndex = 0; branchIndex < branches.Count; branchIndex++)
        {
            var branch = branches[branchIndex];
            foreach (var value in branch.Allowed!)
            {
                if (!AcceptsScalarTypeAndConstraints(branch, value, budget, token)) { continue; }
                var match = 0;
                var length = value.GetRawText().Length;
                for (; match < values.Count; match++)
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + length + values[match].Value.GetRawText().Length);
                    if (ScalarValues.Equal(value, values[match].Value)) { break; }
                }
                if (match == values.Count) { values.Add((value, branchIndex, false)); }
                else if (values[match].FirstBranch != branchIndex)
                {
                    values[match] = (values[match].Value, values[match].FirstBranch, true);
                }
            }
        }
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(values.Count);
        return values.Where(static item => !item.Shared).Select(static item => item.Value).ToArray();
    }

    private static string? CapturedSchemaFamily(CapturedSchemaShape shape) =>
        shape.Members is not null ? "object" : shape.Bounded?.Type switch
        {
            "integer" or "number" => "numeric",
            "any" => null,
            var type => type
        };

    private static async ValueTask<ObjectMembers?> ReadObjectMembersAsync(CapturedSchemaLocation layer,
        List<(JsonProperty Member, string? Iri)> members, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        FederationReadBudget budget, int depth, CancellationToken token)
    {
        var declared = new Dictionary<string, CapturedSchemaShape?>(StringComparer.Ordinal);
        var required = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (member, iri) in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (iri is null) { return null; }
            if (IsNonValueSchemaMember(iri)) { continue; }
            if (iri is not (ProjectionSchemaVocabulary + "properties" or ProjectionSchemaVocabulary + "required"))
            {
                return null;
            }
            budget.ChargeWork(1L + iri.Length);
            if (!seen.Add(iri))
            {
                throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' repeats an object membership declaration.");
            }
            if (iri == ProjectionSchemaVocabulary + "properties")
            {
                if (member.Value.ValueKind != JsonValueKind.Object)
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires an object member map.");
                }
                var mapPath = WotJsonLdBaseResolver.AppendPointer(layer.DefinitionPointer, member.Name, budget, token);
                foreach (var field in member.Value.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + field.Name.Length);
                    if (field.Value.ValueKind != JsonValueKind.Object || !declared.TryAdd(field.Name, null))
                    {
                        throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires distinct object member schemas.");
                    }
                    declared[field.Name] = await ReadNestedSchemaShapeAsync(layer.Model, field, mapPath, contexts, budget,
                        depth + 1, token).ConfigureAwait(false);
                }
            }
            else
            {
                if (member.Value.ValueKind != JsonValueKind.Array)
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires an array of mandatory names.");
                }
                foreach (var field in member.Value.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(1L + field.GetRawText().Length);
                    if (field.ValueKind != JsonValueKind.String || !required.Add(field.GetString()!))
                    {
                        throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires distinct mandatory names.");
                    }
                }
            }
        }
        return new(declared, required);
    }

    private static async ValueTask<CapturedSchemaShape?> ReadNestedSchemaShapeAsync(
        WotCapturedDependencyNode owner, JsonProperty member, string parentPath,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, int depth, CancellationToken token)
    {
        var path = WotJsonLdBaseResolver.AppendPointer(parentPath, member.Name, budget, token);
        return await ReadNestedSchemaAtPathAsync(owner, member.Value, path, contexts, budget, depth, token).ConfigureAwait(false);
    }

    private static async ValueTask<CapturedSchemaShape?> ReadNestedSchemaAtPathAsync(
        WotCapturedDependencyNode owner, JsonElement value, string path,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.CheckDepth(depth);
        if (!value.EnumerateObject().MoveNext())
        {
            budget.ChargeObject();
            return new(null, null, null, new(StringComparer.Ordinal), IsUnrestricted: true);
        }
        var layer = new CapturedSchemaLocation(owner, path, value);
        var types = await owner.Inventory.Readers.ReadTypes(owner.Document.Document,
            path, owner.DocumentUri, contexts, budget, token).ConfigureAwait(false);
        var members = await ReadSchemaMembersAsync(layer, contexts, budget, token).ConfigureAwait(false);
        var shape = await ReadSchemaShapeAsync(layer, types, members, contexts, budget, depth, token).ConfigureAwait(false);
        var semanticTypes = KeepSchemaSemanticTypes(types, budget);
        if (shape is null)
        {
            budget.ChargeObject();
            return new(null, null, null, semanticTypes);
        }
        return shape with { SemanticTypes = semanticTypes };
    }

    private static HashSet<string> KeepSchemaSemanticTypes(HashSet<string> expandedTypes, FederationReadBudget budget)
    {
        budget.ChargeWork(expandedTypes.Count);
        expandedTypes.RemoveWhere(static type => CapturedDataSchemaType(type) is not null ||
            type == ProjectionSchemaVocabulary + "DataSchema");
        return expandedTypes;
    }

    private static CapturedPropertySchema? ReadBoundedPropertySchema(
        CapturedSchemaLocation layer, HashSet<string> types, List<(JsonProperty Member, string? Iri)> members,
        FederationReadBudget budget, CancellationToken token, out JsonProperty? item)
    {
        item = null;
        string? selected = null;
        foreach (var iri in types)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + iri.Length);
            if (CapturedDataSchemaType(iri) is not { } type) { continue; }
            if (selected is not null)
            {
                throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' declares competing data types.");
            }
            selected = type;
        }
        if (selected is null && layer.Value.TryGetProperty("type", out _)) { return null; }
        selected ??= "any";
        if (layer.Value.TryGetProperty("type", out _) &&
            !StringComparer.Ordinal.Equals(FederationJson.String(layer.Value, "type"), selected))
        {
            throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' declares competing data types.");
        }
        if (selected == "object") { return null; }
        NumericEdge? lower = null;
        NumericEdge? upper = null;
        RegistryNumber? multipleOf = null;
        JsonElement enumeration = default;
        JsonElement constant = default;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (member, iri) in members)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (iri is null) { return null; }
            if (IsNonValueSchemaMember(iri)) { continue; }
            if (selected == "array" && iri == ProjectionSchemaVocabulary + "items")
            {
                if (member.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) || !seen.Add(iri)) { return null; }
                item = member;
                continue;
            }
            if (iri is ProjectionSchemaVocabulary + "enum" or ProjectionSchemaVocabulary + "const")
            {
                if (selected == "array") { return null; }
                budget.ChargeWork(1L + iri.Length);
                if (!seen.Add(iri))
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' repeats a scalar constraint.");
                }
                if (iri == ProjectionSchemaVocabulary + "enum") { enumeration = member.Value; }
                else { constant = member.Value; }
                continue;
            }
            if (selected is not ("number" or "integer" or "string" or "array")) { return null; }
            if (selected is ("number" or "integer") && iri == ProjectionSchemaVocabulary + "multipleOf")
            {
                if (!seen.Add(iri))
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' repeats multipleOf.");
                }
                multipleOf = ReadNumber(member.Value);
                if (multipleOf.Significand.Sign <= 0)
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires a positive multipleOf.");
                }
                continue;
            }
            var (lowerSide, upperSide) = selected switch
            {
                "string" => (iri == ProjectionSchemaVocabulary + "minLength", iri == ProjectionSchemaVocabulary + "maxLength"),
                "array" => (iri == ProjectionSchemaVocabulary + "minItems", iri == ProjectionSchemaVocabulary + "maxItems"),
                _ => (iri is ProjectionSchemaVocabulary + "minimum" or ProjectionSchemaVocabulary + "exclusiveMinimum",
                    iri is ProjectionSchemaVocabulary + "maximum" or ProjectionSchemaVocabulary + "exclusiveMaximum")
            };
            if (!lowerSide && !upperSide)
            {
                return null;
            }
            budget.ChargeWork(1L + iri.Length);
            if (!seen.Add(iri))
            {
                throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' repeats a schema bound.");
            }
            var value = ReadNumber(member.Value);
            if (selected is "string" or "array")
            {
                if (!WotDataSchemaConstraints.IsUnsignedInt(value, budget))
                {
                    throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' requires a nonnegative integer length in the 32-bit range.");
                }
                if (lowerSide && value.Significand.IsZero) { continue; }
            }
            var edge = new NumericEdge(value,
                iri is ProjectionSchemaVocabulary + "exclusiveMinimum" or ProjectionSchemaVocabulary + "exclusiveMaximum");
            if (lowerSide)
            {
                if (Tightens(edge, lower, lower: true, budget)) { lower = edge; }
            }
            else if (Tightens(edge, upper, lower: false, budget)) { upper = edge; }
        }
        if (lower is not null && upper is not null)
        {
            var order = lower.Value.CompareNumeric(upper.Value, budget.ChargeWork);
            if (order > 0 || order == 0 && (lower.Exclusive || upper.Exclusive))
            {
                throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' has an empty schema range.");
            }
            if (selected == "integer" &&
                CapturedIntegerBound(lower.Value, lower.Exclusive, true, budget, token) >
                CapturedIntegerBound(upper.Value, upper.Exclusive, false, budget, token))
            {
                throw FederationJson.Invalid($"The Thing Model property at '{layer.DefinitionPointer}' has an empty integer range.");
            }
        }
        if (selected == "any")
        {
            if (enumeration.ValueKind == JsonValueKind.Undefined && constant.ValueKind == JsonValueKind.Undefined ||
                constant.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
            {
                return null;
            }
            if (enumeration.ValueKind == JsonValueKind.Array)
            {
                foreach (var value in enumeration.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (value.ValueKind is JsonValueKind.Array or JsonValueKind.Object) { return null; }
                }
            }
        }
        var allowed = enumeration.ValueKind == JsonValueKind.Undefined && constant.ValueKind == JsonValueKind.Undefined ? null :
            ReadScalarValueSet(enumeration, constant, default, inheritUnmentioned: false,
                mergePatch: false, layer.DefinitionPointer, budget, token).Allowed;
        return new(selected, lower, upper, multipleOf, allowed);

        RegistryNumber ReadNumber(JsonElement value)
        {
            budget.ChargeWork(1L + value.GetRawText().Length);
            try { return RegistryNumber.FromElement(value); }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        }
    }

    private static bool AcceptsScalarTypeAndConstraints(CapturedPropertySchema schema, JsonElement value,
        FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + value.GetRawText().Length);
        if (schema.Type == "any") { return value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array or JsonValueKind.Object); }
        if (schema.Type is "number" or "integer")
        {
            if (value.ValueKind != JsonValueKind.Number) { return false; }
            RegistryNumber number;
            try { number = RegistryNumber.FromElement(value); }
            catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
            return (schema.Type != "integer" || number.IsInteger) &&
                Includes(number, schema.Lower, lower: true) && Includes(number, schema.Upper, lower: false) &&
                (schema.MultipleOf is null || CapturedDecimalIsMultiple(number, schema.MultipleOf, budget, token));
        }
        if (schema.Type == "string")
        {
            if (value.ValueKind != JsonValueKind.String) { return false; }
            if (schema.Lower is null && schema.Upper is null) { return true; }
            var length = 0;
            foreach (var _ in value.GetString()!.EnumerateRunes())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                length++;
            }
            return (schema.Lower is null || length >= schema.Lower.Value.ToBigInteger()) &&
                (schema.Upper is null || length <= schema.Upper.Value.ToBigInteger());
        }
        return schema.Type == "boolean" ? value.ValueKind is JsonValueKind.True or JsonValueKind.False :
            schema.Type == "null" && value.ValueKind == JsonValueKind.Null;

        bool Includes(RegistryNumber number, NumericEdge? bound, bool lower)
        {
            if (bound is null) { return true; }
            var order = number.CompareNumeric(bound.Value, budget.ChargeWork);
            return order == 0 ? !bound.Exclusive : lower ? order > 0 : order < 0;
        }
    }

    private static bool Tightens(NumericEdge? current, NumericEdge? earlier, bool lower, FederationReadBudget budget)
    {
        if (current is null) { return false; }
        if (earlier is null) { return true; }
        var order = current.Value.CompareNumeric(earlier.Value, budget.ChargeWork);
        return order == 0 ? current.Exclusive && !earlier.Exclusive : lower ? order > 0 : order < 0;
    }

    private static bool CapturedDecimalIsMultiple(RegistryNumber candidate, RegistryNumber step,
        FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (candidate.Significand.IsZero || candidate.Equals(step)) { return true; }
        budget.ChargeWork(1L + candidate.RawText.Length + step.RawText.Length +
            Math.Abs((long)candidate.Exponent) + Math.Abs((long)step.Exponent));
        var exponent = candidate.Exponent - step.Exponent;
        if (exponent < 0) { return false; }
        var divisor = step.Significand;
        return candidate.Significand * BigInteger.ModPow(10, exponent, divisor) % divisor == BigInteger.Zero;
    }

    private static (BigInteger Numerator, BigInteger Denominator) CapturedDecimalRatio(RegistryNumber value,
        RegistryNumber step, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.Significand.IsZero) { return (BigInteger.Zero, BigInteger.One); }
        var exponent = value.Exponent - step.Exponent;
        budget.ChargeWork(1L + value.RawText.Length + step.RawText.Length + Math.Abs((long)exponent));
        return exponent >= 0
            ? (value.Significand * BigInteger.Pow(10, exponent), step.Significand)
            : (value.Significand, step.Significand * BigInteger.Pow(10, -exponent));
    }

    private static BigInteger CapturedIntegerPeriod(RegistryNumber step, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + step.RawText.Length + Math.Abs((long)step.Exponent));
        if (step.IsInteger) { return step.ToBigInteger(); }
        // For a reduced step p/q, the allowed integers are multiples of p.
        var numerator = step.Significand;
        var residue = BigInteger.ModPow(10, -step.Exponent, numerator);
        return numerator / BigInteger.GreatestCommonDivisor(numerator, residue);
    }

    private static BigInteger? AlignIntegerBoundToPeriod(BigInteger? bound, BigInteger period, bool lowerSide)
    {
        if (bound is not { } edge) { return null; }
        var remainder = edge % period;
        if (remainder.IsZero) { return edge; }
        var truncated = edge - remainder;
        return lowerSide
            ? (remainder.Sign > 0 ? truncated + period : truncated)
            : (remainder.Sign < 0 ? truncated - period : truncated);
    }

    private static BigInteger CapturedIntegerBound(RegistryNumber value, bool exclusive, bool lower,
        FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.IsInteger)
        {
            budget.ChargeWork(1L + value.Exponent + value.RawText.Length);
            return value.ToBigInteger() + (exclusive ? lower ? 1 : -1 : 0);
        }

        var decimals = -value.Exponent;
        var digits = BigInteger.Abs(value.Significand).ToString(CultureInfo.InvariantCulture).Length;
        budget.ChargeWork(1L + digits);
        var truncated = decimals >= digits ? BigInteger.Zero : value.Significand / BigInteger.Pow(10, decimals);
        // A noninteger bound has the same nearest allowed integer whether inclusive or exclusive.
        return truncated + (lower ? Math.Max(0, value.Significand.Sign) : Math.Min(0, value.Significand.Sign));
    }

    private static string? CapturedDataSchemaType(string iri) => iri switch
    {
        ProjectionSchemaVocabulary + "NumberSchema" => "number",
        ProjectionSchemaVocabulary + "IntegerSchema" => "integer",
        ProjectionSchemaVocabulary + "StringSchema" => "string",
        ProjectionSchemaVocabulary + "BooleanSchema" => "boolean",
        ProjectionSchemaVocabulary + "ObjectSchema" => "object",
        ProjectionSchemaVocabulary + "ArraySchema" => "array",
        ProjectionSchemaVocabulary + "NullSchema" => "null",
        _ => null
    };

    /// <summary>Reads an exact Thing Model Version and its retained Core ancestors, nearest first.</summary>
    /// <remarks>
    /// Uses the Version's <c>ancestorid</c> chain, not the Resource's default Version, SemVer ordering
    /// or Thing Model extension links. Only retained Documents are read. The result is evidence
    /// for a compatibility comparison; it does not establish compatibility.
    /// </remarks>
    public static async ValueTask<IReadOnlyList<(string VersionXid, FederationDocument Document)>>
        ReadCapturedThingModelVersionLineageAsync(CapturedRegistryReadSource registry, string versionXid,
            FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(versionXid);
        cancellationToken.ThrowIfCancellationRequested();
        var readBudget = budget ?? new();
        readBudget.ChargeWork(1L + versionXid.Length);
        var parts = FederationSyntax.Xid(versionXid);
        if (parts.Length != 6 || DocumentTreeFormat.Resource(registry.Model, parts).Singular != "thingmodel")
        {
            throw FederationJson.Invalid("A Thing Model Version lineage requires an exact Thing Model Version XID.");
        }

        var scope = new CapturedFederationReadScope(registry, readBudget, cancellationToken);
        readBudget.ChargeSource();
        registry.CheckRetainedContextPolicy(cancellationToken);
        var prefix = DocumentTreeFormat.XidPath(parts[..4]) + "/versions/";
        var result = new List<(string VersionXid, FederationDocument Document)>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var id = parts[5];
        long resultBytes = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.CheckDepth(result.Count);
            readBudget.CheckHops(result.Count);
            readBudget.CheckRemainingObjects(1);
            readBudget.ChargeWork(1L + prefix.Length + id.Length);
            if (!visited.Add(id))
            {
                throw FederationJson.Invalid("The retained Thing Model Version lineage contains a cycle.");
            }
            var xid = prefix + Uri.EscapeDataString(id);
            registry.CheckRetainedDocumentPolicy(xid, cancellationToken);
            var metadata = registry.GetCapturedVersionMetadata(xid);
            var ancestor = FederationJson.String(metadata, "ancestorid");
            readBudget.ChargeWork(1L + ancestor.Length);
            var read = await scope.ReadAsync(new(FederationOperation.Document, xid)).ConfigureAwait(false);
            var document = read.Document ?? throw FederationJson.Invalid("A retained Thing Model Version has no Document.");
            readBudget.CheckObjectBytes(document.Length);
            readBudget.CheckResultBytes(resultBytes + document.Length);
            readBudget.ReserveObject(document.Length);
            resultBytes += document.Length;
            result.Add((xid, document));

            if (StringComparer.Ordinal.Equals(ancestor, id)) { break; }
            id = ancestor;
        }

        foreach (var (xid, _) in result)
        {
            cancellationToken.ThrowIfCancellationRequested();
            readBudget.ChargeWork(1L + xid.Length);
            registry.CheckRetainedDocumentPolicy(xid, cancellationToken);
        }
        registry.CheckRetainedContextPolicy(cancellationToken);
        scope.Check();
        return result.AsReadOnly();
    }
}
