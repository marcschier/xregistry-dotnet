// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Bindings.Oci;

/// <summary>Reads Publication metadata and exact Version documents from one OCI Distribution snapshot.</summary>
public sealed class OciPublicationReadBinding : FederationPublicationReadBinding
{
    private readonly OciSnapshot _snapshot;

    private OciPublicationReadBinding(PublicationRegistryAccess access, OciSnapshot snapshot)
        : base(access, snapshot, FederationRepresentation.DocumentView) => _snapshot = snapshot;

    /// <summary>The verified immutable root digest selected for this binding session.</summary>
    public string RootDigest => _snapshot.RootDigest;

    /// <summary>Opens a selected reference using a caller-authorized, caller-owned Distribution transport.</summary>
    public static async ValueTask<OciPublicationReadBinding> OpenAsync(PublicationRegistryAccess access,
        OciDistributionClient transport, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        ArgumentNullException.ThrowIfNull(transport);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(access.Binding, "oci", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedBinding,
                "The selected publication access is not an OCI binding.");
        }

        var parameters = new ReadOnlyDictionary<string, string>(access.Parameters.ToDictionary(
            static parameter => parameter.Key, static parameter => parameter.Value, StringComparer.Ordinal));
        if (parameters.Keys.Any(name => name != "reference"))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The OCI publication binding does not interpret the selected parameter.");
        }
        if (!parameters.TryGetValue("reference", out var reference) || string.IsNullOrEmpty(reference))
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The OCI publication binding requires an explicit reference.");
        }
        var selected = new PublicationRegistryAccess(access.Binding, access.Endpoint, parameters);
        try
        {
            var advertisement = new JsonObject
            {
                ["binding"] = selected.Binding,
                ["endpoint"] = selected.Endpoint,
                ["parameters"] = new JsonObject { ["reference"] = reference }
            };
            RegistryDomainRules.ValidateCatalogAdvertisement(
                RegistryJson.Parse(advertisement.ToJsonString()).RootElement, cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected OCI publication access is invalid.", exception.Diagnostic.Code, exception);
        }
        var repository = OciRepository.Parse(selected.Endpoint);
        _ = new OciSelectedReference(repository, reference);
        if (!string.Equals(selected.Endpoint, transport.Repository.Endpoint, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The Distribution transport does not match the selected OCI repository.");
        }

        var snapshot = await OciSnapshot.OpenAsync(transport, reference, budget, cancellationToken).ConfigureAwait(false);
        return new(selected, snapshot);
    }

    /// <inheritdoc />
    protected override ValueTask DisposeSourceAsync() => _snapshot.DisposeAsync();
}
