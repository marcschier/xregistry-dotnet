// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using XRegistry.Client;
using XRegistry.Models;
using XRegistry.Publication;

namespace XRegistry.Federation;

/// <summary>Reads publication channels and exact Version documents from one selected HTTP Registry.</summary>
public sealed class HttpPublicationReadBinding : FederationPublicationReadBinding
{
    private static readonly IReadOnlyDictionary<string, string> EmptyParameters =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    private readonly HttpFederationReadSource _source;

    private HttpPublicationReadBinding(PublicationRegistryAccess access, HttpFederationReadSource source)
        : base(access, source, FederationRepresentation.ApiView)
    {
        _source = source;
    }

    /// <summary>Opens a caller-authorized HTTP Registry using finite transport and read budgets.</summary>
    /// <remarks>The returned binding owns its HTTP source. A budget may be shared across binding sessions.</remarks>
    public static async ValueTask<HttpPublicationReadBinding> OpenAsync(PublicationRegistryAccess access,
        XRegistryHttpClientOptions? transportOptions = null, HttpFederationReadOptions? options = null,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(access.Parameters);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(access.Binding, "http", StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.UnsupportedBinding,
                "The selected publication access is not an HTTP binding.");
        }
        if (access.Parameters.Count != 0)
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "The HTTP publication binding does not interpret access parameters.");
        }

        try
        {
            var advertisement = new JsonObject
            {
                ["binding"] = access.Binding,
                ["endpoint"] = access.Endpoint
            };
            RegistryDomainRules.ValidateCatalogAdvertisement(
                RegistryJson.Parse(advertisement.ToJsonString()).RootElement, cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw new FederationException(FederationErrorCode.InvalidPackage,
                "The selected HTTP publication access is invalid.", exception.Diagnostic.Code, exception);
        }

        var selected = new PublicationRegistryAccess(access.Binding, access.Endpoint, EmptyParameters);
        var root = new Uri(selected.Endpoint, UriKind.Absolute);
        var source = budget is null
            ? await HttpFederationReadSource.OpenAsync(root, transportOptions, options, cancellationToken)
                .ConfigureAwait(false)
            : await HttpFederationReadSource.OpenAsync(root, transportOptions, options, budget, cancellationToken)
                .ConfigureAwait(false);
        return new(selected, source);
    }

    /// <inheritdoc />
    protected override ValueTask DisposeSourceAsync()
    {
        _source.Dispose();
        return ValueTask.CompletedTask;
    }
}
