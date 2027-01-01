// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>A preflighted root and exact, authoring-layer-scoped references. No lookup performs I/O.</summary>
public sealed class OpenUsdComposition
{
    private readonly Dictionary<(string Layer, string Reference), OpenUsdResolvedClosureAsset> _references;

    internal OpenUsdComposition(OpenUsdAcquiredArtifact root,
        Dictionary<(string Layer, string Reference), OpenUsdResolvedClosureAsset> references)
    {
        Root = root;
        _references = references;
    }

    /// <summary>The sole root of the checked Asset Container.</summary>
    public OpenUsdAcquiredArtifact Root { get; }

    /// <summary>Resolves only an inspected reference of the given artifact, preserving package context.</summary>
    public OpenUsdResolvedClosureAsset Resolve(string authoringIdentifier, string authoredReference) =>
        _references.TryGetValue((authoringIdentifier, authoredReference), out var result) ? result :
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The requested OpenUSD reference was not admitted for this authoring layer.");
}

public static partial class OpenUsdDeclaredClosure
{
    /// <summary>Checks an authorized inventory against direct references in authored order before composition.</summary>
    /// <remarks>The inspector must report every direct reference, including runtime arcs and package dependencies,
    /// without following them. The context mapper translates search paths to Group identifiers without I/O.
    /// Use the returned resolver exclusively; never fall back to a filesystem or network resolver.</remarks>
    public static async ValueTask<OpenUsdComposition> PrepareCompositionAsync(string? rootIdentifier,
        IReadOnlyList<OpenUsdAcquiredArtifact> inventory,
        Func<OpenUsdAcquiredArtifact, CancellationToken, ValueTask<IReadOnlyList<string>>> inspect,
        Func<string, string, string?> resolveInContext, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(inspect);
        ArgumentNullException.ThrowIfNull(resolveInContext);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        budget.CheckRemainingObjects(inventory.Count);
        var assets = new Dictionary<string, OpenUsdAcquiredArtifact>(StringComparer.Ordinal);
        var versions = new List<OpenUsdArtifactVersion>();
        foreach (var artifact in inventory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var version = artifact.Version;
            budget.ChargeWork(version.DependsOn.Count);
            version = version with { DependsOn = Array.AsReadOnly(version.DependsOn.ToArray()) };
            if (!version.DependsOnDeclared && version.DependsOn.Count != 0 ||
                !assets.TryAdd(version.AssetIdentifier, artifact with { Version = version }))
            {
                throw FederationJson.Invalid("The captured OpenUSD inventory is inconsistent.");
            }
            versions.Add(version);
        }
        var root = assets[Plan(rootIdentifier, versions, budget, cancellationToken)[0].AssetIdentifier];
        var links = new Dictionary<(string, string), OpenUsdResolvedClosureAsset>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.Version.AssetIdentifier };
        var queue = new Queue<(OpenUsdAcquiredArtifact Artifact, int Depth)>();
        queue.Enqueue((root, 0));
        long retained = 0;
        while (queue.TryDequeue(out var current))
        {
            var artifact = current.Artifact;
            var layer = artifact.Version;
            ChargeAndVerifySuppliedArtifact(artifact, budget, cancellationToken);
            retained += artifact.Document.Length;
            budget.CheckResultBytes(retained);
            if (layer.IsUsdz) { OpenUsdPackageMembers.ValidatePackageStorage(artifact.Document, budget, cancellationToken); }
            var pending = inspect(artifact, cancellationToken);
            var arcs = pending.IsCompletedSuccessfully ? pending.Result :
                await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (arcs is null || layer.DependsOnDeclared && arcs.Count != layer.DependsOn.Count)
            {
                throw FederationJson.Invalid("The inspected OpenUSD references do not match dependson.");
            }
            for (var index = 0; index < arcs.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reference = arcs[index];
                if (string.IsNullOrEmpty(reference)) { throw FederationJson.Invalid("An authored OpenUSD reference is empty."); }
                budget.ChargeWork(1L + reference.Length + layer.AssetIdentifier.Length);
                string identifier;
                try
                {
                    identifier = OpenUsdIdentifiers.ResolveAssetIdentifier(reference, layer.AssetIdentifier,
                        resolveInContext, budget.Limits.MaxObjectBytes, cancellationToken);
                }
                catch (KeyNotFoundException error)
                {
                    throw new FederationException(FederationErrorCode.Unavailable,
                        "The configured context cannot resolve an OpenUSD reference.", innerException: error);
                }
                catch (InvalidDataException error)
                {
                    throw new FederationException(FederationErrorCode.LimitExceeded,
                        "An authored OpenUSD reference exceeds the identifier limit.", innerException: error);
                }
                catch (ArgumentException error)
                {
                    throw new FederationException(FederationErrorCode.InvalidPackage,
                        "An authored OpenUSD reference is invalid.", innerException: error);
                }
                budget.ChargeWork(identifier.Length);
                var bracket = identifier.IndexOf('[');
                var package = bracket > 0 && identifier.EndsWith(']') && assets.ContainsKey(identifier[..bracket]);
                var supplier = package ? identifier[..bracket] : identifier;
                var declared = assets.ContainsKey(identifier) ? identifier : supplier;
                if (layer.DependsOnDeclared && layer.DependsOn[index] != declared)
                {
                    throw FederationJson.Invalid("The authored OpenUSD reference order or target differs from dependson.");
                }
                if (!assets.TryGetValue(supplier, out var target))
                {
                    throw new FederationException(FederationErrorCode.Unavailable,
                        "An authored OpenUSD reference has no captured supplier.");
                }
                var key = (layer.AssetIdentifier, reference);
                if (links.TryGetValue(key, out var prior))
                {
                    if (prior.AssetIdentifier != identifier) { throw FederationJson.Invalid("OpenUSD reference resolution changed."); }
                    continue;
                }
                if (seen.Add(supplier))
                {
                    budget.CheckDepth(current.Depth + 1);
                    queue.Enqueue((target, current.Depth + 1));
                }
                var document = target.Document;
                if (package)
                {
                    document = await OpenUsdPackageMembers.ReadAsync(target, identifier, budget, cancellationToken)
                        .ConfigureAwait(false);
                    retained += document.Length;
                    budget.CheckResultBytes(retained);
                }
                links.Add(key, new(identifier, target, document));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(root, links);
    }
}
