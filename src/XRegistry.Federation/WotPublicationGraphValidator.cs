// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Independently selected entries, captured contexts and authorized Registry identities for closure verification.</summary>
/// <param name="Entries">Expected starting documents, selected without using the closure's entry list.</param>
/// <param name="Contexts">Retained JSON-LD context documents.</param>
/// <param name="Identities">Authorized identities over retained Registry sources.</param>
public sealed record WotPublicationGraphInputs(IReadOnlyList<WotCapturedGraphEntry> Entries,
    IReadOnlyDictionary<Uri, FederationDocument> Contexts, WotCapturedUriIdentityIndex Identities)
{
    internal (PublicationOpenedSnapshot Snapshot, FederationReadBudget Budget, CapturedRegistryReadSource Registry)?
        RetainedRegistry
    { get; init; }

    /// <summary>Builds graph inputs from the selected snapshot and independently selected exact entry Versions.</summary>
    /// <remarks>Additional associations must describe retained URI metadata, not closure bindings. Contexts are supplied
    /// by the caller, captured before snapshot reads, and never fetched automatically.</remarks>
    public static async ValueTask<WotPublicationGraphInputs> FromSnapshotAsync(PublicationOpenedSnapshot snapshot,
        IReadOnlyList<string> entryVersions, IReadOnlyDictionary<Uri, FederationDocument> contexts,
        Func<CapturedRegistryReadSource, IEnumerable<WotCapturedUriAssociation>>? additionalAssociations = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(entryVersions);
        ArgumentNullException.ThrowIfNull(contexts);
        cancellationToken.ThrowIfCancellationRequested();
        if (entryVersions.Count == 0) { throw FederationJson.Invalid("A WoT publication requires an independent entry selection."); }

        budget ??= new();
        var retainedContexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(contexts, budget, cancellationToken);
        var associations = new Dictionary<string, PublicationDocument>(StringComparer.Ordinal);
        foreach (var document in snapshot.Manifest.Documents)
        {
            associations.Add(ExactVersion(document.ViewVersion, budget, cancellationToken), document);
        }
        var selected = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var entry in entryVersions)
        {
            var xid = ExactVersion(entry, budget, cancellationToken);
            if (!associations.TryGetValue(xid, out var document) || !selected.TryAdd(xid, FederationJson.AbsoluteUri(document.Base)))
            {
                throw FederationJson.Invalid("A selected WoT entry must identify one unique associated Version document.");
            }
        }
        var source = await CapturedRegistryReadSource.FromPublicationAsync(snapshot, budget: budget,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var recorded = WotPublicationDocumentIdentities.IsRequired(snapshot.Manifest)
            ? await WotPublicationDocumentIdentities.ReadAsync(snapshot, source, budget, cancellationToken).ConfigureAwait(false)
            : null;
        var identities = await WotCapturedUriIdentityIndex.CaptureRegistryAsync(source,
            SelectedAssociations(), budget, cancellationToken).ConfigureAwait(false);
        var entries = new List<WotCapturedGraphEntry>(selected.Count);
        foreach (var (xid, documentUri) in selected)
        {
            var identity = identities.GetExactDocumentVersion(source, xid, budget, cancellationToken);
            var document = await WotRegistryResolver.ResolvePublicationEntryAsync(identity, budget, cancellationToken)
                .ConfigureAwait(false);
            entries.Add(new(document, documentUri));
        }
        return new(entries.AsReadOnly(), retainedContexts, identities) { RetainedRegistry = (snapshot, budget, source) };

        IEnumerable<WotCapturedUriAssociation> SelectedAssociations()
        {
            if (recorded is not null)
            {
                foreach (var (uri, xid) in recorded)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return new(source, FederationJson.AbsoluteUri(uri), WotCapturedUriIdentityKind.DocumentView, xid);
                }
            }
            foreach (var association in additionalAssociations?.Invoke(source) ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (association is null || !ReferenceEquals(association.Source, source))
                {
                    throw FederationJson.Invalid("A supplemental URI association must use the selected Publication snapshot.");
                }
                if (recorded is null) { yield return association; }
                else if (association.Kind != WotCapturedUriIdentityKind.DocumentView ||
                    !recorded.Contains((association.Uri.OriginalString, DocumentTreeFormat.XidPath(FederationSyntax.Xid(association.TargetXid)))))
                {
                    throw FederationJson.Invalid("A supplemental identity is not recorded in the selected Publication.");
                }
            }
        }
    }

    private static string ExactVersion(string value, FederationReadBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(value);
        budget.ChargeWork(1L + 8L * value.Length);
        var parts = FederationSyntax.Xid(value);
        if (parts.Length != 6)
        {
            throw FederationJson.Invalid("A WoT entry must identify an exact Version.");
        }
        return DocumentTreeFormat.XidPath(parts);
    }
}

/// <summary>Checks required WoT closure records against host-supplied captured graph evidence.</summary>
/// <remarks>The host must establish the expected entries, discover the graph independently of the closure
/// bindings, and enforce domain admission rules such as projection completeness. The retained closure
/// and the graph evidence share one read budget. Nothing registers this validator by default.</remarks>
public sealed class WotPublicationGraphValidator : IPublicationExtensionValidator
{
    private readonly Func<PublicationOpenedSnapshot, WotPublicationClosure, FederationReadBudget, CancellationToken,
        ValueTask<GraphEvidence>> _buildGraph;
    private readonly FederationReadLimits? _limits;
    private readonly bool _allowProjectionOperator;
    private readonly Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? _selectHostForms;
    private readonly Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask>?
        _validateProjection;

    /// <summary>Creates a validator for a host that can independently establish the expected graph.</summary>
    public WotPublicationGraphValidator(Func<PublicationOpenedSnapshot, FederationReadBudget, CancellationToken,
        ValueTask<WotCapturedDependencyGraph>> buildGraph, FederationReadLimits? limits = null,
        bool allowProjectionOperator = false)
    {
        ArgumentNullException.ThrowIfNull(buildGraph);
        _buildGraph = async (snapshot, _, budget, token) => new(
            await AwaitHostEvidenceAsync(buildGraph(snapshot, budget, token), token).ConfigureAwait(false), null);
        _limits = limits;
        _allowProjectionOperator = allowProjectionOperator;
    }

    private WotPublicationGraphValidator(Func<PublicationOpenedSnapshot, WotPublicationClosure, FederationReadBudget,
        CancellationToken, ValueTask<GraphEvidence>> buildGraph, FederationReadLimits? limits,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask>? validateProjection,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms)
    {
        _buildGraph = buildGraph;
        _limits = limits;
        _validateProjection = validateProjection;
        _allowProjectionOperator = validateProjection is not null;
        _selectHostForms = selectHostForms;
    }

    /// <summary>Creates a consumer validator that verifies authored occurrences and follows their exact bound Versions.</summary>
    /// <remarks>The input factory supplies evidence from the selected snapshot, not from the closure bindings.
    /// Projection plans require <see cref="ForBoundSourcesWithProjectionValidation"/>.
    /// The host still enforces the remaining domain admission rules.</remarks>
    public static WotPublicationGraphValidator ForBoundSources(
        Func<PublicationOpenedSnapshot, FederationReadBudget, CancellationToken, ValueTask<WotPublicationGraphInputs>> getInputs,
        FederationReadLimits? limits = null, bool allowPrerelease = false) =>
        CreateBoundSourceValidator(getInputs, limits, null, null, allowPrerelease);

    /// <summary>Requires the supplied ordinary WoT validator to accept each prepared projection before opening a snapshot.</summary>
    /// <remarks>Validates the routed view of every captured plan using only the bound graph and supplied contexts.
    /// The caller provides ordinary TD and TM validation and may select host forms from the captured routing plan.</remarks>
    public static WotPublicationGraphValidator ForBoundSourcesWithProjectionValidation(
        Func<PublicationOpenedSnapshot, FederationReadBudget, CancellationToken, ValueTask<WotPublicationGraphInputs>> getInputs,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask> validateProjection,
        FederationReadLimits? limits = null,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms = null,
        bool allowPrerelease = false)
    {
        ArgumentNullException.ThrowIfNull(validateProjection);
        return CreateBoundSourceValidator(getInputs, limits, validateProjection, selectHostForms, allowPrerelease);
    }

    private static WotPublicationGraphValidator CreateBoundSourceValidator(
        Func<PublicationOpenedSnapshot, FederationReadBudget, CancellationToken, ValueTask<WotPublicationGraphInputs>> getInputs,
        FederationReadLimits? limits,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask>? validateProjection,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms,
        bool allowPrerelease)
    {
        ArgumentNullException.ThrowIfNull(getInputs);
        return new(async (snapshot, closure, budget, token) =>
        {
            var inputs = await AwaitHostEvidenceAsync(getInputs(snapshot, budget, token), token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The WoT evidence factory returned no captured inputs.");
            var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(inputs.Contexts, budget, token);
            var graph = await closure.ValidateCapturedBindingsAsync(inputs.Entries, contexts, inputs.Identities,
                budget, allowPrerelease, token).ConfigureAwait(false);
            var retainedRegistry = inputs.RetainedRegistry is { } retained &&
                ReferenceEquals(retained.Snapshot, snapshot) && ReferenceEquals(retained.Budget, budget)
                ? retained.Registry : null;
            return new(graph, contexts, retainedRegistry);
        }, limits, validateProjection, selectHostForms);
    }

    private static async ValueTask<T> AwaitHostEvidenceAsync<T>(ValueTask<T> pending, CancellationToken token)
    {
        var result = pending.IsCompletedSuccessfully ? pending.Result :
            await pending.AsTask().WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result;
    }

    /// <inheritdoc />
    public string ExtensionUri => WotPublicationClosure.ExtensionUri;

    /// <summary>Registers the closure and its required document identity artifact together.</summary>
    public IReadOnlyList<IPublicationExtensionValidator> ProfileValidators =>
        [this, new WotPublicationDocumentIdentities(_limits)];

    internal static async ValueTask<WotCapturedDependencyGraph> ReadBoundRefreshAsync(
        PublicationOpenedSnapshot snapshot, IReadOnlyList<string> entryVersions,
        IReadOnlyDictionary<Uri, FederationDocument> contexts, FederationReadBudget budget, CancellationToken token)
    {
        if (!WotPublicationDocumentIdentities.IsRequired(snapshot.Manifest))
        {
            throw FederationJson.Invalid("Refresh requires a mandatory captured WoT closure and document identities.");
        }
        var descriptor = snapshot.Manifest.Extensions[WotPublicationClosure.ExtensionUri];
        if (descriptor.Size > budget.Limits.MaxObjectBytes)
        {
            throw new FederationException(FederationErrorCode.LimitExceeded, "The Refresh closure exceeds the object limit.");
        }
        budget.CheckRemainingBytes((long)descriptor.Size);
        budget.CheckRemainingObjects(1);
        budget.ChargeRequest();
        var bytes = await snapshot.ReadExtensionAsync(WotPublicationClosure.ExtensionUri, token).ConfigureAwait(false);
        var validator = ForBoundSources((opened, shared, ct) =>
            WotPublicationGraphInputs.FromSnapshotAsync(opened, entryVersions, contexts, budget: shared, cancellationToken: ct));
        var (closure, evidence) = await validator.ValidateCoreAsync(snapshot, bytes, budget, token).ConfigureAwait(false);
        WotPublicationClosure.RecheckGraphDocumentPolicies(evidence.Graph, budget, token);
        closure.RecheckPublicationPolicies(snapshot, budget, token);
        return evidence.Graph;
    }

    /// <inheritdoc />
    public async ValueTask ValidateAsync(PublicationOpenedSnapshot snapshot, ReadOnlyMemory<byte> exactExtensionBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var budget = new FederationReadBudget(_limits);
        WotPublicationClosure closure;
        GraphEvidence evidence;
        try
        {
            (closure, evidence) = await ValidateCoreAsync(snapshot, exactExtensionBytes, budget, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (FederationException exception) when (exception.Diagnostic is null &&
            exception.Code is FederationErrorCode.InvalidPackage or FederationErrorCode.Ambiguous)
        {
            throw new FederationException(exception.Code, exception.Message, "closure-incomplete", exception);
        }
        if (evidence.Contexts is { } contexts && _validateProjection is not null)
        {
            closure.RecheckPublicationPolicies(snapshot, budget, cancellationToken);
            await WotJsonLdBaseResolver.ValidateGraphProjectionEnvelopesAsync(evidence.Graph, contexts, _validateProjection,
                budget, _selectHostForms, cancellationToken).ConfigureAwait(false);
        }
        WotPublicationClosure.RecheckGraphDocumentPolicies(evidence.Graph, budget, cancellationToken);
        closure.RecheckPublicationPolicies(snapshot, budget, cancellationToken);
    }

    private async ValueTask<(WotPublicationClosure, GraphEvidence)> ValidateCoreAsync(PublicationOpenedSnapshot snapshot,
        ReadOnlyMemory<byte> exactExtensionBytes, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.Manifest.Extensions.TryGetValue(ExtensionUri, out var descriptor))
        {
            throw FederationJson.Invalid("The selected manifest does not declare a WoT closure extension.");
        }
        budget.CheckObjectBytes(exactExtensionBytes.Length);
        budget.ChargeBytes(exactExtensionBytes.Length);
        budget.ChargeObject();
        budget.ChargeWork(exactExtensionBytes.Length);
        PublicationIntegrity.Verify(exactExtensionBytes.Span, descriptor);
        var closure = WotPublicationClosure.Parse(exactExtensionBytes, budget, _allowProjectionOperator, cancellationToken);
        closure.ValidateDocumentAssociations(snapshot.Manifest, budget, cancellationToken);
        closure.RecheckPublicationPolicies(snapshot, budget, cancellationToken);
        HashSet<(string Uri, string Xid)>? recorded = null;
        CapturedRegistryReadSource? retained = null;
        if (WotPublicationDocumentIdentities.IsRequired(snapshot.Manifest))
        {
            retained = CapturedRegistryReadSource.FromPublicationMetadata(snapshot, null, budget, cancellationToken);
            recorded = await WotPublicationDocumentIdentities.ReadAsync(snapshot, retained, budget, cancellationToken)
                .ConfigureAwait(false);
        }
        var evidence = await _buildGraph(snapshot, closure, budget, cancellationToken).ConfigureAwait(false);
        var graph = evidence.Graph ?? throw new InvalidOperationException("The WoT graph builder returned no captured graph.");
        closure.ValidatePublicationGraph(snapshot.Manifest, graph, budget, cancellationToken);
        var registry = evidence.Registry ?? retained ??
            CapturedRegistryReadSource.FromPublicationMetadata(snapshot, model: null, budget, cancellationToken);
        WotPublicationClosure.ValidateRetainedGraphMetadata(registry, graph, budget, cancellationToken);
        if (recorded is not null)
        {
            WotPublicationDocumentIdentities.VerifyMappings(graph, recorded, budget, cancellationToken);
        }
        if (evidence.Contexts is not null && _validateProjection is null)
        {
            WotPublicationClosure.RequireNoProjectionPlans(graph, budget, cancellationToken);
        }
        return (closure, evidence);
    }

    private sealed record GraphEvidence(WotCapturedDependencyGraph Graph, IReadOnlyDictionary<Uri, FederationDocument>? Contexts,
        CapturedRegistryReadSource? Registry = null);
}
