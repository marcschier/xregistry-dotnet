// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

public static partial class WotJsonLdBaseResolver
{
    private const string CompatibilityLineIri = "http://opcfoundation.org/UA/WoT-Binding/compatibilityLine";
    internal static WotVersionResolutionRequest ReadLocalReferenceRequirements(
        WotResolvedDocument containing, WotAuthoredReferenceOccurrence reference, Uri documentUri,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        CheckLocalOccurrence(reference);
        var meanings = new Dictionary<(string Pointer, string Name), string?>();
        var references = DiscoverRequirementLocations(containing.Document, documentUri, containing.Kind,
            capturedContexts, meanings, [], null, budget, cancellationToken);
        return BuildLocalReferenceRequirements(containing, reference, references,
            key => meanings.GetValueOrDefault(key), budget, cancellationToken);
    }

    internal static WotVersionResolutionRequest ReadExpandedLocalReferenceRequirements(WotCapturedDependencyNode node,
        WotAuthoredReferenceOccurrence reference, FederationReadBudget budget, CancellationToken token)
    {
        CheckLocalOccurrence(reference);
        var meanings = node.Inventory.ExpandedRequirementMeanings ??
            throw FederationJson.Invalid("A captured local request requires replacement occurrence evidence.");
        return BuildLocalReferenceRequirements(node.Document, reference, node.Inventory.OrdinaryReferences,
            key => meanings.GetValueOrDefault(key), budget, token);
    }

    private static WotVersionResolutionRequest BuildLocalReferenceRequirements(WotResolvedDocument containing,
        WotAuthoredReferenceOccurrence reference, IReadOnlyList<WotAuthoredReferenceOccurrence> references,
        Func<(string Pointer, string Name), string?> readMeaning, FederationReadBudget budget, CancellationToken token)
    {
        var kind = ReadLocalReferenceKind(containing, reference, references, budget, token);
        var root = ReadProjectionDocument(containing.Document, budget, token);
        var pointer = reference.SourcePointer;
        var occurrence = AuthoredObjectAtPointer(root, pointer, budget, token);
        var floors = ReadExpandedFloors(occurrence, kind, containing.Version.Profile, pointer, ReadMeaning, budget, token);
        var (minimum, minimumKind) = ReadMinimumVersion(floors, pointer);
        string? line = null;
        if (pointer.Length != 0)
        {
            foreach (var member in occurrence.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                var name = member.Name;
                if (!name.StartsWith('@') && ReadMeaning(name) == CompatibilityLineIri)
                {
                    line = ReadCompatibilityLine(member.Value, pointer, line is not null);
                }
            }
        }
        return CreateLocalRequest(containing, kind, minimum, minimumKind, line);

        string? ReadMeaning(string name)
        {
            budget.ChargeWork(1L + pointer.Length + name.Length);
            return readMeaning((pointer, name));
        }
    }

    private static void CheckLocalOccurrence(WotAuthoredReferenceOccurrence reference)
    {
        if (!reference.Target.IsDocumentLocal || reference.Operator is not ("tm:ref" or "td:ref"))
        {
            throw FederationJson.Invalid("A captured local request requires an ordinary document-local reference.");
        }
    }

    private static WotReferenceTargetKind ReadLocalReferenceKind(WotResolvedDocument containing,
        WotAuthoredReferenceOccurrence reference, IReadOnlyList<WotAuthoredReferenceOccurrence> references,
        FederationReadBudget budget, CancellationToken token)
    {
        var found = false;
        foreach (var occurrence in references)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (occurrence == reference) { found = true; break; }
        }
        if (!found)
        {
            throw FederationJson.Invalid("The local reference does not match an authored occurrence under captured contexts.");
        }
        var kind = reference.Operator == "tm:ref"
            ? WotReferenceTargetKind.ThingModel : WotReferenceTargetKind.ThingDescription;
        if (kind != containing.Kind)
        {
            throw new RegistryException(new("invalid-floor", reference.SourcePointer,
                "A local reference must have the containing document's WoT kind."));
        }
        return kind;
    }

    private static WotVersionResolutionRequest CreateLocalRequest(WotResolvedDocument containing, WotReferenceTargetKind kind,
        string? minimum, WotMinimumVersionKind? minimumKind, string? line) =>
        new(containing.Version.WotId, kind, kind == WotReferenceTargetKind.ThingModel
            ? WotReferenceOperator.ThingModel : WotReferenceOperator.ThingDescription, minimum, minimumKind,
            IsDocumentLocal: true)
        { CompatibilityLine = line };

    /// <summary>Derives a SemVer resolution request from an authored ordinary reference or dependency link.</summary>
    /// <remarks>
    /// Member meanings come from captured contexts. A TD's sole type link also carries the authored
    /// version.model. Multiple type links are rejected before individual floors are read.
    /// An exact-Version URI association bypasses live floor derivation.
    /// </remarks>
    public static ValueTask<WotVersionResolutionRequest> ReadSemVerReferenceRequirementsAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        WotCapturedDependencyOccurrence dependency, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        ReadStandaloneExpandedRequirementsAsync(document, documentUri, sourceKind, dependency, capturedContexts,
            null, true, budget ?? new(), cancellationToken);

    /// <summary>Derives deployed and legacy reference requirements using independently captured target profiles.</summary>
    /// <remarks>
    /// Incremental references carry only their own explicit line and optional numeric floor.
    /// Only a SemVer-target type link uses a TD's implicit model floor. The single-link limit spans profiles.
    /// Exact-Version URI associations bypass selection requirements. Projection entries are not accepted.
    /// </remarks>
    public static ValueTask<WotVersionResolutionRequest> ReadReferenceRequirementsAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        WotCapturedDependencyOccurrence dependency, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotCapturedUriIdentityIndex capturedIdentities, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(capturedIdentities);
        return ReadStandaloneExpandedRequirementsAsync(document, documentUri, sourceKind, dependency, capturedContexts,
            capturedIdentities, false, budget ?? new(), cancellationToken);
    }

    /// <summary>Reads a projection source entry's profile-aware requirements and optional exact-byte digest pin.</summary>
    /// <remarks>Requirements may be authored directly or under <c>@nest</c> on the same expanded source entry.
    /// The returned digest pin uses Registry digest spelling and does not waive version requirements.</remarks>
    public static ValueTask<WotVersionResolutionRequest> ReadProjectionSourceRequirementsAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        WotProjectionSourceOccurrence source, IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        WotCapturedUriIdentityIndex capturedIdentities, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        ReadStandaloneExpandedProjectionRequirementsAsync(document, documentUri, sourceKind, source, capturedContexts,
            capturedIdentities, budget ?? new(), cancellationToken);

    internal static ValueTask<WotVersionResolutionRequest> ReadDiscoveredProjectionRequirementsAsync(
        WotResolvedDocument plan, WotProjectionSourceOccurrence source, WotCapturedResourceIdentity identity,
        WotCapturedUriIdentityIndex identities, Dictionary<string, WotProjectionSourceMembers> meanings,
        FederationReadBudget budget, CancellationToken token) =>
        ReadExpandedRequirementsAsync(plan.Document, plan.Kind, new(source.Reference, identity),
            source, identities, false, null, meanings, budget, token);

    internal static ValueTask<WotVersionResolutionRequest> ReadExpandedInventoriedRequirementsAsync(
        WotCapturedDependencyNode node, WotCapturedDependencyOccurrence dependency,
        WotProjectionSourceOccurrence? projectionSource, WotCapturedUriIdentityIndex capturedIdentities,
        bool readExactVersionRequirements, FederationReadBudget budget, CancellationToken token) =>
        ReadExpandedRequirementsAsync(node.Document.Document, node.Document.Kind, dependency, projectionSource, capturedIdentities,
            readExactVersionRequirements, node.Inventory, node.Inventory.ProjectionMemberMeanings, budget, token);

    private static IReadOnlyList<WotAuthoredReferenceOccurrence> DiscoverRequirementLocations(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, Dictionary<(string Pointer, string Name), string?> meanings,
        List<WotAuthoredReferenceOccurrence> links, Dictionary<string, List<WotNestedLinkRequirement>>? nested,
        FederationReadBudget budget, CancellationToken token, IReadOnlyList<WotProjectionSourceOccurrence>? sources = null)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var references = DiscoverExpandedReferences(document, documentUri, contexts, budget, token,
            floorMembers: [], meanings: meanings, links: (sourceKind, links), nestedLinkRequirements: nested,
            requirementOwners: owners);
        sources ??= DiscoverExpandedProjectionSources(document, documentUri, sourceKind, contexts, budget, null, token);
        CheckRequirementPlacement(meanings, owners, references, links, sources, budget, token);
        return references;
    }

    internal static ValueTask<WotVersionResolutionRequest> ReadStandaloneExpandedRequirementsAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        WotCapturedDependencyOccurrence dependency, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        WotCapturedUriIdentityIndex? identities, bool semVerOnly, FederationReadBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(documentUri);
        ArgumentNullException.ThrowIfNull(dependency);
        ArgumentNullException.ThrowIfNull(dependency.Reference);
        ArgumentNullException.ThrowIfNull(dependency.Target);
        ArgumentNullException.ThrowIfNull(contexts);
        if (!Enum.IsDefined(sourceKind)) { throw new ArgumentOutOfRangeException(nameof(sourceKind)); }

        var meanings = new Dictionary<(string Pointer, string Name), string?>();
        var nestedLinkRequirements = new Dictionary<string, List<WotNestedLinkRequirement>>(StringComparer.Ordinal);
        var links = new List<WotAuthoredReferenceOccurrence>();
        var references = DiscoverRequirementLocations(document, documentUri, sourceKind, contexts, meanings, links,
            nestedLinkRequirements, budget, token);
        return ReadExpandedRequirementsAsync(document, sourceKind, dependency, null, identities, false, null, null,
            budget, token, semVerOnly, ReadReferences, meanings, ReadStandaloneLinks, nestedLinkRequirements);

        ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>> ReadReferences() =>
            dependency.Reference.Operator is "tm:ref" or "td:ref"
                ? ValueTask.FromResult(references)
                : ReadStandaloneLinks();

        ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>> ReadStandaloneLinks() =>
            ValueTask.FromResult<IReadOnlyList<WotAuthoredReferenceOccurrence>>(links);
    }

    internal static ValueTask<WotVersionResolutionRequest> ReadStandaloneExpandedProjectionRequirementsAsync(
        FederationDocument document, Uri documentUri, WotReferenceTargetKind sourceKind,
        WotProjectionSourceOccurrence source, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        WotCapturedUriIdentityIndex identities, FederationReadBudget budget, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(identities);
        var meanings = new Dictionary<string, WotProjectionSourceMembers>(StringComparer.Ordinal);
        var sources = DiscoverExpandedProjectionSources(document, documentUri, sourceKind, contexts, budget, meanings, token);
        _ = DiscoverRequirementLocations(document, documentUri, sourceKind, contexts, [], [], null, budget, token, sources);
        if (!sources.Contains(source))
        {
            throw FederationJson.Invalid("The supplied source does not match an authored projection manifest entry.");
        }
        var identity = identities.ClassifyProjectionSource(source, budget, token) ??
            throw FederationJson.Invalid("A projection source cannot identify its containing plan.");
        return ReadExpandedRequirementsAsync(document, sourceKind, new(source.Reference, identity),
            source, identities, false, null, meanings, budget, token);
    }

    private static ValueTask<WotVersionResolutionRequest> ReadExpandedRequirementsAsync(FederationDocument document,
        WotReferenceTargetKind sourceKind, WotCapturedDependencyOccurrence dependency, WotProjectionSourceOccurrence? projectionSource,
        WotCapturedUriIdentityIndex? identities, bool readExactVersionRequirements, WotCapturedReferenceInventory? inventory,
        Dictionary<string, WotProjectionSourceMembers>? projectionMeanings, FederationReadBudget budget, CancellationToken token,
        bool semVerOnly = false, Func<ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>>>? readReferences = null,
        Dictionary<(string Pointer, string Name), string?>? standaloneMeanings = null,
        Func<ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>>>? readStandaloneLinks = null,
        Dictionary<string, List<WotNestedLinkRequirement>>? standaloneNestedLinkRequirements = null)
    {
        JsonElement root = default;
        var selectedPointer = dependency.Reference.SourcePointer;
        WotProjectionSourceMembers? sourceMembers = null;
        return BuildReferenceRequirementsAsync(sourceKind, dependency, identities, semVerOnly, projectionSource,
            readExactVersionRequirements, readReferences, ReadRoot, ReadFloors, ReadLinks, ReadSelections, budget, token);

        ValueTask<JsonElement> ReadRoot()
        {
            root = ReadProjectionDocument(document, budget, token);
            return ValueTask.FromResult(root);
        }

        string? ReadMeaning(string pointer, string name)
        {
            if (projectionSource is not null && pointer == selectedPointer)
            {
                return ReadDiscoveredMemberMeaning(ProjectionMembers().Direct, name, budget);
            }
            budget.ChargeWork(1L + pointer.Length + name.Length);
            if (inventory?.ExpandedRequirementMeanings is { } meanings)
            {
                return meanings.GetValueOrDefault((pointer, name));
            }
            return (standaloneMeanings ?? throw FederationJson.Invalid(
                "A captured request requires replacement occurrence evidence.")).GetValueOrDefault((pointer, name));
        }

        ValueTask<List<(WotMinimumVersionKind Kind, JsonElement Value)>> ReadFloors(string pointer,
            WotReferenceTargetKind kind, WotVersionProfile profile)
        {
            var floors = ReadExpandedFloors(AuthoredObjectAtPointer(root, pointer, budget, token), kind, profile, pointer,
                name => ReadMeaning(pointer, name), budget, token);
            if (ReadNestedRequirements(pointer) is { } nested)
            {
                foreach (var member in nested)
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (ReadMinimumVersionKind(member.Iri, kind, profile, pointer) is { } mapped)
                    {
                        floors.Add((mapped, member.Value));
                    }
                }
            }
            return ValueTask.FromResult(floors);
        }

        ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>> ReadLinks() =>
            inventory is not null ? ValueTask.FromResult(inventory.Links) :
            readStandaloneLinks?.Invoke() ?? throw FederationJson.Invalid(
                "A captured type-link request requires a replacement link inventory.");

        async ValueTask<(string? Line, string? Digest)> ReadSelections()
        {
            var (line, digest) = await ReadAuthoredSelectionMembersAsync(root, selectedPointer, projectionSource is not null,
                budget, name => ValueTask.FromResult(ReadMeaning(selectedPointer, name)), token).ConfigureAwait(false);
            if (ReadNestedRequirements(selectedPointer) is { } nested)
            {
                foreach (var member in nested)
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork();
                    if (member.Iri == CompatibilityLineIri)
                    {
                        line = ReadCompatibilityLine(member.Value, selectedPointer, line is not null);
                    }
                    else if (projectionSource is not null && member.Iri == ProjectionVocabulary + "sourceDigest")
                    {
                        digest = ReadProjectionDigest(member.Value, digest is not null);
                    }
                }
            }
            return (line, digest);
        }

        WotProjectionSourceMembers ProjectionMembers()
        {
            if (sourceMembers is not null) { return sourceMembers; }
            budget.ChargeWork(1L + selectedPointer.Length);
            return sourceMembers = projectionMeanings?.GetValueOrDefault(selectedPointer) ??
                throw FederationJson.Invalid("A captured request requires projection manifest evidence.");
        }

        List<WotNestedLinkRequirement>? ReadNestedRequirements(string pointer) =>
            projectionSource is not null && pointer == selectedPointer ? ProjectionMembers().NestedRequirements :
            projectionSource is null && dependency.Reference.Operator is not ("tm:ref" or "td:ref")
                ? (inventory?.NestedLinkRequirements ?? standaloneNestedLinkRequirements)?.GetValueOrDefault(pointer)
                : null;
    }

    private static List<(WotMinimumVersionKind Kind, JsonElement Value)> ReadExpandedFloors(
        JsonElement occurrence, WotReferenceTargetKind kind, WotVersionProfile profile, string pointer, Func<string, string?> readMeaning,
        FederationReadBudget budget, CancellationToken token)
    {
        var floors = new List<(WotMinimumVersionKind Kind, JsonElement Value)>();
        foreach (var member in occurrence.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var name = member.Name;
            if (!name.StartsWith('@') && ReadMinimumVersionKind(readMeaning(name), kind, profile, pointer) is { } floor)
            {
                floors.Add((floor, member.Value));
            }
        }
        return floors;
    }

    private static async ValueTask<WotVersionResolutionRequest> BuildReferenceRequirementsAsync(
        WotReferenceTargetKind sourceKind, WotCapturedDependencyOccurrence dependency,
        WotCapturedUriIdentityIndex? capturedIdentities, bool semVerOnly, WotProjectionSourceOccurrence? projectionSource,
        bool readExactVersionRequirements, Func<ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>>>? readReferences,
        Func<ValueTask<JsonElement>> readRoot, Func<string, WotReferenceTargetKind, WotVersionProfile,
            ValueTask<List<(WotMinimumVersionKind Kind, JsonElement Value)>>> readFloors,
        Func<ValueTask<IReadOnlyList<WotAuthoredReferenceOccurrence>>> readLinks,
        Func<ValueTask<(string? Line, string? Digest)>> readSelections,
        FederationReadBudget readBudget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reference = dependency.Reference;
        var operation = reference.Operator switch
        {
            "tm:ref" or "tm:extends" or "tm:submodel" => WotReferenceOperator.ThingModel,
            "td:ref" or "td:extends" or "td:subthing" => WotReferenceOperator.ThingDescription,
            "type" when sourceKind == WotReferenceTargetKind.ThingDescription => WotReferenceOperator.ThingModelTypeLink,
            ProjectionVocabulary + "projects" when projectionSource is not null =>
                projectionSource.TargetKind == WotReferenceTargetKind.ThingModel
                    ? WotReferenceOperator.ThingModel : WotReferenceOperator.ThingDescription,
            _ => throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "This request reader requires an ordinary reference or a supported dependency link.")
        };
        var targetKind = operation == WotReferenceOperator.ThingDescription
            ? WotReferenceTargetKind.ThingDescription : WotReferenceTargetKind.ThingModel;
        if (dependency.Target.ResourceKind != (targetKind == WotReferenceTargetKind.ThingModel ? "thingmodel" : "thingdescription") ||
            dependency.Target.WotId is null)
        {
            throw FederationJson.Invalid("The authored operator and captured target kind disagree.");
        }
        WotCapturedResourceIdentity? Classify(WotCapturedUriIdentityIndex index, WotAuthoredReferenceOccurrence occurrence) =>
            projectionSource is not null && occurrence == projectionSource.Reference
                ? index.ClassifyProjectionSource(projectionSource, readBudget, cancellationToken)
                : occurrence.Operator is "tm:ref" or "td:ref"
                ? index.ClassifyOrdinaryReference(occurrence, readBudget, cancellationToken)
                : index.ClassifyDependencyLink(occurrence, sourceKind, readBudget, cancellationToken);
        if (capturedIdentities is not null && Classify(capturedIdentities, reference) != dependency.Target)
        {
            throw FederationJson.Invalid("The supplied dependency target does not match the captured URI inventory.");
        }
        var profile = TargetProfile(dependency.Target);
        if (semVerOnly && profile != WotVersionProfile.SemVer)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The SemVer requirement reader does not accept an incremental target.");
        }
        if (readReferences is not null)
        {
            var authoredReferences = await readReferences().ConfigureAwait(false);
            if (!authoredReferences.Contains(reference))
            {
                throw FederationJson.Invalid("The supplied reference does not match an authored occurrence under the captured contexts.");
            }
        }
        if (projectionSource is null && !readExactVersionRequirements &&
            dependency.Target.VersionId is { } exactVersion)
        {
            return new(dependency.Target.WotId, targetKind, operation, VersionIdPin: exactVersion);
        }
        var root = await readRoot().ConfigureAwait(false);
        var occurrence = AuthoredObjectAtPointer(root, reference.AuthoredMemberObjectPointer, readBudget, cancellationToken);
        if (!occurrence.TryGetProperty(reference.PropertyName, out var href) ||
            href.ValueKind != JsonValueKind.String || !href.ValueEquals(reference.Href))
        {
            throw FederationJson.Invalid("The reference requirement does not match the captured authored occurrence.");
        }

        string? implicitFloor = null;
        if (operation == WotReferenceOperator.ThingModelTypeLink)
        {
            var authoredModel = default(JsonElement);
            if (profile == WotVersionProfile.SemVer &&
                root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Object)
            {
                version.TryGetProperty("model", out authoredModel);
            }
            var links = await readLinks().ConfigureAwait(false);
            if (!CheckTypeLinks(links, readBudget, cancellationToken))
            {
                throw FederationJson.Invalid("The supplied occurrence is not an authored TD type link.");
            }
            if (authoredModel.ValueKind != JsonValueKind.Undefined)
            {
                if (authoredModel.ValueKind != JsonValueKind.String)
                {
                    throw new RegistryException(new("invalid-version", "/version/model",
                        "A TD's implicit model floor must be an authored string."));
                }
                implicitFloor = authoredModel.GetString();
            }
        }
        var selectedFloors = await readFloors(reference.SourcePointer, targetKind, profile).ConfigureAwait(false);
        var (minimum, minimumKind) = ReadMinimumVersion(selectedFloors, reference.SourcePointer);
        var (compatibilityLine, sourceDigest) = await readSelections().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(dependency.Target.WotId, targetKind, operation, minimum, minimumKind, implicitFloor,
            AllThingModelTypeLinksHaveMinimumVersion: operation != WotReferenceOperator.ThingModelTypeLink || minimum is not null,
            DigestPin: sourceDigest)
        { CompatibilityLine = compatibilityLine };
    }

    private static bool CheckTypeLinks(IReadOnlyList<WotAuthoredReferenceOccurrence> links,
        FederationReadBudget budget, CancellationToken token)
    {
        string? first = null;
        foreach (var link in links)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (link.Operator != "type") { continue; }
            if (first is not null)
            {
                throw new RegistryException(new("invalid-type-link", first, "A Thing Description can have at most one type link."));
            }
            first = link.SourcePointer;
        }
        return first is not null;
    }

    private static bool IsMinimumVersionIri(string? iri) => iri is "https://www.w3.org/2019/wot/tm#minVersion" or
        "https://www.w3.org/2019/wot/td#minVersion" or "http://opcfoundation.org/UA/WoT-Binding/minVersion";

    private static WotMinimumVersionKind? ReadMinimumVersionKind(string? iri, WotReferenceTargetKind targetKind,
        WotVersionProfile profile, string pointer) => iri switch
        {
            _ when IsMinimumVersionIri(iri) && (pointer.Length == 0 ||
                profile == WotVersionProfile.Incremental && iri != "http://opcfoundation.org/UA/WoT-Binding/minVersion") =>
                throw new RegistryException(new("invalid-floor", pointer, "The floor is not permitted at this location or for this target profile.")),
            "https://www.w3.org/2019/wot/tm#minVersion" => WotMinimumVersionKind.ThingModel,
            "https://www.w3.org/2019/wot/td#minVersion" => WotMinimumVersionKind.ThingDescription,
            "http://opcfoundation.org/UA/WoT-Binding/minVersion" => targetKind == WotReferenceTargetKind.ThingModel
                ? WotMinimumVersionKind.ThingModel : WotMinimumVersionKind.ThingDescription,
            _ => null
        };

    private static (string? Minimum, WotMinimumVersionKind? Kind) ReadMinimumVersion(
        List<(WotMinimumVersionKind Kind, JsonElement Value)> floors, string pointer)
    {
        if (floors.Count > 1)
        {
            throw new RegistryException(new("invalid-floor", pointer,
                "One reference cannot carry competing minimum-version members."));
        }
        if (floors.Count == 0) { return (null, null); }
        var floor = floors[0];
        if (floor.Value.ValueKind != JsonValueKind.String)
        {
            throw new RegistryException(new("invalid-version", pointer, "A minimum version must be an authored string."));
        }
        return (floor.Value.GetString(), floor.Kind);
    }

    private static async ValueTask<(string? Line, string? Digest)> ReadAuthoredSelectionMembersAsync(
        JsonElement root, string pointer, bool projectionSource, FederationReadBudget budget,
        Func<string, ValueTask<string?>> readMeaning, CancellationToken token)
    {
        string? line = null;
        string? sourceDigest = null;
        foreach (var member in AuthoredObjectAtPointer(root, pointer, budget, token).EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (member.Name.StartsWith('@')) { continue; }
            var iri = await readMeaning(member.Name).ConfigureAwait(false);
            if (projectionSource && iri == ProjectionVocabulary + "sourceDigest")
            {
                sourceDigest = ReadProjectionDigest(member.Value, sourceDigest is not null);
                continue;
            }
            if (iri != CompatibilityLineIri || pointer.Length == 0) { continue; }
            line = ReadCompatibilityLine(member.Value, pointer, line is not null);
        }
        return (line, sourceDigest);
    }

    private static string ReadProjectionDigest(JsonElement value, bool duplicate)
    {
        if (duplicate || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: 72 } digest ||
            !digest.StartsWith("sha-256:", StringComparison.Ordinal) ||
            digest.AsSpan(8).ContainsAnyExcept("0123456789abcdef".AsSpan()))
        {
            throw FederationJson.Invalid("A projection source requires one sha-256 digest with 64 lowercase hexadecimal digits.");
        }
        return "sha256:" + digest[8..];
    }

    private static string ReadCompatibilityLine(JsonElement value, string pointer, bool duplicate) =>
        !duplicate && value.ValueKind == JsonValueKind.String ? value.GetString()! :
            throw new RegistryException(new("invalid-line", pointer,
                "One reference can carry only one string-valued target compatibility line."));

    private static WotVersionProfile TargetProfile(WotCapturedResourceIdentity identity)
    {
        var profile = identity.Source.Model is { } model ? WotRegistryProfiles.Read(model) : WotVersionProfile.Unknown;
        return profile != WotVersionProfile.Unknown ? profile :
            throw new RegistryException(new("unknown-profile", "",
                "Reference requirements need an available captured target profile."));
    }
}
