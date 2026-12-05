// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Bindings.File;

/// <summary>Reads Publication metadata and exact Version documents from one selected File Registry.</summary>
public sealed class FilePublicationReadBinding : FederationPublicationReadBinding
{
    private readonly FileRegistrySource _source;

    private FilePublicationReadBinding(PublicationRegistryAccess access, FileRegistrySource source)
        : base(access, source, FederationRepresentation.DocumentView) => _source = source;

    /// <summary>Opens the selected File Registry within a caller-authorized local boundary.</summary>
    public static async ValueTask<FilePublicationReadBinding> OpenAsync(PublicationRegistryAccess access,
        Uri authorizedRoot, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        ArgumentNullException.ThrowIfNull(authorizedRoot);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(access.Binding, "file", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedBinding,
                "The selected publication access is not a File binding.");
        }

        var parameters = new ReadOnlyDictionary<string, string>(access.Parameters.ToDictionary(
            static parameter => parameter.Key, static parameter => parameter.Value, StringComparer.Ordinal));
        var selected = new PublicationRegistryAccess(access.Binding, access.Endpoint, parameters);
        if (parameters.Keys.Any(name => !CatalogBindingSyntax.IsParameterSupported(selected.Binding, name)))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The File publication binding does not interpret the selected parameter.");
        }
        var advertisedParameters = new JsonObject();
        foreach (var parameter in parameters)
        {
            advertisedParameters[parameter.Key] = parameter.Value;
        }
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
                "The selected File publication access is invalid.", exception.Diagnostic.Code, exception);
        }

        var source = await FileRegistrySource.OpenAsync(selected.Endpoint, parameters["layout"],
            parameters.TryGetValue("reference", out var reference) ? reference : null,
            authorizedRoot, budget, cancellationToken).ConfigureAwait(false);
        return new(selected, source);
    }

    /// <inheritdoc />
    protected override ValueTask DisposeSourceAsync() => _source.DisposeAsync();
}
