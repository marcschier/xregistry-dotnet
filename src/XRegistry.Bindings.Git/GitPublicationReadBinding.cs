// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using XRegistry.Bindings.Git.Objects;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Bindings.Git;

/// <summary>Reads Publication metadata and exact Version documents from one selected Git commit.</summary>
public sealed class GitPublicationReadBinding : FederationPublicationReadBinding
{
    private readonly DirectoryMapping _mapping;

    private GitPublicationReadBinding(PublicationRegistryAccess access, GitSnapshot snapshot, DirectoryMapping mapping)
        : base(access, mapping, FederationRepresentation.DocumentView)
    {
        CommitId = snapshot.CommitId.ToString();
        _mapping = mapping;
    }

    /// <summary>The verified commit selected for this binding session.</summary>
    public string CommitId { get; }

    /// <summary>Fetches the selected Git reference using caller-supplied transport and trust settings.</summary>
    public static async ValueTask<GitPublicationReadBinding> OpenAsync(PublicationRegistryAccess access,
        GitFetchOptions? options = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        var selection = Select(access, cancellationToken);
        options ??= new GitFetchOptions { RootPath = selection.RootPath };
        options.Validate();
        if (!string.Equals(options.RootPath, selection.RootPath, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Git trust settings select a different Registry root.");
        }

        GitSnapshot snapshot;
        try
        {
            snapshot = await GitSmartHttpClient.FetchAsync(selection.Repository, selection.Revision,
                options, cancellationToken).ConfigureAwait(false);
        }
        catch (GitDataException exception)
        {
            throw GitBindingErrors.Convert(exception, "The selected Git reference could not be acquired.");
        }
        return await OpenSelectedAsync(selection, snapshot, options.TrustedRegistryRootSha256,
            budget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a caller-acquired snapshot for the selected Git access.</summary>
    /// <remarks>
    /// The caller is responsible for acquiring the requested ref and authorizing the repository.
    /// SHA-1 snapshots also require an independent SHA-256 commitment to the selected registry.json.
    /// </remarks>
    public static ValueTask<GitPublicationReadBinding> OpenSnapshotAsync(PublicationRegistryAccess access,
        GitSnapshot snapshot, string? trustedRegistryRootSha256 = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var selection = Select(access, cancellationToken);
        return OpenSelectedAsync(selection, snapshot, trustedRegistryRootSha256, budget, cancellationToken);
    }

    /// <inheritdoc />
    protected override ValueTask DisposeSourceAsync() => _mapping.DisposeAsync();

    private static async ValueTask<GitPublicationReadBinding> OpenSelectedAsync(Selection selection,
        GitSnapshot snapshot, string? trustedRegistryRootSha256, FederationReadBudget? budget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (selection.Revision.Length is 40 or 64 && selection.Revision.All(char.IsAsciiHexDigit) &&
            !string.Equals(selection.Revision, snapshot.CommitId.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The selected Git object ID is not the acquired commit.");
        }
        if (trustedRegistryRootSha256 is not null &&
            (trustedRegistryRootSha256.Length != 64 ||
                !trustedRegistryRootSha256.All(static value => char.IsAsciiDigit(value) || value is >= 'a' and <= 'f')))
        {
            throw new ArgumentException("A trusted root commitment must be a lowercase SHA-256 digest.",
                nameof(trustedRegistryRootSha256));
        }
        if (snapshot.CommitId.Algorithm == GitHashAlgorithm.Sha1 && trustedRegistryRootSha256 is null)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "A SHA-1 Git snapshot requires an independently trusted Registry-root SHA-256.");
        }
        if (trustedRegistryRootSha256 is not null)
        {
            try
            {
                var path = selection.RootPath.Length == 0 ? "registry.json" : selection.RootPath + "/registry.json";
                var root = snapshot.ReadBlob(path, cancellationToken);
                var digest = Convert.ToHexString(SHA256.HashData(root.Content)).ToLowerInvariant();
                if (!string.Equals(digest, trustedRegistryRootSha256, StringComparison.Ordinal))
                {
                    throw new FederationException(FederationErrorCode.IntegrityError,
                        "The selected Git Registry root does not match the caller's independent commitment.");
                }
            }
            catch (GitDataException exception)
            {
                throw GitBindingErrors.Convert(exception, "The selected Git Registry root could not be checked.");
            }
        }

        var reader = new GitDocumentTreeReader(snapshot, selection.Repository, selection.RootPath, selection.Revision);
        var mapping = await DirectoryMapping.OpenAsync(reader, budget, cancellationToken).ConfigureAwait(false);
        return new(selection.Access, snapshot, mapping);
    }

    private static Selection Select(PublicationRegistryAccess access, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(access.Binding, "git", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedBinding,
                "The selected publication access is not a Git binding.");
        }
        var parameters = new ReadOnlyDictionary<string, string>(access.Parameters.ToDictionary(
            static parameter => parameter.Key, static parameter => parameter.Value, StringComparer.Ordinal));
        if (parameters.Keys.Any(name => !CatalogBindingSyntax.IsParameterSupported("git", name)))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The Git publication binding does not interpret the selected parameter.");
        }
        var selected = new PublicationRegistryAccess(access.Binding, access.Endpoint, parameters);
        var advertisedParameters = new JsonObject();
        foreach (var parameter in parameters) { advertisedParameters[parameter.Key] = parameter.Value; }
        try
        {
            var advertisement = new JsonObject
            {
                ["binding"] = selected.Binding,
                ["endpoint"] = selected.Endpoint,
                ["parameters"] = advertisedParameters
            };
            RegistryDomainRules.ValidateCatalogAdvertisement(
                RegistryJson.Parse(advertisement.ToJsonString()).RootElement, cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected Git publication access is invalid.", exception.Diagnostic.Code, exception);
        }
        var revision = parameters["revision"];
        var rootPath = parameters.TryGetValue("path", out var path) ? path : "xregistry";
        GitBindingSyntax.ValidateRevision(revision);
        GitBindingSyntax.ValidateRootPath(rootPath);
        return new(selected, new Uri(selected.Endpoint, UriKind.Absolute), revision, rootPath);
    }

    private sealed record Selection(PublicationRegistryAccess Access, Uri Repository, string Revision, string RootPath);
}
