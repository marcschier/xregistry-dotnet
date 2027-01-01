// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Frozen;
using System.Numerics;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>A caller's decision about an advertisement before endpoint access.</summary>
public enum AdvertisementAccess
{
    /// <summary>The candidate may participate in selection.</summary>
    Allow,
    /// <summary>Exclude this candidate as permitted by the caller's selection policy.</summary>
    Exclude,
    /// <summary>Deny access to this candidate. An explicitly selected denial ends selection.</summary>
    Deny,
}

/// <summary>Explicit caller choices applied before advertisement priority.</summary>
public sealed class AdvertisementSelectionOptions
{
    /// <summary>Snapshots supported names and optional caller choices. Names are case-sensitive.</summary>
    public AdvertisementSelectionOptions(IEnumerable<string> supportedProfiles, string? profileName = null,
        int? originalIndex = null, Func<CatalogAdvertisement, AdvertisementAccess>? accessPolicy = null,
        string? expectedRegistryUri = null, IReadOnlyList<NativeRegistryContext>? observedTargets = null)
    {
        ArgumentNullException.ThrowIfNull(supportedProfiles);
        ArgumentOutOfRangeException.ThrowIfNegative(originalIndex ?? 0);
        SupportedProfiles = supportedProfiles.ToFrozenSet(StringComparer.Ordinal);
        ProfileName = profileName;
        OriginalIndex = originalIndex;
        AccessPolicy = accessPolicy;
        ExpectedRegistryUri = FederationSyntax.RegistryIdentity(expectedRegistryUri);
        ObservedTargets = observedTargets is null ? [] : Array.AsReadOnly(observedTargets.ToArray());
    }

    /// <summary>The exact implemented profile names, not names inferred from URI schemes.</summary>
    public IReadOnlySet<string> SupportedProfiles { get; }
    /// <summary>An optional exact profile choice.</summary>
    public string? ProfileName { get; }
    /// <summary>An optional original array position; the implicit HTTP position is the array length.</summary>
    public int? OriginalIndex { get; }
    /// <summary>Caller policy, evaluated before endpoint access.</summary>
    public Func<CatalogAdvertisement, AdvertisementAccess>? AccessPolicy { get; }
    /// <summary>Optional logical Registry identity to reconcile with the selected description before acquisition.</summary>
    public string? ExpectedRegistryUri { get; }
    /// <summary>Prior target observations for catalog acquisition. Only the same catalog context, description
    /// Version and unchanged advertisement participate. These observations do not confer access.</summary>
    public IReadOnlyList<NativeRegistryContext> ObservedTargets { get; }
}

/// <summary>A detached access advertisement, preserving spelling, order, and explicit parameters.</summary>
public sealed class CatalogAdvertisement
{
    internal CatalogAdvertisement(JsonElement data, int index, bool isImplicit)
    {
        Name = data.GetProperty("binding").GetString()!;
        Endpoint = data.GetProperty("endpoint").GetString()!;
        Via = data.TryGetProperty("via", out var via) ? via.GetString() : null;
        Priority = data.TryGetProperty("priority", out _) ? FederationJson.Priority(data) : 0;
        if (data.TryGetProperty("parameters", out var parameters))
        {
            Parameters = parameters.Clone();
        }
        else
        {
            Parameters = JsonSerializer.SerializeToElement(new Dictionary<string, string>(),
                FederationSerializationContext.Default.DictionaryStringString);
        }
        OriginalIndex = index;
        IsImplicit = isImplicit;
        Data = data.Clone();
    }

    /// <summary>Exact, case-sensitive discriminator.</summary>
    public string Name { get; }
    /// <summary>Original endpoint text, not URI-normalized identity.</summary>
    public string Endpoint { get; }
    /// <summary>Exact intermediary identity, requiring explicit authorization of the route.</summary>
    public string? Via { get; }
    /// <summary>Effective priority; an absent serialized priority is zero.</summary>
    public BigInteger Priority { get; }
    /// <summary>Original array position (or appended implicit position).</summary>
    public int OriginalIndex { get; }
    /// <summary>Whether this candidate came from xregurl.</summary>
    public bool IsImplicit { get; }
    /// <summary>Detached parameters. An absent parameters field yields an empty object.</summary>
    public JsonElement Parameters { get; }
    /// <summary>Detached advertisement metadata, without injected defaults.</summary>
    public JsonElement Data { get; }

    /// <summary>Validates the selected built-in binding's syntax, without accessing an endpoint.</summary>
    public void ValidateBinding()
    {
        if (Name is not ("http" or "git" or "oci" or "file" or "opcua" or "mqtt"))
        {
            return;
        }
        if (Parameters.EnumerateObject().Any(parameter =>
                !XRegistry.Models.CatalogBindingSyntax.IsParameterSupported(Name, parameter.Name)))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation, "Unknown selected profile parameter.");
        }
        if (Name == "git")
        {
            GitBindingSyntax.ValidateRevision(FederationJson.String(Parameters, "revision"));
            if (Parameters.TryGetProperty("path", out _))
            {
                GitBindingSyntax.ValidateRootPath(FederationJson.String(Parameters, "path", true));
            }
        }
        try
        {
            RegistryDomainRules.ValidateCatalogAdvertisement(Data);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
    }
}

/// <summary>One selected catalog-description Version, never a merge of Versions.</summary>
public sealed class CatalogDescription
{
    private CatalogDescription(JsonElement data, CancellationToken cancellationToken = default)
    {
        Data = data;
        try
        {
            RegistryDomainRules.ValidateCatalogDescription(data, cancellationToken);
        }
        catch (RegistryException exception)
        {
            throw FederationJson.FromCore(exception);
        }
        var advertisements = new List<CatalogAdvertisement>();
        if (data.TryGetProperty("federationprofiles", out var profiles))
        {
            foreach (var profile in profiles.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                advertisements.Add(new CatalogAdvertisement(profile, advertisements.Count, false));
            }
        }
        Advertisements = advertisements.AsReadOnly();
        if (data.TryGetProperty("xregurl", out var xregurl))
        {
            XregUrl = xregurl.GetString();
        }
    }

    /// <summary>Detached original Version metadata.</summary>
    public JsonElement Data { get; }
    /// <summary>The original explicit array, including duplicates and unsupported names.</summary>
    public IReadOnlyList<CatalogAdvertisement> Advertisements { get; }
    /// <summary>Original HTTP root text, if supplied.</summary>
    public string? XregUrl { get; }
    /// <summary>The expected logical Registry identity, not a retrieval URL.</summary>
    public string? RegistryUri => Data.TryGetProperty("registryuri", out var value) ? value.GetString() : null;

    /// <summary>Checks all advertised endpoints before filtering and defers binding parameters to selection.</summary>
    public static CatalogDescription Parse(ReadOnlyMemory<byte> utf8Json, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default) =>
        new(FederationJson.Parse(utf8Json, budget, cancellationToken), cancellationToken);

    /// <summary>Selects exactly the explicit or Meta-default description from a materialized Resource.</summary>
    public static CatalogDescription FromResource(JsonElement resource, string? descriptionVersion = null)
    {
        FederationJson.RequireObject(resource);
        FederationJson.ValidateKeys(resource);
        var meta = FederationJson.Required(resource, "meta");
        FederationJson.RequireObject(meta);
        if (meta.TryGetProperty("xref", out _))
        {
            throw new FederationException(FederationErrorCode.UnsupportedOperation,
                "Resolve a catalog alias through its owning Registry before selecting its description.",
                "cannot_doc_xref");
        }
        var version = descriptionVersion ?? FederationJson.String(meta, "defaultversionid");
        if (!FederationSyntax.Id(version) || version is "null" or "request")
        {
            throw FederationJson.Invalid("Invalid catalog-description Version ID.");
        }
        var versions = FederationJson.Required(resource, "versions");
        FederationJson.RequireObject(versions);
        if (!versions.TryGetProperty(version, out var selected))
        {
            throw new FederationException(FederationErrorCode.NotFound, "Catalog-description Version not found.");
        }
        if (FederationJson.String(selected, "versionid") != version)
        {
            throw FederationJson.Invalid("Catalog-description Version identity mismatch.");
        }
        return new CatalogDescription(selected.Clone());
    }

    /// <summary>Classifies the description using supported bindings, independently of caller choice, policy and reachability.</summary>
    /// <remarks>For nonstandard bindings, supply a validator for the parameters required by that implementation.
    /// Classification never changes which candidate an operation selects.</remarks>
    public bool IsFederationResolvable(AdvertisementSelectionOptions options,
        Func<CatalogAdvertisement, bool>? validateExtension = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (XregUrl is not null && options.SupportedProfiles.Contains("http")) { return true; }
        foreach (var candidate in Advertisements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!options.SupportedProfiles.Contains(candidate.Name)) { continue; }
            if (candidate.Name is not ("http" or "git" or "oci" or "file" or "opcua" or "mqtt"))
            {
                if (validateExtension?.Invoke(candidate) == true) { return true; }
                continue;
            }
            try { candidate.ValidateBinding(); }
            catch (FederationException failure) when (failure.Code is FederationErrorCode.InvalidPackage or
                FederationErrorCode.UnsupportedOperation or FederationErrorCode.PolicyDenied)
            {
                continue;
            }
            return true;
        }
        return false;
    }

    /// <summary>Selects one candidate. A selected error never retries another candidate.</summary>
    public CatalogAdvertisement Select(AdvertisementSelectionOptions options) => Select(options, CancellationToken.None);

    internal CatalogAdvertisement Select(AdvertisementSelectionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (RegistryUri is { } declared && options.ExpectedRegistryUri is { } expected && declared != expected)
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The description and caller identify different Registries.");
        }
        var candidates = Advertisements.ToList();
        if (XregUrl is not null)
        {
            var data = JsonSerializer.SerializeToElement(
                new Dictionary<string, string> { ["binding"] = "http", ["endpoint"] = XregUrl },
                FederationSerializationContext.Default.DictionaryStringString);
            candidates.Add(new CatalogAdvertisement(data, candidates.Count, true));
        }
        CatalogAdvertisement? selected = null;
        var excluded = false;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((options.ProfileName is not null && options.ProfileName != candidate.Name) ||
                (options.OriginalIndex is not null && options.OriginalIndex != candidate.OriginalIndex))
            {
                continue;
            }
            var supported = options.SupportedProfiles.Contains(candidate.Name);
            if (!supported && options.OriginalIndex is null)
            {
                continue;
            }
            var access = options.AccessPolicy?.Invoke(candidate) ??
                (candidate.Via is null ? AdvertisementAccess.Allow : AdvertisementAccess.Deny);
            cancellationToken.ThrowIfCancellationRequested();
            if (access is AdvertisementAccess.Deny or AdvertisementAccess.Exclude)
            {
                excluded = true;
                continue;
            }
            if (access != AdvertisementAccess.Allow)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "Unknown access-policy decision.");
            }
            if (supported && (selected is null || candidate.Priority < selected.Priority))
            {
                selected = candidate;
            }
        }
        if (selected is null)
        {
            throw new FederationException(excluded ? FederationErrorCode.PolicyDenied :
                FederationErrorCode.UnsupportedBinding, "No eligible supported advertisement.");
        }
        selected.ValidateBinding();
        return selected;
    }
}
