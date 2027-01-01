// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>One selected catalog-description Version and advertisement, separate from the described Registry and its Versions.</summary>
public sealed class FederationCatalogOrigin
{
    internal FederationCatalogOrigin(NativeRegistryContext catalogContext, string descriptionVersionXid,
        CatalogAdvertisement advertisement, string credentialStamp = "")
    {
        CatalogContext = catalogContext;
        DescriptionVersionXid = descriptionVersionXid;
        Advertisement = advertisement;
        CredentialStamp = credentialStamp;
    }

    /// <summary>The catalog's own selected access context and revision, not the described Registry's revision.</summary>
    public NativeRegistryContext CatalogContext { get; }
    /// <summary>The exact catalog-relative Version XID of the selected description.</summary>
    public string DescriptionVersionXid { get; }
    /// <summary>The exact chosen advertisement, retaining explicit parameters, original order and implicit-HTTP provenance.</summary>
    public CatalogAdvertisement Advertisement { get; }
    internal string CredentialStamp { get; }
}

/// <summary>Opens one explicitly selected catalog-description Version through caller-authorized binding acquisition.</summary>
public static class CatalogSourceSelection
{
    /// <summary>Selects one entry in a named Category by its default Version's labels before opening a target.</summary>
    /// <remarks>The catalog source owns page traversal, authorization and visibility. Use its shared budget.
    /// The explicit description Version, when supplied, changes the advertisement, not the label comparison.</remarks>
    public static async ValueTask<FederationSourceLease> OpenByLabelAsync(IFederationReadSource catalog,
        string collectionXid, FederationLabelSelector selector, AdvertisementSelectionOptions selection,
        Func<CatalogAdvertisement, FederationReadBudget, CancellationToken, ValueTask<FederationSourceLease>> acquire,
        string? descriptionVersion = null, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(selector);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(acquire);
        cancellationToken.ThrowIfCancellationRequested();
        var request = new FederationReadRequest(FederationOperation.Collection, collectionXid, selector);
        if (request.Parts is not ["categories", _, "registries"] ||
            descriptionVersion is not null && (!FederationSyntax.Id(descriptionVersion) || descriptionVersion is "null" or "request"))
        {
            throw FederationJson.Invalid("Expected a Category's registries collection and a valid description Version ID.");
        }
        budget ??= new();
        var context = catalog.Context;
        if (catalog.Model is not { } model ||
            DocumentTreeFormat.Group(model, request.Parts).Singular != "category" ||
            DocumentTreeFormat.Resource(model, request.Parts) is not { Singular: "registry", HasDocument: false })
        {
            throw FederationJson.Invalid("Catalog selection requires a metadata-only registry Resource in the Category model.");
        }
        var selected = await ReadAsync(request).ConfigureAwait(false);
        var parts = FederationSyntax.Xid(selected.SelectedXid);
        if (parts.Length != 4 || !parts.AsSpan(0, 3).SequenceEqual(request.Parts))
        {
            throw FederationJson.Invalid("The selected entry is outside the requested Category.");
        }
        var resource = Entity(selected);
        var meta = resource.TryGetProperty("meta", out var embeddedMeta) ? embeddedMeta :
            Entity(await ReadAsync(new(FederationOperation.Entity, selected.SelectedXid + "/meta")).ConfigureAwait(false));
        FederationJson.RequireObject(meta);
        if (!FederationSyntax.SameXid(FederationJson.String(meta, "xid"), selected.SelectedXid + "/meta"))
        {
            throw FederationJson.Invalid("Catalog Meta does not belong to the selected entry.");
        }
        if (meta.TryGetProperty("xref", out _))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "A catalog alias does not expose Versions in document view.", "cannot_doc_xref");
        }
        var version = descriptionVersion ?? FederationJson.String(meta, "defaultversionid");
        if (!FederationSyntax.Id(version) || version is "null" or "request")
        {
            throw FederationJson.Invalid("The catalog entry does not have a valid default Version.");
        }
        var versionXid = selected.SelectedXid + "/versions/" + Uri.EscapeDataString(version);
        var metadata = resource.TryGetProperty("versions", out var versions) && versions.ValueKind == JsonValueKind.Object &&
            versions.TryGetProperty(version, out var embeddedVersion) ? embeddedVersion :
            Entity(await ReadAsync(new(FederationOperation.Entity, versionXid)).ConfigureAwait(false));
        FederationJson.RequireObject(metadata);
        if (descriptionVersion is null &&
            !selector.Matches(metadata.TryGetProperty("labels", out var labels) ? labels : default, budget, cancellationToken))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The default catalog description no longer matches the selector.");
        }
        var description = CatalogDescription.Parse(System.Text.Encoding.UTF8.GetBytes(metadata.GetRawText()), budget, cancellationToken);
        return await OpenAsync(description, context, versionXid, selection, acquire, budget, cancellationToken).ConfigureAwait(false);

        async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest read)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var result = await catalog.ReadAsync(read, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Context != context || catalog.Context != context || !ReferenceEquals(catalog.Model, model) ||
                read.Operation == FederationOperation.Entity && !FederationSyntax.SameXid(result.SelectedXid, read.Target))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The catalog changed while selecting the description Version.");
            }
            return result;
        }

        static JsonElement Entity(FederationReadResult result)
        {
            FederationJson.RequireObject(result.Metadata);
            var entity = FederationJson.Required(result.Metadata, "entity");
            FederationJson.RequireObject(entity);
            if (!FederationSyntax.SameXid(FederationJson.String(entity, "xid"), result.SelectedXid))
            {
                throw FederationJson.Invalid("Catalog metadata does not identify the selected entity.");
            }
            return entity;
        }
    }

    /// <summary>Selects once, opens once and retains catalog provenance on every detached result without rewriting Core metadata.</summary>
    /// <remarks>
    /// The description must already have been read under the supplied catalog context. This operation does not crawl a catalog,
    /// repeat producer-owned composition, resolve descriptive relationships, or acquire the catalog itself.
    /// The caller's acquisition function owns destination authorization, credentials, deadlines and use of the supplied shared budget.
    /// It transfers ownership only when it returns a lease; a failure after that point disposes the acquired lease.
    /// </remarks>
    public static async ValueTask<FederationSourceLease> OpenAsync(CatalogDescription description,
        NativeRegistryContext catalogContext, string descriptionVersionXid, AdvertisementSelectionOptions selection,
        Func<CatalogAdvertisement, FederationReadBudget, CancellationToken, ValueTask<FederationSourceLease>> acquire,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(description);
        ArgumentNullException.ThrowIfNull(catalogContext);
        ArgumentNullException.ThrowIfNull(descriptionVersionXid);
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(acquire);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var parts = FederationSyntax.Xid(descriptionVersionXid);
        if (parts.Length != 6 || parts[0] != "categories" || parts[2] != "registries" ||
            FederationJson.String(description.Data, "versionid") != parts[5] ||
            description.Data.TryGetProperty("xid", out var xid) &&
                (xid.ValueKind != JsonValueKind.String || !FederationSyntax.SameXid(xid.GetString()!, descriptionVersionXid)))
        {
            throw FederationJson.Invalid("The selected catalog-description Version does not match its retained XID.");
        }
        var hops = 1;
        budget.CheckHops(hops);
        for (var ancestor = catalogContext.CatalogOrigin; ancestor is not null; ancestor = ancestor.CatalogContext.CatalogOrigin)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.CheckHops(++hops);
        }
        budget.ChargeWork(description.Advertisements.Count + 1L);
        var observedIdentity = CheckObservations(description, catalogContext, descriptionVersionXid, selection,
            budget, cancellationToken);
        var advertisement = description.Select(selection, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CheckDiscoveryCycle(catalogContext, descriptionVersionXid, advertisement, budget, cancellationToken);
        budget.ChargeSource();
        var lease = await acquire(advertisement, budget, cancellationToken).ConfigureAwait(false)
            ?? throw FederationJson.Invalid("The selected binding did not return an acquired source.");
        var transferred = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = lease.Source;
            var context = source.Context;
            if (context.Binding != advertisement.Name || !SameEndpoint(advertisement, context.Source))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The acquired source does not describe the selected binding and Registry locator.");
            }
            if (advertisement.Name == "git" && !MatchesGitSelection(advertisement.Parameters, context))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The acquired Git source does not retain the selected revision, mapping path, and immutable commit.");
            }
            if (advertisement.Name == "file" &&
                context.FileOrigin?.Layout != FederationJson.String(advertisement.Parameters, "layout"))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The acquired File source does not retain the selected layout.");
            }
            if ((advertisement.Name == "oci" || (advertisement.Name == "file" && context.FileOrigin?.Layout == "oci-layout")) &&
                !MatchesOciSelection(advertisement.Parameters, context))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The acquired OCI source does not retain the selected reference and immutable root digest.");
            }
            if (source.Model is not { } model)
            {
                throw new FederationException(FederationErrorCode.UnsupportedOperation,
                    "Catalog acquisition must establish the described Registry's effective model.");
            }
            var expected = description.RegistryUri ?? selection.ExpectedRegistryUri;
            var reported = FederationSyntax.RegistryIdentity(context.RegistryUri);
            if (expected is not null && reported is null && !context.RootIdentityChecked)
            {
                budget.ChargeRequest();
                var root = await source.ReadAsync(new(FederationOperation.Entity, "/"), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (root.Context != context || root.SelectedXid != "/")
                {
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The identity read did not use the selected Registry root.");
                }
                var entity = root.Metadata;
                FederationJson.RequireObject(entity);
                reported = FederationSyntax.RegistryIdentity(entity.TryGetProperty("entity", out var nested) ? nested : entity);
            }
            var verified = context with { RegistryUri = reported };
            verified.CheckIdentity(expected);
            if (observedIdentity is not null && reported is not null && reported != observedIdentity)
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "The selected Registry conflicts with a previous observation for this description.");
            }
            var origin = new FederationCatalogOrigin(catalogContext, descriptionVersionXid, advertisement, lease.CredentialStamp);
            var wrapped = new SelectedSource(source, context, model, verified with { CatalogOrigin = origin });
            var result = new FederationSourceLease(wrapped, lease.DisposeAsync, lease.CredentialStamp);
            transferred = true;
            return result;
        }
        finally
        {
            if (!transferred)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void CheckDiscoveryCycle(NativeRegistryContext catalog, string xid, CatalogAdvertisement selected,
        FederationReadBudget budget, CancellationToken token)
    {
        if (catalog.CatalogOrigin is not { } current) { return; }
        for (var edge = current; edge is not null; edge = edge.CatalogContext.CatalogOrigin)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            var previous = edge.CatalogContext;
            var route = edge.Advertisement;
            if (previous.Binding != catalog.Binding || previous.Revision != catalog.Revision ||
                previous.RootPath != catalog.RootPath || previous.RootSha256 != catalog.RootSha256 ||
                previous.FileOrigin != catalog.FileOrigin || !FederationSyntax.SameXid(edge.DescriptionVersionXid, xid) ||
                route.Name != selected.Name || route.Via != selected.Via ||
                !SameEndpoint(selected, route.Endpoint) ||
                !FederationJson.EqualBounded(route.Parameters, selected.Parameters, budget, token))
            {
                continue;
            }
            // One broker or UA endpoint can serve several catalog roots and authorization views.
            if (!SameEndpoint(current.Advertisement, previous.Source) ||
                current.CredentialStamp != (previous.CatalogOrigin?.CredentialStamp ?? ""))
            {
                continue;
            }
            if (previous.CatalogOrigin is { } prior)
            {
                if (prior.Advertisement.Via != current.Advertisement.Via ||
                    !FederationJson.EqualBounded(prior.Advertisement.Parameters, current.Advertisement.Parameters, budget, token))
                {
                    continue;
                }
            }
            else if (catalog.Binding is "mqtt" or "opcua" || current.Advertisement.Via is not null)
            {
                continue;
            }
            throw new FederationException(FederationErrorCode.LimitExceeded,
                "Catalog discovery repeated a selected description and route in the same source context.", "discovery_cycle");
        }
    }

    private static string? CheckObservations(CatalogDescription description, NativeRegistryContext catalog,
        string versionXid, AdvertisementSelectionOptions options, FederationReadBudget budget, CancellationToken token)
    {
        string? identity = null;
        foreach (var target in options.ObservedTargets)
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (target.CatalogOrigin is not { } origin || origin.CatalogContext != catalog ||
                !FederationSyntax.SameXid(origin.DescriptionVersionXid, versionXid) || target.RegistryUri is null)
            {
                continue;
            }
            var ad = origin.Advertisement;
            if (ad.IsImplicit ? ad.Endpoint != description.XregUrl :
                ad.OriginalIndex >= description.Advertisements.Count ||
                !FederationJson.EqualBounded(ad.Data, description.Advertisements[ad.OriginalIndex].Data, budget, token))
            {
                continue;
            }
            var observed = FederationSyntax.RegistryIdentity(target.RegistryUri);
            if (identity is not null && identity != observed ||
                description.RegistryUri is { } declared && declared != observed ||
                options.ExpectedRegistryUri is { } expected && expected != observed)
            {
                throw new FederationException(FederationErrorCode.IntegrityError,
                    "Existing observations identify different Registries for the selected catalog description.");
            }
            identity = observed;
        }
        return identity;
    }

    private static bool MatchesGitSelection(JsonElement parameters, NativeRegistryContext context)
    {
        var revision = FederationJson.String(parameters, "revision");
        var path = parameters.TryGetProperty("path", out _) ? FederationJson.String(parameters, "path", true) : "xregistry";
        return context.IsImmutable && context.Revision is { Length: 40 or 64 } commit && commit.All(char.IsAsciiHexDigit) &&
            string.Equals(context.RequestedRevision, revision,
                revision.StartsWith("refs/", StringComparison.Ordinal) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            string.Equals(context.RootPath, path, StringComparison.Ordinal);
    }

    private static bool MatchesOciSelection(JsonElement parameters, NativeRegistryContext context)
    {
        var reference = FederationJson.String(parameters, "reference");
        return context.IsImmutable && context.RequestedRevision == reference &&
            context.Revision is { Length: 71 } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
            digest.AsSpan(7).IndexOfAnyExcept("0123456789abcdef".AsSpan()) < 0 &&
            (!reference.StartsWith("sha256:", StringComparison.Ordinal) || reference == digest);
    }

    private static bool SameEndpoint(CatalogAdvertisement advertisement, string actual)
    {
        if (advertisement.Name is not ("http" or "file" or "git" or "oci"))
        {
            return advertisement.Endpoint == actual;
        }
        var expectedUri = FederationJson.AbsoluteUri(advertisement.Name == "file"
            ? Models.RegistryDomainRules.CatalogUriSyntaxText(advertisement.Endpoint) : advertisement.Endpoint);
        var actualUri = FederationJson.AbsoluteUri(actual);
        if (actualUri.Query.Length != 0 || actualUri.Fragment.Length != 0)
        {
            return false;
        }
        if (advertisement.Name is "http" or "file")
        {
            if (!expectedUri.AbsoluteUri.EndsWith('/')) { expectedUri = new Uri(expectedUri.AbsoluteUri + "/", UriKind.Absolute); }
            if (!actualUri.AbsoluteUri.EndsWith('/')) { actualUri = new Uri(actualUri.AbsoluteUri + "/", UriKind.Absolute); }
        }
        return expectedUri.Equals(actualUri) &&
            (!(DocumentUriReference.ReinterpretsIpv4Host(advertisement.Endpoint, expectedUri) ||
               DocumentUriReference.ReinterpretsIpv4Host(actual, actualUri)) ||
             DocumentUriReference.SameAuthoredIpv4Host(advertisement.Endpoint, actual));
    }

    private sealed class SelectedSource : IFederationReadSource
    {
        private readonly IFederationReadSource _source;
        private readonly NativeRegistryContext _sourceContext;
        private readonly NativeRegistryContext _context;
        private readonly RegistryModel _model;
        private readonly FederationResolutionOwner _owner;

        internal SelectedSource(IFederationReadSource source, NativeRegistryContext sourceContext, RegistryModel model,
            NativeRegistryContext selected)
        {
            _source = source;
            _sourceContext = sourceContext;
            _context = selected;
            _model = model;
            _owner = FederationCapabilities.GetResolutionOwner(source.Capabilities);
            CheckContext();
        }

        public NativeRegistryContext Context { get { CheckContext(); return _context; } }
        public JsonElement Capabilities { get { CheckContext(); return _source.Capabilities; } }
        public RegistryModel Model { get { CheckContext(); return _model; } }

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();
            CheckContext();
            _context.CheckIdentity(request.ExpectedRegistryUri);
            var result = await _source.ReadAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            CheckContext();
            if (result.Context != _sourceContext)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The selected binding returned a different source capture.");
            }
            return result.Document is { } document ? FederationReadResult.FromDocument(result.SelectedXid, _context, document) :
                result.ExternalDocument.ValueKind != JsonValueKind.Undefined
                    ? FederationReadResult.FromExternalDocument(result.SelectedXid, _context, result.ExternalDocument)
                    : FederationReadResult.FromMetadata(result.SelectedXid, _context, result.Metadata);
        }

        private void CheckContext()
        {
            if (_source.Context != _sourceContext || !ReferenceEquals(_source.Model, _model) ||
                FederationCapabilities.GetResolutionOwner(_source.Capabilities) != _owner)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The selected Registry capture, model or resolution owner changed after catalog acquisition.");
            }
        }
    }
}
