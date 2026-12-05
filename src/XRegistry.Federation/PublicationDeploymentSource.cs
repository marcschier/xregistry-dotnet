// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Publication;

namespace XRegistry.Federation;

internal static class PublicationDeploymentSource
{
    internal static async ValueTask<HttpsDeploymentSyncItem> PrepareAsync(PublicationOpenedSnapshot snapshot,
        RegistryPath sourceVersion, RegistryPath destinationVersion, string mappingId, IReadOnlyList<string> selectedFields,
        Func<DeploymentPublicationPin, RegistryPath, CancellationToken, ValueTask<bool>> authorizeRedistribution,
        bool continuityVerified, bool independentlyNew, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(selectedFields);
        ArgumentNullException.ThrowIfNull(authorizeRedistribution);
        if (sourceVersion is not { Kind: RegistryPathKind.Version, IsDetails: false } ||
            destinationVersion is not { Kind: RegistryPathKind.Version, IsDetails: false })
        {
            throw new ArgumentException("Publication deployment requires exact source and destination Version XIDs.");
        }
        var pin = new DeploymentPublicationPin(snapshot.OpenRecord, sourceVersion);
        await RequireRedistributionAsync(cancellationToken).ConfigureAwait(false);
        var budget = new FederationReadBudget();
        var registry = CapturedRegistryReadSource.FromPublicationMetadata(snapshot, null, budget, cancellationToken);
        var selected = await registry.ReadAsync(new(FederationOperation.Entity, sourceVersion.ToXid()), cancellationToken)
            .ConfigureAwait(false);
        var definition = registry.Model.Groups[sourceVersion.GroupType!].Resources[sourceVersion.ResourceType!];
        var metadata = selected.Metadata.GetProperty("entity");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in selectedFields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DeploymentVersionFields.IsWritable(definition, name, DeploymentMode.Create) ||
                !fields.TryAdd(name, metadata.TryGetProperty(name, out var value) ? value.Clone() : default))
            {
                throw new RegistryException(new("validation_error", "/fields", "The source selection includes an unsupported or repeated Version field."));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        budget.ChargeWork(1L + selected.SelectedXid.Length);
        var association = snapshot.Manifest.FindDocument(selected.SelectedXid);
        if (definition.HasDocument != (association is not null))
        {
            throw new FederationException(FederationErrorCode.Unavailable,
                "The pinned Publication cannot supply the selected Version's Document.");
        }
        DeploymentDescriptor? descriptor = null;
        if (association is not null)
        {
            if (association.Content.Size > budget.Limits.MaxObjectBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The selected Publication Document exceeds its byte budget.");
            }
            var mediaType = metadata.TryGetProperty("contenttype", out var media) && media.ValueKind != JsonValueKind.Null
                ? FederationJson.String(metadata, "contenttype", allowEmpty: false) : null;
            descriptor = new((ulong)association.Content.Size, association.Content.Digest, mediaType);
            DeploymentRequest.ValidateDescriptor(descriptor);
        }
        await RequireSourceAccessAsync(cancellationToken, reauthorizeRedistribution: false).ConfigureAwait(false);
        return new(mappingId, destinationVersion, new(descriptor, fields), association is null ? null : OpenDocumentAsync,
            continuityVerified, independentlyNew)
        {
            PublicationSource = pin,
            AuthorizeSource = token => RequireSourceAccessAsync(token, reauthorizeRedistribution: true)
        };

        ValueTask RequireRedistributionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return DeploymentRedistribution.RequireAsync(authorizeRedistribution(pin, destinationVersion, token),
                "Publication redistribution to this destination is not authorized.", token);
        }

        async ValueTask<Stream> OpenDocumentAsync(CancellationToken token)
        {
            await RequireSourceAccessAsync(token, reauthorizeRedistribution: true).ConfigureAwait(false);
            byte[] bytes;
            try { bytes = await snapshot.ReadDocumentAsync(association!.ViewVersion, token).ConfigureAwait(false); }
            catch (PublicationException exception) when (exception.Code == "policy_denied")
            {
                throw SourceDenied(exception);
            }
            registry.ValidateSelectedPublicationDocument(selected.SelectedXid, bytes, token);
            await RequireSourceAccessAsync(token, reauthorizeRedistribution: false).ConfigureAwait(false);
            return new MemoryStream(bytes, writable: false);
        }

        async ValueTask RequireSourceAccessAsync(CancellationToken token, bool reauthorizeRedistribution)
        {
            if (reauthorizeRedistribution) { await RequireRedistributionAsync(token).ConfigureAwait(false); }
            registry.CheckRetainedContextPolicy(token);
            try
            {
                if (association is not null) { snapshot.CheckRetainedDocumentPolicy(association.ViewVersion, token); }
            }
            catch (PublicationException exception) when (exception.Code == "policy_denied")
            {
                throw SourceDenied(exception);
            }
        }

        static FederationException SourceDenied(PublicationException exception) =>
            new(FederationErrorCode.PolicyDenied, "The selected Publication Document is no longer authorized for deployment.",
                innerException: exception);
    }
}
