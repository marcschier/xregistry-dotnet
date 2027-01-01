// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>One immutable content object and its Publication Version descriptor.</summary>
public sealed class ProducerPreparedPublicationObject
{
    private readonly FederationDocument _document;

    internal ProducerPreparedPublicationObject(PublicationByteDescriptor descriptor, FederationDocument document)
    {
        Descriptor = descriptor;
        _document = document;
    }

    /// <summary>Gets the exact storage reference, digest and length for these bytes.</summary>
    public PublicationByteDescriptor Descriptor { get; }
    /// <summary>Returns a copy of the exact bytes to retain at the selected Version.</summary>
    public byte[] GetExactBytes() => _document.CopyBytes();
}

/// <summary>A candidate offline-complete manifest and its detached content objects.</summary>
/// <remarks>The caller validates applicable domain requirements and stores the objects before advancing a channel.</remarks>
public sealed class ProducerPreparedPublication
{
    internal ProducerPreparedPublication(PublicationManifest manifest,
        IEnumerable<ProducerPreparedPublicationObject> objects)
    {
        Manifest = manifest;
        Objects = Array.AsReadOnly(objects.ToArray());
    }

    /// <summary>Gets the exact, structurally checked candidate manifest.</summary>
    public PublicationManifest Manifest { get; }
    /// <summary>Gets the distinct Registry, document and extension objects referenced by the manifest.</summary>
    public ReadOnlyCollection<ProducerPreparedPublicationObject> Objects { get; }
}

/// <summary>Exact immutable source and output claims supplied to a trusted provenance encoder.</summary>
/// <param name="Source">The immediate immutable source and its selected revision.</param>
/// <param name="Scope">The publication scope.</param>
/// <param name="Registry">The exact descriptor of the captured Registry graph.</param>
/// <param name="Documents">The exact Version associations and content descriptors of the capture.</param>
public sealed record ProducerSourceSnapshotProvenanceInput(
    NativeRegistryContext Source, string Scope, PublicationByteDescriptor Registry,
    IReadOnlyList<PublicationDocument> Documents);

public sealed partial class ProducerPublicationCapture
{
    /// <summary>Prepares a compatible SemVer Thing Model publication only after checking every
    /// retained Core ancestor of the selected entry against the proposed revision.</summary>
    /// <remarks>The graph must include the exact candidate and its lineage. The producer must
    /// explicitly validate the public contract, including constraints outside the structural checker.
    /// Return false when compatibility is unproved. Publish breaking changes in a successor Resource.</remarks>
    public async ValueTask<ProducerPreparedPublication> PrepareCompatibleThingModelOfflineAsync(string scope,
        PublicationRegistryAccess storageRegistry, string objectCollection, CapturedRegistryReadSource registry,
        string versionXid, WotCapturedDependencyGraph graph,
        Func<WotCapturedDependencyNode, WotCapturedDependencyNode, FederationReadBudget, CancellationToken, ValueTask<bool>> isCompatible,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(versionXid);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(isCompatible);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        budget.CheckObjectBytes(_registryBytes.Length);
        budget.ChargeWork(_registryBytes.Length + (long)graph.Entries.Count);
        if (!registry.MatchesRegistryBytes(_registryBytes, cancellationToken) ||
            WotRegistryProfiles.Read(registry.Model) != WotVersionProfile.SemVer ||
            !graph.Entries.Any(node => node.VersionXid == versionXid && node.Document.Context == registry.Context &&
                node.Document.Kind == WotReferenceTargetKind.ThingModel))
        {
            throw FederationJson.Invalid("The selected Thing Model must be a SemVer entry in this exact Registry capture.");
        }
        var lineage = await WotRegistryResolver.ReadCapturedThingModelVersionLineageAsync(registry, versionXid,
            budget, cancellationToken).ConfigureAwait(false);
        await WotRegistryResolver.CompareCapturedThingModelVersionStructureAsync(registry, graph, lineage,
            budget, cancellationToken, isCompatible).ConfigureAwait(false);
        return PrepareWotClosureOffline(scope, storageRegistry, objectCollection, graph, budget, cancellationToken);
    }

    /// <summary>Prepares a candidate with a required WoT closure record derived from the supplied graph.</summary>
    /// <remarks>The caller must independently discover the graph and complete domain admission before publishing.
    /// Projection plans require <see cref="PrepareValidatedWotClosureOfflineAsync"/>.</remarks>
    public ProducerPreparedPublication PrepareWotClosureOffline(string scope, PublicationRegistryAccess storageRegistry,
        string objectCollection, WotCapturedDependencyGraph graph, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        budget ??= new();
        WotPublicationClosure.RequireNoProjectionPlans(graph, budget, cancellationToken);
        return PrepareOfflineCore(scope, storageRegistry, objectCollection, budget, cancellationToken, closureGraph: graph);
    }

    /// <summary>Prepares an offline WoT closure candidate and validates every captured projection before returning it.</summary>
    /// <remarks>The supplied ordinary validator must throw on rejection. This operation does not store the candidate.</remarks>
    public async ValueTask<ProducerPreparedPublication> PrepareValidatedWotClosureOfflineAsync(string scope,
        PublicationRegistryAccess storageRegistry, string objectCollection, WotCapturedDependencyGraph graph,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask> validateProjection,
        FederationReadBudget? budget = null,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(validateProjection);
        var readBudget = budget ?? new();
        var candidate = PrepareOfflineCore(scope, storageRegistry, objectCollection, readBudget, cancellationToken, closureGraph: graph);
        await ValidateCandidateProjectionsAsync(graph, capturedContexts, validateProjection, readBudget, selectHostForms, cancellationToken)
            .ConfigureAwait(false);
        return candidate;
    }

    /// <summary>Records the checked inputs used to produce this materialized capture.</summary>
    /// <remarks>The caller applies the supplied policy and model to the pinned sources, and retains them
    /// independently of the materialized candidate. This operation does not copy those inputs.</remarks>
    public ProducerPreparedPublication PrepareComposedOffline(string scope, PublicationRegistryAccess storageRegistry,
        string objectCollection, IReadOnlyList<PublicationSnapshotSource> sources, PublicationByteDescriptor policy,
        PublicationByteDescriptor interpretedModel, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
        => PrepareComposedOfflineCore(scope, storageRegistry, objectCollection, sources, policy, interpretedModel,
            null, budget, cancellationToken);

    /// <summary>Prepares a materialized composition with an optional composition record and required WoT closure.</summary>
    /// <remarks>The caller retains the exact constituent inputs and must establish WoT domain admission before publishing.
    /// Projection plans require <see cref="PrepareValidatedComposedWotClosureOfflineAsync"/>.</remarks>
    public ProducerPreparedPublication PrepareComposedWotClosureOffline(string scope, PublicationRegistryAccess storageRegistry,
        string objectCollection, IReadOnlyList<PublicationSnapshotSource> sources, PublicationByteDescriptor policy,
        PublicationByteDescriptor interpretedModel, WotCapturedDependencyGraph closureGraph, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(closureGraph);
        budget ??= new();
        WotPublicationClosure.RequireNoProjectionPlans(closureGraph, budget, cancellationToken);
        return PrepareComposedOfflineCore(scope, storageRegistry, objectCollection, sources, policy, interpretedModel,
            closureGraph, budget, cancellationToken);
    }

    /// <summary>Prepares a composed WoT closure candidate and validates every captured projection before returning it.</summary>
    /// <remarks>The supplied ordinary validator must throw on rejection. This operation does not store the candidate.</remarks>
    public async ValueTask<ProducerPreparedPublication> PrepareValidatedComposedWotClosureOfflineAsync(string scope,
        PublicationRegistryAccess storageRegistry, string objectCollection, IReadOnlyList<PublicationSnapshotSource> sources,
        PublicationByteDescriptor policy, PublicationByteDescriptor interpretedModel, WotCapturedDependencyGraph graph,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask> validateProjection,
        FederationReadBudget? budget = null,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(capturedContexts);
        ArgumentNullException.ThrowIfNull(validateProjection);
        var readBudget = budget ?? new();
        var candidate = PrepareComposedOfflineCore(scope, storageRegistry, objectCollection, sources, policy,
            interpretedModel, graph, readBudget, cancellationToken);
        await ValidateCandidateProjectionsAsync(graph, capturedContexts, validateProjection, readBudget, selectHostForms, cancellationToken)
            .ConfigureAwait(false);
        return candidate;
    }

    private static async ValueTask ValidateCandidateProjectionsAsync(WotCapturedDependencyGraph graph,
        IReadOnlyDictionary<Uri, FederationDocument> capturedContexts,
        Func<RegistryJson, WotReferenceTargetKind, Uri, FederationReadBudget, CancellationToken, ValueTask> validateProjection,
        FederationReadBudget budget,
        Func<WotProjectionAffordanceSelection, CancellationToken, ValueTask<string?>>? selectHostForms,
        CancellationToken cancellationToken)
    {
        var contexts = WotJsonLdBaseResolver.SnapshotProjectionContexts(capturedContexts, budget, cancellationToken);
        await WotJsonLdBaseResolver.ValidateGraphProjectionEnvelopesAsync(graph, contexts, validateProjection, budget,
            selectHostForms, cancellationToken).ConfigureAwait(false);
        WotPublicationClosure.RecheckGraphDocumentPolicies(graph, budget, cancellationToken);
    }

    private ProducerPreparedPublication PrepareComposedOfflineCore(string scope, PublicationRegistryAccess storageRegistry,
        string objectCollection, IReadOnlyList<PublicationSnapshotSource> sources, PublicationByteDescriptor policy,
        PublicationByteDescriptor interpretedModel, WotCapturedDependencyGraph? closureGraph,
        FederationReadBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(interpretedModel);
        return PrepareOfflineCore(scope, storageRegistry, objectCollection, budget, cancellationToken,
            sources, policy, interpretedModel, closureGraph);
    }

    /// <summary>Prepares a content-addressed, offline-complete candidate from the retained capture.</summary>
    /// <remarks>
    /// The caller selects the storage Registry and object collection. This operation neither stores
    /// bytes nor updates a channel. It rejects models whose original includes cannot be resolved from
    /// the captured model source without external acquisition. Capture is reported as live-observation;
    /// a source-wide atomic snapshot or domain-specific closure is not asserted.
    /// Each prepared object's byte and object charges are admitted together.
    /// </remarks>
    public ProducerPreparedPublication PrepareOffline(string scope, PublicationRegistryAccess storageRegistry,
        string objectCollection, FederationReadBudget? budget = null, CancellationToken cancellationToken = default) =>
        PrepareOfflineCore(scope, storageRegistry, objectCollection, budget, cancellationToken);

    /// <summary>Prepares an offline candidate from a producer view configured with one immutable source.</summary>
    /// <remarks>The trusted encoder must retain the source identity and bind its capture evidence
    /// to the supplied scope, Registry descriptor, and document associations. Consumers requiring
    /// atomic capture must register a trusted validator for the named extension. This method does
    /// not define or authenticate the encoder's evidence format.</remarks>
    public ProducerPreparedPublication PrepareSourceSnapshotOffline(string scope,
        PublicationRegistryAccess storageRegistry, string objectCollection, NativeRegistryContext expectedSource,
        string provenanceExtensionUri,
        Func<ProducerSourceSnapshotProvenanceInput, FederationReadBudget, CancellationToken, FederationDocument> encodeProvenance,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectedSource);
        ArgumentException.ThrowIfNullOrEmpty(provenanceExtensionUri);
        ArgumentNullException.ThrowIfNull(encodeProvenance);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_singleSourceView || Origins.Count != 1 || !Origins[0].Context.IsImmutable ||
            Origins[0].Context != expectedSource)
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "A source-snapshot requires all captured reads to use the one expected immutable source.");
        }

        return PrepareOfflineCore(scope, storageRegistry, objectCollection, budget, cancellationToken,
            sourceSnapshot: (Origins[0].Context, provenanceExtensionUri, encodeProvenance));
    }

    private ProducerPreparedPublication PrepareOfflineCore(string scope, PublicationRegistryAccess storageRegistry,
        string objectCollection, FederationReadBudget? budget, CancellationToken cancellationToken,
        IReadOnlyList<PublicationSnapshotSource>? sources = null, PublicationByteDescriptor? policy = null,
        PublicationByteDescriptor? interpretedModel = null, WotCapturedDependencyGraph? closureGraph = null,
        (NativeRegistryContext Source, string ExtensionUri,
            Func<ProducerSourceSnapshotProvenanceInput, FederationReadBudget, CancellationToken, FederationDocument> Encode)?
            sourceSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(storageRegistry);
        ArgumentNullException.ThrowIfNull(storageRegistry.Binding);
        ArgumentNullException.ThrowIfNull(storageRegistry.Endpoint);
        ArgumentNullException.ThrowIfNull(storageRegistry.Parameters);
        ArgumentNullException.ThrowIfNull(objectCollection);
        budget ??= new();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            ChargeText(scope);
            PublicationJson.RequireAbsoluteUri(scope, "/scope");
            ChargeText(storageRegistry.Binding);
            ChargeText(storageRegistry.Endpoint);
            ChargeText(objectCollection);
            var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var parameter in storageRegistry.Parameters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(parameter.Value);
                ChargeText(parameter.Key);
                ChargeText(parameter.Value);
                parameters.Add(parameter.Key, parameter.Value);
            }
            var access = new PublicationRegistryAccess(storageRegistry.Binding, storageRegistry.Endpoint,
                new ReadOnlyDictionary<string, string>(parameters));
            if (string.IsNullOrWhiteSpace(access.Binding))
            {
                throw PublicationJson.Error("invalid_string", "/reference/registry/binding", "A non-empty string is required.");
            }
            PublicationJson.RequireCredentialFreeEndpoint(access.Endpoint, "/reference/registry/endpoint");
            PublicationJson.RequirePinnedAccess(access);
            PublicationJson.RequireSelectedBindingSyntax(access);
            var collection = RegistryPath.Parse(objectCollection);
            if (collection.Kind != RegistryPathKind.ResourceCollection || collection.HasView)
            {
                throw new ArgumentException("A Resource collection XID is required.", nameof(objectCollection));
            }

            if (sourceSnapshot is { } sourceCapture)
            {
                ChargeText(sourceCapture.ExtensionUri);
                PublicationJson.RequireAbsoluteUri(sourceCapture.ExtensionUri, "/extensions");
                _ = FederationJson.AbsoluteUri(sourceCapture.ExtensionUri);
            }

            var model = CapturedRegistryReadSource.CompileCapturedModel(_registryBytes, budget, cancellationToken);
            var registryDigest = Hash(_registryBytes);
            var graph = new CapturedRegistryReadSource(_registryBytes, model,
                new NativeRegistryContext("producer-prepare", "urn:xregistry:producer-graph:sha256:" + registryDigest,
                    registryDigest, true, registryDigest),
                new Dictionary<string, FederationDocument>(StringComparer.Ordinal), budget, false, cancellationToken);
            var expected = graph.DocumentVersionXids(budget, cancellationToken).ToHashSet(StringComparer.Ordinal);
            var hasOpenUsd = model.Groups.Values.Any(group => group.Resources.Values.Any(resource =>
                resource.Annotations.ModelCompatibleWith == OpenUsdIdentifiers.ModelUri));
            foreach (var document in Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (!expected.Remove(document.ViewVersionXid))
                {
                    throw FederationJson.Invalid("A captured document must name one unique, present document-bearing Version.");
                }
            }
            if (expected.Count != 0)
            {
                throw FederationJson.Invalid("The capture does not contain every document-bearing Version.");
            }

            var retained = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
            var registry = Describe(FederationDocument.TakeOwnership(_registryBytes, "application/json"), registryDigest);
            var documents = new List<PublicationDocument>(Documents.Count);
            foreach (var document in Documents.OrderBy(static item => item.ViewVersionXid, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ChargeText(document.ViewVersionXid);
                ChargeText(document.Origin.Registry);
                ChargeText(document.Origin.VersionXid);
                ChargeText(document.Origin.Base);
                if (hasOpenUsd && DocumentTreeFormat.Resource(model, FederationSyntax.Xid(document.ViewVersionXid))
                    .Annotations.ModelCompatibleWith == OpenUsdIdentifiers.ModelUri)
                {
                    var format = FederationJson.String(graph.GetCapturedVersionMetadata(document.ViewVersionXid), "format");
                    if (OpenUsdIdentifiers.RequiresNativeValidation(format))
                    {
                        var validate = OpenUsdValidator ?? throw new FederationException(FederationErrorCode.UnsupportedOperation,
                            "Publication of a reserved OpenUSD format requires an explicit native format validator.");
                        budget.CheckObjectBytes(document.Document.Length);
                        var accepted = validate(document.ViewVersionXid, format, document.Document, budget, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!accepted) { throw FederationJson.Invalid("The captured artifact failed native OpenUSD format validation."); }
                    }
                }
                documents.Add(new(document.ViewVersionXid, document.Origin.Registry, document.Origin.VersionXid,
                    document.Origin.Base, Describe(document.Document)));
            }
            var limits = new RegistryJsonLimits
            {
                MaxBytes = budget.Limits.MaxResultBytes,
                MaxDepth = budget.Limits.MaxJsonDepth,
                MaxNodes = (int)Math.Min(int.MaxValue, budget.Limits.MaxWork)
            };
            Dictionary<string, PublicationByteDescriptor>? extensions = null;
            string[]? requiredExtensions = null;
            if (sources is not null && policy is not null && interpretedModel is not null)
            {
                foreach (var source in sources)
                {
                    ChargeAccess(source.Registry);
                    ChargeDescriptor(source.Snapshot);
                }
                ChargeDescriptor(policy);
                ChargeDescriptor(interpretedModel);
                var composition = PublicationComposition.Encode(sources, policy, interpretedModel, limits);
                extensions = new(StringComparer.Ordinal)
                {
                    [PublicationComposition.ExtensionUri] = Describe(FederationDocument.TakeOwnership(composition, "application/json"))
                };
            }
            if (closureGraph is not null)
            {
                // The unvalidated entry points have already rejected projection plans.
                var closure = WotPublicationClosure.Encode(closureGraph, budget, allowProjectionOperator: true, cancellationToken);
                extensions ??= new(StringComparer.Ordinal);
                extensions.Add(WotPublicationClosure.ExtensionUri,
                    Describe(FederationDocument.TakeOwnership(closure, "application/json")));
                var identities = WotPublicationDocumentIdentities.Encode(closureGraph, graph, budget, cancellationToken);
                extensions.Add(WotPublicationClosure.DocumentIdentitiesUri,
                    Describe(FederationDocument.TakeOwnership(identities, "application/json")));
                requiredExtensions = [WotPublicationClosure.ExtensionUri, WotPublicationClosure.DocumentIdentitiesUri];
            }
            if (sourceSnapshot is { } provenance)
            {
                const int minimumEvidenceBytes = 1;
                cancellationToken.ThrowIfCancellationRequested();
                budget.ReserveObject(minimumEvidenceBytes);
                var input = new ProducerSourceSnapshotProvenanceInput(provenance.Source, scope, registry, documents.AsReadOnly());
                var evidence = provenance.Encode(input, budget, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (evidence is null || evidence.Length == 0)
                {
                    throw FederationJson.Invalid("A source-snapshot provenance extension must contain capture evidence.");
                }
                extensions = new(StringComparer.Ordinal)
                {
                    [provenance.ExtensionUri] = Describe(evidence, reservedBytes: minimumEvidenceBytes)
                };
                requiredExtensions = [provenance.ExtensionUri];
            }
            var manifest = PublicationManifest.Create(scope,
                sourceSnapshot is null ? "live-observation" : "source-snapshot", "offline-complete",
                registry, documents, extensions: extensions, requiredExtensions: requiredExtensions, limits: limits);
            if (closureGraph is not null)
            {
                WotPublicationClosure.ValidateManifestGraphNodes(manifest, closureGraph, budget, cancellationToken);
                WotPublicationClosure.ValidateRetainedGraphMetadata(graph, closureGraph, budget, cancellationToken);
            }
            var manifestBytes = manifest.GetExactBytes();
            budget.CheckResultBytes(manifestBytes.Length);
            FederationJson.CountWork(RegistryJson.Parse(manifestBytes, limits).RootElement, budget, cancellationToken);
            var parsedDescriptors = new Dictionary<string, PublicationByteDescriptor>(StringComparer.Ordinal)
            {
                [manifest.Registry.Digest] = manifest.Registry
            };
            foreach (var association in manifest.Documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (parsedDescriptors.TryGetValue(association.Content.Digest, out var existing) &&
                    !PublicationReferenceComparer.DescriptorsEqual(existing, association.Content))
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "Equal content digests selected different prepared object references.");
                }
                parsedDescriptors.TryAdd(association.Content.Digest, association.Content);
            }
            foreach (var recordDescriptor in manifest.Extensions.Values)
            {
                parsedDescriptors.TryAdd(recordDescriptor.Digest, recordDescriptor);
            }
            var objects = retained.OrderBy(static item => item.Key, StringComparer.Ordinal)
                .Select(item => new ProducerPreparedPublicationObject(parsedDescriptors[item.Key], item.Value));
            cancellationToken.ThrowIfCancellationRequested();
            if (closureGraph is not null)
            {
                WotPublicationClosure.RecheckGraphDocumentPolicies(closureGraph, budget, cancellationToken);
            }
            return new ProducerPreparedPublication(manifest, objects);

            void ChargeText(string text)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(text.Length);
                var size = Encoding.UTF8.GetByteCount(text);
                budget.CheckObjectBytes(size);
                budget.ChargeBytes(size);
            }

            void ChargeAccess(PublicationRegistryAccess sourceAccess)
            {
                ChargeText(sourceAccess.Binding);
                ChargeText(sourceAccess.Endpoint);
                foreach (var parameter in sourceAccess.Parameters)
                {
                    ChargeText(parameter.Key);
                    ChargeText(parameter.Value);
                }
            }

            void ChargeDescriptor(PublicationByteDescriptor descriptor)
            {
                ChargeAccess(descriptor.Reference.Registry);
                ChargeText(descriptor.Reference.Version);
                ChargeText(descriptor.Digest);
            }

            PublicationByteDescriptor Describe(FederationDocument document, string? knownDigest = null,
                int reservedBytes = 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.CheckObjectBytes(document.Length);
                if (reservedBytes == 0) { budget.ReserveObject(document.Length); }
                else { budget.ChargeBytes(document.Length - reservedBytes); }
                budget.ChargeWork();
                var digest = knownDigest ?? Hash(document.ExactBytes);
                var key = "sha256:" + digest;
                if (retained.TryGetValue(key, out var prior))
                {
                    budget.ChargeWork(document.Length);
                    if (!prior.ExactBytes.SequenceEqual(document.ExactBytes))
                    {
                        throw new FederationException(FederationErrorCode.IntegrityError,
                            "Different captured bytes produced the same content digest.");
                    }
                }
                else { retained.Add(key, document); }
                var version = RegistryPath.ForVersion(collection.GroupType!, collection.GroupId!,
                    collection.ResourceType!, RegistryId.Parse(digest), RegistryId.Parse("content")).ToXid();
                return new PublicationByteDescriptor(new(access, version), key, document.Length);
            }

            string Hash(ReadOnlySpan<byte> bytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(bytes.Length);
                const int chunkBytes = 64 * 1024;
                if (bytes.Length <= chunkBytes)
                {
                    var smallHash = SHA256.HashData(bytes);
                    cancellationToken.ThrowIfCancellationRequested();
                    return Convert.ToHexString(smallHash).ToLowerInvariant();
                }

                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                while (!bytes.IsEmpty)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = Math.Min(bytes.Length, chunkBytes);
                    hash.AppendData(bytes[..count]);
                    bytes = bytes[count..];
                }
                cancellationToken.ThrowIfCancellationRequested();
                return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
        }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
    }
}
