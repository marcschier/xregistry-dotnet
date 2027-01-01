// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using XRegistry.Client;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>A Thing Model selected for one decoded event contract.</summary>
/// <param name="DescriptorVersionXid">The exact Descriptor Version that supplied the contract.</param>
/// <param name="EntryName">The exact matched entry name.</param>
/// <param name="AffordanceSelector">The authored JSON Pointer, or null when no declaration was selected.</param>
/// <param name="Document">The representation and its effective document base.</param>
/// <param name="HasExactSourceBytes">True when acquired as bytes rather than as an embedded JSON value.</param>
public sealed record DescriptorThingModelContract(string DescriptorVersionXid, string EntryName,
    string? AffordanceSelector, FederationDocument Document, bool HasExactSourceBytes)
{
    /// <summary>Gets the selected model declaration, or null when the entry has no selector.</summary>
    public JsonElement? Declaration { get; internal init; }

    /// <summary>Gets the optional projection plan reference. Model acquisition alone does not verify it.</summary>
    public Uri? PlanUrl { get; internal init; }
}

/// <summary>A WoT payload schema selection checked against a specific Descriptor bundle.</summary>
/// <param name="DescriptorVersionXid">The exact Descriptor Version that supplied the bundle.</param>
/// <param name="Selection">The selected schema URI and optional Descriptor entry name.</param>
/// <param name="Document">The embedded schema, or null when the event supplies dataschema.</param>
/// <param name="HasExactSourceBytes">True when the embedded schema was carried as bytes.</param>
public sealed record DescriptorBundledWotPayloadSchema(string DescriptorVersionXid, DescriptorWotPayloadSchema Selection,
    FederationDocument? Document, bool HasExactSourceBytes);

/// <summary>Acquires a caller-authorized WoT payload schema for one exact authored reference.</summary>
/// <remarks>The callback owns authorization, URI fragment interpretation, redirect policy and bounded
/// I/O. Supply a base or effective origin after redirects. Return null if the selected schema is unavailable.</remarks>
public delegate ValueTask<FederationDocument?> DescriptorWotPayloadSchemaReader(
    string schemaUri, CancellationToken cancellationToken);

/// <summary>Reads the exact caller-authorized URL of a resolved Thing Model.</summary>
/// <remarks>The reader owns redirect authorization and bounded I/O. It supplies the final base when
/// redirected and returns null if the document is unavailable.</remarks>
public delegate ValueTask<FederationDocument?> DescriptorThingModelReader(string url, CancellationToken cancellationToken);

/// <summary>Reads one authorized HTTP(S) Descriptor or linked WoT document.</summary>
public delegate ValueTask<FederationDocument?> DescriptorCorrelationReader(Uri url, CancellationToken cancellationToken);

/// <summary>Reproduces the view from one caller-authorized projection plan under the publication profile.</summary>
/// <remarks>The callback owns plan retrieval, authorization, and reproduction. Return null if the plan is unavailable.</remarks>
public delegate ValueTask<FederationDocument?> DescriptorProjectionPlanReproducer(Uri planUrl,
    CancellationToken cancellationToken);

/// <summary>The result of selecting a linked Thing Description from the event's Descriptor.</summary>
public sealed record DescriptorThingDescriptionCorrelation(Uri DescriptorUrl, string EntryName, FederationDocument Document,
    JsonElement? Affordance)
{
    /// <summary>Gets whether the document retains source bytes rather than bundled JSON member text.</summary>
    public bool HasExactSourceBytes { get; internal init; } = true;

    /// <summary>Gets the optional projection plan reference. Correlation alone does not verify it.</summary>
    public Uri? PlanUrl { get; internal init; }
}

/// <summary>Reads the exact caller-authorized OpenUSD root asset URL.</summary>
/// <remarks>The reader owns redirect authorization and bounded I/O, supplies the final base when
/// redirected, and returns null for an unavailable asset.</remarks>
public delegate ValueTask<FederationDocument?> DescriptorOpenUsdAssetReader(string url, CancellationToken cancellationToken);

/// <summary>An exact Descriptor Version's selected OpenUSD root asset bytes.</summary>
public sealed record DescriptorOpenUsdAsset(string DescriptorVersionXid, string EntryName, string AssetUrl,
    FederationDocument Document);

/// <summary>Checks an event's wire payload against its one selected schema using the publication profile.</summary>
/// <remarks>Return false for a nonconforming payload. Report unsupported formats or unavailable
/// dependencies by throwing; the caller will not retry with another schema.</remarks>
public delegate ValueTask<bool> DescriptorWotPayloadValidator(DescriptorWotPayloadSchema selection,
    FederationDocument schema, FederationDocument payload, CancellationToken cancellationToken);

/// <summary>Profile configuration for validating an OPC UA JSON event payload.</summary>
public sealed record DescriptorOpcUaWotValidationOptions
{
    /// <summary>Gets the PublisherId type from trusted configuration.</summary>
    public string? PublisherType { get; init; }
    /// <summary>Gets whether the profile carries only the DataSet payload, without the native headers.</summary>
    public bool PayloadOnly { get; init; }
    /// <summary>Gets the explicitly configured Thing Model entry name, if any.</summary>
    public string? ThingModelEntry { get; init; }
    /// <summary>Gets the explicitly configured writer entry name, if any.</summary>
    public string? WriterEntry { get; init; }
    /// <summary>Gets the explicitly configured schema entry name, if any.</summary>
    public string? SchemaEntry { get; init; }
    /// <summary>Gets the configured writer lookup used when a writer name is present.</summary>
    public Func<string, ushort?, string, bool>? MatchesConfiguredWriter { get; init; }
    /// <summary>Gets the optional approved DataSet name lookup for the reconciled writer; null means no name evidence.</summary>
    public Func<DescriptorOpcUaWriterIdentity, string?>? ReadConfiguredDataSetName { get; init; }
}

/// <summary>A checked Descriptor bundle and the HTTP representation evidence from that read.</summary>
/// <param name="Bundle">The independently owned bundle JSON.</param>
/// <param name="RequestUri">The exact URL used to acquire the bundle.</param>
/// <param name="StrongEntityTag">The strong ETag, or null if none was supplied unambiguously.</param>
public readonly record struct DescriptorBundleHttpResult(RegistryJson Bundle, Uri RequestUri, string? StrongEntityTag);

/// <summary>Acquires a bundle for one already selected Descriptor Version.</summary>
/// <remarks>Cancellation stops waiting for incomplete reader and validation callbacks.
/// Callbacks remain responsible for stopping their own work.</remarks>
public static partial class DescriptorBundleAcquirer
{
    private const string NegotiatedMediaType = "application/vnd.xregistry.descriptor-bundle+json";

    // The opt-in bundle transport classifies its links in a separate entries map. Do not merge
    // that map into an ordinary Descriptor or use it as fallback for a missing named link.
    private static RegistryJson BundleSelectors(RegistryJson metadata, RegistryJsonLimits limits, CancellationToken token)
    {
        var root = metadata.RootElement;
        if (!root.TryGetProperty("entries", out var entries) || root.TryGetProperty("thingdescription", out _) ||
            root.TryGetProperty("thingmodel", out _) || root.TryGetProperty("usdasset", out _) ||
            root.TryGetProperty("schema", out _) || root.TryGetProperty("opcua", out _))
        {
            return metadata;
        }
        RegistryDomainRules.ValidateDescriptorDocument(root, token, bundleEntries: true);
        try
        {
            return RegistryJson.Create(WriteSelectors, limits);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code.EndsWith("_limit", StringComparison.Ordinal))
        {
            throw FederationJson.FromCore(exception);
        }

        void WriteSelectors(Utf8JsonWriter writer)
        {
            writer.WriteStartObject();
            foreach (var group in entries.EnumerateObject().GroupBy(static entry => entry.Value.GetProperty("class").GetString()!))
            {
                token.ThrowIfCancellationRequested();
                if (group.Key == "opcuawriter")
                {
                    if (group.Skip(1).Any()) { throw FederationJson.Invalid("The bundle must select one OPC UA writer."); }
                    writer.WritePropertyName("opcua");
                    group.First().Value.WriteTo(writer);
                }
                else if (group.Key is "thingdescription" or "thingmodel" or "usdasset" or "schema")
                {
                    writer.WriteStartObject(group.Key);
                    foreach (var entry in group)
                    {
                        token.ThrowIfCancellationRequested();
                        entry.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
            }
            writer.WriteEndObject();
        }
    }

    private static (string Name, JsonElement Entry) SelectDescription(RegistryJson metadata, string? namedEntry,
        RegistryJsonLimits limits, bool allowBundleEntries, CancellationToken token)
    {
        var selection = allowBundleEntries ? BundleSelectors(metadata, limits, token) : metadata;
        try
        {
            return RegistryDomainRules.SelectDescriptorThingDescription(selection, namedEntry, token);
        }
        catch (RegistryException exception) when (!ReferenceEquals(selection, metadata) &&
            exception.Diagnostic.Path == "/thingdescription")
        {
            throw new RegistryException(exception.Diagnostic with { Path = "/entries" }, exception);
        }
    }

    /// <summary>Reads root asset bytes from a matching bundle or through an explicit external reader.</summary>
    /// <remarks>A supplied bundle is checked without external fallback. The root asset is not a
    /// composed stage; callers must separately resolve and authorize its dependencies.</remarks>
    public static async ValueTask<DescriptorOpenUsdAsset> AcquireOpenUsdAssetAsync(RegistryJson selectedMetadata,
        DescriptorOpenUsdAssetReader reader, RegistryJson? bundle = null, string? namedEntry = null,
        RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default) =>
        (await AcquireSelectedOpenUsdAssetAsync(selectedMetadata, reader, bundle, namedEntry, limits, new(),
            cancellationToken).ConfigureAwait(false)).Asset;

    internal static async ValueTask<(DescriptorOpenUsdAsset Asset, JsonProperty Entry)> AcquireSelectedOpenUsdAssetAsync(
        RegistryJson selectedMetadata,
        DescriptorOpenUsdAssetReader reader, RegistryJson? bundle, string? namedEntry, RegistryJsonLimits? limits,
        FederationReadBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var entry = DescriptorOpenUsdAssociations.SelectAsset(BundleSelectors(selectedMetadata, limits, cancellationToken),
            namedEntry, budget, cancellationToken);
        var metadata = selectedMetadata.RootElement;
        var selected = ReadVersion(metadata);
        var url = entry.Value.GetProperty("url").GetString()!;
        FederationDocument document;
        if (bundle is not null)
        {
            FederationJson.CountWork(bundle.RootElement, budget, cancellationToken);
            ValidateSelectedBundle(metadata, selected, bundle, requireExactPath: false, limits, cancellationToken);
            var linked = LinkedDocument(bundle, "usdasset", entry.Name);
            if (!linked.TryGetProperty("contentbase64", out _))
            {
                throw FederationJson.Invalid("A bundled OpenUSD asset must carry its source bytes.");
            }
            (document, _) = ReadEmbeddedDocument(bundle, "usdasset", entry.Name, url, limits, budget, cancellationToken);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeRequest();
            var retrieved = await AwaitCallbackAsync(reader(url, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (retrieved is null)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The selected OpenUSD asset is unavailable.");
            }
            if (retrieved.Length > limits.MaxBytes)
            {
                throw FederationJson.Invalid("The selected OpenUSD asset exceeds the document byte limit.");
            }
            budget.CheckObjectBytes(retrieved.Length);
            budget.ChargeBytes(retrieved.Length);
            if (retrieved.ContentType is { } contentType)
            {
                budget.ChargeWork(1L + contentType.Length);
                if (!RegistryDomainRules.TryDescriptorDocumentMediaType(contentType, out _))
                {
                    throw FederationJson.Invalid("The selected OpenUSD asset supplied an invalid or ambiguous media type.");
                }
            }
            document = WithEffectiveDocumentBase(retrieved, url, limits);
        }
        return (new(selected.ToXid(), entry.Name, url, document), entry);
    }

    /// <summary>Reads ordinary Descriptor metadata at the supplied Registry URL without following redirects.</summary>
    /// <remarks>A Resource URL may select its current default. Supply an exact expected Version to
    /// reject a different selection. This does not fetch or validate linked entry content.</remarks>
    public static async ValueTask<RegistryJson> AcquireMetadataAsync(XRegistryHttpClient client, Uri descriptorUri,
        RegistryPath? expectedVersion = null, RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(descriptorUri);
        if (expectedVersion is not null &&
            (expectedVersion.Kind != RegistryPathKind.Version || expectedVersion.HasView || !IsDescriptorPath(expectedVersion)))
        {
            throw new ArgumentException("Expected Descriptor identity must be an exact Version XID.", nameof(expectedVersion));
        }
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var (_, response) = await client.GetLinkWithAcceptAsync(descriptorUri, "", "application/json", cancellationToken)
            .ConfigureAwait(false);
        using (response)
        {
            RequireCompleteHttpRepresentation(response, "Descriptor metadata");
            RequireHttpMediaType(response, "application/json", "Descriptor metadata");
            using var document = await response.ReadMetadataWithinLimitAsync(limits.MaxBytes, cancellationToken).ConfigureAwait(false);
            var metadata = RegistryJson.FromElement(document.RootElement, limits);
            RegistryDomainRules.ValidateDescriptorBundleMetadata(metadata.RootElement, cancellationToken);
            var selected = ReadVersion(metadata.RootElement);
            if (expectedVersion is not null && selected.ToXid() != expectedVersion.ToXid())
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Descriptor metadata does not identify the expected Version.")
                { HttpStatusCode = (int)response.StatusCode };
            }
            cancellationToken.ThrowIfCancellationRequested();
            return metadata;
        }
    }

    /// <summary>Follows the advertised same-Registry bundle URL unchanged and validates its response.</summary>
    /// <remarks>Pass the ordinary metadata response and the URI that supplied it. The client must be
    /// authorized to retrieve the bundle. This operation does not follow redirects, select another
    /// Descriptor, fetch entry URLs, or establish cache freshness or native dependency validity.</remarks>
    public static ValueTask<RegistryJson> AcquireAdvertisedAsync(XRegistryHttpClient client, Uri metadataRequestUri,
        RegistryJson selectedMetadata, RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default) =>
        AcquireAsync(client, metadataRequestUri, selectedMetadata, negotiate: false, limits, cancellationToken);

    /// <summary>Requests a bundle at the unchanged URL of an already selected Descriptor.</summary>
    /// <remarks>The response must be the negotiated bundle media type and match the earlier metadata's exact
    /// Version and entries. Ordinary JSON and a changed default are rejected without another request.</remarks>
    public static ValueTask<RegistryJson> AcquireNegotiatedAsync(XRegistryHttpClient client, Uri metadataRequestUri,
        RegistryJson selectedMetadata, RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default) =>
        AcquireAsync(client, metadataRequestUri, selectedMetadata, negotiate: true, limits, cancellationToken);

    /// <summary>Reads an advertised direct bundle and retains its exact retrieval URL and strong ETag, if supplied.</summary>
    public static ValueTask<DescriptorBundleHttpResult> AcquireAdvertisedWithEvidenceAsync(XRegistryHttpClient client,
        Uri metadataRequestUri, RegistryJson selectedMetadata, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        AcquireHttpResultAsync(client, metadataRequestUri, selectedMetadata, negotiate: false, limits, cancellationToken);

    /// <summary>Reads a negotiated bundle and retains its exact retrieval URL and strong ETag, if supplied.</summary>
    public static ValueTask<DescriptorBundleHttpResult> AcquireNegotiatedWithEvidenceAsync(XRegistryHttpClient client,
        Uri metadataRequestUri, RegistryJson selectedMetadata, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        AcquireHttpResultAsync(client, metadataRequestUri, selectedMetadata, negotiate: true, limits, cancellationToken);

    /// <summary>Reads an advertised direct bundle using a strong tag from that same bundle URL.</summary>
    public static ValueTask<RegistryJson> AcquireAdvertisedIfMatchAsync(XRegistryHttpClient client, Uri metadataRequestUri,
        RegistryJson selectedMetadata, string strongBundleTag, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        AcquireAsync(client, metadataRequestUri, selectedMetadata, negotiate: false, limits, cancellationToken,
            XRegistryHttpClient.ParseStrongEntityTag(strongBundleTag));

    /// <summary>Reads the negotiated bundle using a strong tag from that same selected representation.</summary>
    /// <remarks>A failed precondition or unconfirmed tag returns no bundle. The client never retries.</remarks>
    public static ValueTask<RegistryJson> AcquireNegotiatedIfMatchAsync(XRegistryHttpClient client, Uri metadataRequestUri,
        RegistryJson selectedMetadata, string strongBundleTag, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default) =>
        AcquireAsync(client, metadataRequestUri, selectedMetadata, negotiate: true, limits, cancellationToken,
            XRegistryHttpClient.ParseStrongEntityTag(strongBundleTag));

    /// <summary>Acquires the linked Thing Description selected by a WoT event's describedby URI.</summary>
    /// <remarks>
    /// Uses one Descriptor read and one linked document or advertised Registry bundle read, without fallback.
    /// The reader owns network authorization. This checks the Descriptor and optional affordance selector,
    /// not ordinary Thing Description conformance, a projection plan, or the event payload.
    /// </remarks>
    public static async ValueTask<DescriptorThingDescriptionCorrelation> AcquireWotThingDescriptionAsync(
        string describedBy, DescriptorCorrelationReader reader, string? namedEntry = null, bool useAdvertisedBundle = false,
        RegistryJsonLimits? limits = null, bool allowBundleEntries = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(describedBy);
        ArgumentNullException.ThrowIfNull(reader);
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var descriptorUrl = ReadDescribedByUrl(describedBy);
        var descriptor = await AwaitCallbackAsync(reader(descriptorUrl, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The describedby Descriptor is unavailable.");
        }
        RequireDescriptorJson(descriptor, "The describedby Descriptor metadata");
        var metadata = RegistryJson.Parse(descriptor.ExactBytes, limits);
        var (name, entry) = SelectDescription(metadata, namedEntry, limits, allowBundleEntries, cancellationToken);
        var url = entry.GetProperty("url").GetString()!;
        FederationDocument document;
        var exactBytes = true;
        if (useAdvertisedBundle)
        {
            var root = metadata.RootElement;
            if (!root.TryGetProperty("bundleurl", out var link))
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The selected Descriptor does not advertise direct bundle retrieval.");
            }
            var selected = ReadVersion(root);
            var bundleUri = FederationJson.AbsoluteUri(link.GetString()!);
            var representation = await AwaitCallbackAsync(reader(bundleUri, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (representation is null)
            {
                throw new FederationException(FederationErrorCode.Unavailable, "The selected Descriptor bundle is unavailable.");
            }
            RequireDescriptorJson(representation, "The advertised Descriptor bundle");
            var bundle = RegistryJson.Parse(representation.ExactBytes, limits);
            ValidateSelectedBundle(root, selected, bundle, requireExactPath: true, limits, cancellationToken);
            ValidateDirectBundleSelfLink(bundle, bundleUri);
            (document, exactBytes) = ReadEmbeddedDocument(bundle, "thingdescription", name, url, limits, binaryBudget: null, cancellationToken);
        }
        else
        {
            document = await AwaitCallbackAsync(reader(FederationJson.AbsoluteUri(url), cancellationToken), cancellationToken)
                .ConfigureAwait(false) ??
                throw new FederationException(FederationErrorCode.Unavailable, "The selected Thing Description is unavailable.");
        }
        return CreateThingDescriptionCorrelation(descriptorUrl, name, entry, document, exactBytes, limits, cancellationToken);
    }

    internal static async ValueTask<DescriptorThingDescriptionCorrelation> AcquirePublishedDescriptionAsync(
        string describedBy, DescriptorCorrelationReader reader, string publicationUrl, Func<FederationDocument> published,
        Func<RegistryJson, bool> validateDescriptor, Func<RegistryJson, bool> validateDescription,
        string? namedEntry, RegistryJsonLimits limits, CancellationToken token)
    {
        var descriptorUrl = ReadDescribedByUrl(describedBy);
        var descriptor = await AwaitCallbackAsync(reader(descriptorUrl, token), token).ConfigureAwait(false)
            ?? throw new FederationException(FederationErrorCode.Unavailable, "The describedby Descriptor is unavailable.");
        RequireDescriptorJson(descriptor, "The describedby Descriptor metadata");
        var metadata = RegistryJson.Parse(descriptor.ExactBytes, limits);
        if (!validateDescriptor(metadata)) { throw FederationJson.Invalid("The Descriptor failed its publication profile."); }
        token.ThrowIfCancellationRequested();
        var (name, entry) = SelectDescription(metadata, namedEntry, limits, false, token);
        if (entry.GetProperty("url").GetString() != publicationUrl)
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The selected entry does not name the authorized published TD.");
        }
        return CreateThingDescriptionCorrelation(descriptorUrl, name, entry, published(), true, limits, token, validateDescription);
    }

    /// <summary>Correlates a Thing Description from a bundle supplied for the Descriptor selected by describedby.</summary>
    /// <remarks>Supports negotiated bundles. Checks the selected Version and entries and does not issue requests.</remarks>
    public static DescriptorThingDescriptionCorrelation ReadBundledThingDescription(string describedBy,
        RegistryJson selectedMetadata, RegistryJson bundle, string? namedEntry = null, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(describedBy);
        ArgumentNullException.ThrowIfNull(bundle);
        cancellationToken.ThrowIfCancellationRequested();
        var descriptorUrl = ReadDescribedByUrl(describedBy);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var (name, entry) = SelectDescription(selectedMetadata, namedEntry, limits, true, cancellationToken);
        var metadata = selectedMetadata.RootElement;
        ValidateSelectedBundle(metadata, ReadVersion(metadata), bundle, requireExactPath: false, limits, cancellationToken);
        var (document, exactBytes) = ReadEmbeddedDocument(bundle, "thingdescription", name, entry.GetProperty("url").GetString()!,
            limits, binaryBudget: null, cancellationToken);
        return CreateThingDescriptionCorrelation(descriptorUrl, name, entry, document, exactBytes, limits, cancellationToken);
    }

    internal static Uri ReadDescribedByUrl(string describedBy)
    {
        var url = FederationJson.AbsoluteUri(describedBy);
        return url.Scheme is ("http" or "https") && url.Host.Length != 0 && !describedBy.Contains('#')
            ? url : throw FederationJson.Invalid("The describedby value must be an absolute, fragment-free HTTP(S) URL.");
    }

    private static DescriptorThingDescriptionCorrelation CreateThingDescriptionCorrelation(Uri descriptorUrl, string name,
        JsonElement entry, FederationDocument document, bool exactBytes, RegistryJsonLimits limits, CancellationToken cancellationToken,
        Func<RegistryJson, bool>? validateDescription = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateWotDocumentMediaType(document);
        var view = RegistryJson.Parse(document.ExactBytes, limits);
        if (validateDescription is not null && !validateDescription(view))
        {
            throw FederationJson.Invalid("The selected TD is not a valid resolved publication.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var affordance = RegistryDomainRules.SelectDescriptorAffordance(entry, view.RootElement);
        cancellationToken.ThrowIfCancellationRequested();
        return new(descriptorUrl, name, WithEffectiveDocumentBase(document, entry.GetProperty("url").GetString()!, limits), affordance)
        { HasExactSourceBytes = exactBytes, PlanUrl = ReadPlanUrl(entry) };
    }

    private static void ValidateWotDocumentMediaType(FederationDocument document)
    {
        if (document.ContentType is { } contentType &&
            !RegistryDomainRules.TryDescriptorDocumentMediaType(contentType, out _, interpretAsJson: true))
        {
            throw FederationJson.Invalid("A linked WoT document requires unambiguous media parameters and UTF-8 JSON.");
        }
    }

    /// <summary>Verifies that the advertised projection plan reproduces the correlated Thing Description's exact bytes.</summary>
    /// <remarks>Requires a byte-preserving view. An optional plan is never retrieved or executed by ordinary correlation.
    /// The caller supplies reproduction under the publication profile; this method does not compose a plan itself.</remarks>
    public static ValueTask VerifyWotThingDescriptionPlanAsync(DescriptorThingDescriptionCorrelation correlation,
        DescriptorProjectionPlanReproducer reproduce, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(correlation);
        return VerifyWotPlanAsync(correlation.PlanUrl, correlation.Document, correlation.HasExactSourceBytes,
            reproduce, limits, cancellationToken);
    }

    /// <summary>Verifies that the advertised projection plan reproduces the selected Thing Model's exact bytes.</summary>
    /// <remarks>Requires a byte-preserving view and a caller-supplied reproducer under the publication profile.</remarks>
    public static ValueTask VerifyWotThingModelPlanAsync(DescriptorThingModelContract contract,
        DescriptorProjectionPlanReproducer reproduce, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        return VerifyWotPlanAsync(contract.PlanUrl, contract.Document, contract.HasExactSourceBytes, reproduce, limits,
            cancellationToken);
    }

    private static async ValueTask VerifyWotPlanAsync(Uri? planUrl, FederationDocument view, bool hasExactSourceBytes,
        DescriptorProjectionPlanReproducer reproduce, RegistryJsonLimits? limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reproduce);
        cancellationToken.ThrowIfCancellationRequested();
        var url = planUrl ??
            throw new FederationException(FederationErrorCode.Unavailable, "The selected WoT view does not advertise a projection plan.");
        if (!hasExactSourceBytes)
        {
            throw FederationJson.Invalid("Exact plan verification requires byte-preserving WoT document retrieval.");
        }
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        CheckDocumentSize(view);
        var reproduced = await AwaitCallbackAsync(reproduce(url, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (reproduced is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The advertised WoT projection plan is unavailable.");
        }
        CheckDocumentSize(reproduced);
        if (!view.ExactBytes.SequenceEqual(reproduced.ExactBytes))
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The advertised projection plan did not reproduce the selected WoT document bytes.");
        }

        void CheckDocumentSize(FederationDocument document)
        {
            if (document.Length > limits.MaxBytes)
            {
                throw new FederationException(FederationErrorCode.LimitExceeded, "The WoT document exceeds the plan verification byte limit.");
            }
        }
    }

    private static Uri? ReadPlanUrl(JsonElement entry) =>
        entry.TryGetProperty("planurl", out var plan) ? FederationJson.AbsoluteUri(plan.GetString()!) : null;

    private static void RequireDescriptorJson(FederationDocument document, string representation)
    {
        if (!MediaTypeHeaderValue.TryParse(document.ContentType, out var contentType) ||
            !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            !HasValidBundleMediaParameters(contentType))
        {
            throw FederationJson.Invalid($"{representation} must use unambiguous UTF-8 application/json.");
        }
    }

    /// <summary>Reads the Thing Model entry bound to a decoded event type from a matching Descriptor bundle.</summary>
    /// <remarks>No URLs are requested. This checks the selected Version, metadata, and bundled affordance,
    /// but does not expand JSON-LD or validate an event payload.</remarks>
    public static DescriptorThingModelContract ReadBundledThingModel(RegistryJson selectedMetadata, RegistryJson bundle,
        string eventType, string? namedEntry = null, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var (name, entry) = RegistryDomainRules.SelectDescriptorThingModel(BundleSelectors(selectedMetadata, limits, cancellationToken), eventType,
            namedEntry, cancellationToken);
        var metadata = selectedMetadata.RootElement;
        var selected = ReadVersion(metadata);
        ValidateSelectedBundle(metadata, selected, bundle, requireExactPath: false, limits, cancellationToken);

        var (document, hasBytes) = ReadEmbeddedDocument(bundle, "thingmodel", name, entry.GetProperty("url").GetString()!,
            limits, binaryBudget: null, cancellationToken);
        return CreateThingModelContract(selected, name, entry, document, hasBytes, limits, cancellationToken);
    }

    /// <summary>Reads a bound Thing Model from a matching bundle or through an explicit external reader.</summary>
    /// <remarks>A supplied bundle is checked without external fallback. The selected root declaration is
    /// checked against the resolved model; no JSON-LD materialization or payload validation is performed.</remarks>
    public static async ValueTask<DescriptorThingModelContract> AcquireThingModelAsync(RegistryJson selectedMetadata,
        string eventType, DescriptorThingModelReader reader, RegistryJson? bundle = null, string? namedEntry = null,
        RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (bundle is not null)
        {
            return ReadBundledThingModel(selectedMetadata, bundle, eventType, namedEntry, limits, cancellationToken);
        }
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var (name, entry) = RegistryDomainRules.SelectDescriptorThingModel(BundleSelectors(selectedMetadata, limits, cancellationToken),
            eventType, namedEntry, cancellationToken);
        var selected = ReadVersion(selectedMetadata.RootElement);
        var origin = entry.GetProperty("url").GetString()!;
        cancellationToken.ThrowIfCancellationRequested();
        var document = await AwaitCallbackAsync(reader(origin, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The selected Thing Model is unavailable.");
        }
        return CreateThingModelContract(selected, name, entry, WithEffectiveDocumentBase(document, origin, limits),
            true, limits, cancellationToken);
    }

    private static DescriptorThingModelContract CreateThingModelContract(RegistryPath selected, string name, JsonElement entry,
        FederationDocument document, bool hasBytes, RegistryJsonLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateWotDocumentMediaType(document);
        var model = RegistryJson.Parse(document.ExactBytes, limits);
        var declaration = RegistryDomainRules.SelectDescriptorAffordance(entry, model.RootElement);
        cancellationToken.ThrowIfCancellationRequested();
        var selector = entry.TryGetProperty("affordanceselector", out var authoredSelector) ? authoredSelector.GetString() : null;
        return new(selected.ToXid(), name, selector, document, hasBytes)
        { Declaration = declaration, PlanUrl = ReadPlanUrl(entry) };
    }

    /// <summary>Selects a WoT payload schema from an event and a matching Descriptor bundle.</summary>
    /// <remarks>A supplied dataschema remains an external URI even if the bundle has an entry at
    /// the same URI. No URLs are requested, and the schema and payload are not validated.</remarks>
    public static DescriptorBundledWotPayloadSchema? ReadBundledWotPayloadSchema(RegistryJson selectedMetadata,
        RegistryJson bundle, string? dataschema = null, string? namedEntry = null, bool required = false,
        RegistryJsonLimits? limits = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var schema = RegistryDomainRules.SelectDescriptorWotPayloadSchema(BundleSelectors(selectedMetadata, limits, cancellationToken), dataschema, namedEntry, required,
            cancellationToken);
        var metadata = selectedMetadata.RootElement;
        var selected = ReadVersion(metadata);
        ValidateSelectedBundle(metadata, selected, bundle, requireExactPath: false, limits, cancellationToken);
        if (schema is null) { return null; }
        if (schema.EntryName is null) { return new(selected.ToXid(), schema, null, false); }

        var (document, hasBytes) = ReadEmbeddedDocument(bundle, "schema", schema.EntryName, schema.Url, limits, binaryBudget: null,
            cancellationToken);
        return new(selected.ToXid(), schema, document, hasBytes);
    }

    /// <summary>Acquires the chosen WoT payload schema, using the supplied bundle or an explicit reader.</summary>
    /// <remarks>The reader is called only for an event dataschema or when no bundle is supplied.
    /// An unavailable schema does not trigger a retry or fallback. Without a bundle, only the syntax of
    /// Descriptor selectors is checked. This method does not validate schema semantics or event payloads.</remarks>
    public static async ValueTask<FederationDocument?> AcquireWotPayloadSchemaAsync(RegistryJson selectedMetadata,
        DescriptorWotPayloadSchemaReader reader, RegistryJson? bundle = null, string? dataschema = null,
        string? namedEntry = null, bool required = false, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        if (bundle is not null)
        {
            var bundled = ReadBundledWotPayloadSchema(selectedMetadata, bundle, dataschema, namedEntry, required,
                limits, cancellationToken);
            if (bundled is null || bundled.Document is not null) { return bundled?.Document; }
            return await ReadExternalSchemaAsync(bundled.Selection, reader, limits, cancellationToken).ConfigureAwait(false);
        }

        var selection = RegistryDomainRules.SelectDescriptorWotPayloadSchema(BundleSelectors(selectedMetadata, limits, cancellationToken), dataschema, namedEntry,
            required, cancellationToken);
        return selection is null ? null :
            await ReadExternalSchemaAsync(selection, reader, limits, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates an event payload against its required schema after checking a matching Descriptor bundle.</summary>
    /// <remarks>The supplied publication-profile validator interprets the actual payload representation.
    /// This method does not infer a schema from an affordance or retrieve any other schema on failure.
    /// Cancellation stops waiting for the schema reader or validator; callbacks still own cancellation of their work.</remarks>
    public static async ValueTask ValidateBundledWotPayloadAsync(RegistryJson selectedMetadata, RegistryJson bundle,
        FederationDocument payload, DescriptorWotPayloadSchemaReader reader, DescriptorWotPayloadValidator validator,
        string? dataschema = null, string? namedEntry = null, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(validator);
        cancellationToken.ThrowIfCancellationRequested();
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        if (payload.Length > limits.MaxBytes)
        {
            throw FederationJson.Invalid("The WoT event payload exceeds the document byte limit.");
        }
        var selected = ReadBundledWotPayloadSchema(selectedMetadata, bundle, dataschema, namedEntry, required: true,
            limits, cancellationToken)!;
        var schema = selected.Document ??
            await ReadExternalSchemaAsync(selected.Selection, reader, limits, cancellationToken).ConfigureAwait(false);
        await ValidatePayloadAsync(selected.Selection, schema, payload, validator, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks and validates an OPC UA JSON payload against one verified Descriptor bundle.</summary>
    /// <remarks>The supplied validator receives the original complete payload, including native headers if retained.
    /// The caller supplies payload bytes after transport decoding and selects the Descriptor from describedby.
    /// The bundle must match that selection before writer configuration or schema callbacks are invoked.
    /// This entry point requires a payload schema; it does not infer one or fetch another Descriptor.</remarks>
    public static async ValueTask<DescriptorOpcUaWotBinding> ValidateBundledOpcUaWotJsonPayloadAsync(
        RegistryJson selectedMetadata, RegistryJson bundle, FederationDocument payload, DescriptorOpcUaWotEventContext eventContext,
        DescriptorWotPayloadSchemaReader reader, DescriptorWotPayloadValidator validator,
        DescriptorOpcUaWotValidationOptions? options = null, RegistryJsonLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selectedMetadata);
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(validator);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var json = RegistryJson.Parse(payload.ExactBytes, limits);
        if (options.PayloadOnly && json.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw FederationJson.Invalid("An OPC UA DataSet payload must be a JSON object.");
        }
        var metadata = selectedMetadata.RootElement;
        ValidateSelectedBundle(metadata, ReadVersion(metadata), bundle, requireExactPath: false, limits, cancellationToken);
        var selectors = BundleSelectors(selectedMetadata, limits, cancellationToken);
        var binding = options.PayloadOnly
            ? RegistryDomainRules.ResolveDescriptorOpcUaWotPayloadBinding(selectors, eventContext,
                options.ThingModelEntry, options.WriterEntry, options.SchemaEntry, options.MatchesConfiguredWriter,
                options.ReadConfiguredDataSetName, cancellationToken)
            : RegistryDomainRules.ResolveDescriptorOpcUaWotJsonBinding(selectors, json, eventContext,
                options.PublisherType, options.ThingModelEntry, options.WriterEntry, options.SchemaEntry,
                options.MatchesConfiguredWriter, options.ReadConfiguredDataSetName, cancellationToken);
        var selection = binding.PayloadSchema ??
            throw FederationJson.Invalid("A payload schema is required for combined OPC UA/WoT payload validation.");
        var schema = selection.EntryName is { } entryName
            ? ReadEmbeddedDocument(bundle, "schema", entryName, selection.Url, limits, binaryBudget: null, cancellationToken).Document
            : await ReadExternalSchemaAsync(selection, reader, limits, cancellationToken).ConfigureAwait(false);
        await ValidatePayloadAsync(selection, schema, payload, validator, cancellationToken).ConfigureAwait(false);
        return binding;
    }

    private static async ValueTask ValidatePayloadAsync(DescriptorWotPayloadSchema selection, FederationDocument schema,
        FederationDocument payload, DescriptorWotPayloadValidator validator, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var valid = await AwaitCallbackAsync(validator(selection, schema, payload, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (!valid)
        {
            throw FederationJson.Invalid("The WoT event payload does not conform to the selected schema.");
        }
    }

    private static async ValueTask<FederationDocument> ReadExternalSchemaAsync(DescriptorWotPayloadSchema schema,
        DescriptorWotPayloadSchemaReader reader, RegistryJsonLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var document = await AwaitCallbackAsync(reader(schema.Url, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (document is null)
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The selected WoT payload schema is unavailable.");
        }
        if (document.Length > limits.MaxBytes)
        {
            throw FederationJson.Invalid("The selected WoT payload schema exceeds the document byte limit.");
        }
        return WithEffectiveDocumentBase(document, schema.Url, limits);
    }

    private static async ValueTask<T> AwaitCallbackAsync<T>(ValueTask<T> pending, CancellationToken cancellationToken)
    {
        var result = pending.IsCompletedSuccessfully ? pending.Result :
            await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static FederationDocument WithEffectiveDocumentBase(FederationDocument document, string authoredUrl,
        RegistryJsonLimits limits)
    {
        var documentBase = document.Base;
        if (documentBase is null)
        {
            documentBase = document.Origin ?? authoredUrl;
            var fragment = documentBase.IndexOf('#', StringComparison.Ordinal);
            if (fragment >= 0) { documentBase = documentBase[..fragment]; }
        }
        if (documentBase.Length > limits.MaxBytes || Encoding.UTF8.GetByteCount(documentBase) > limits.MaxBytes ||
            documentBase.Contains('#', StringComparison.Ordinal))
        {
            throw FederationJson.Invalid("The Descriptor document base must be a bounded fragment-free absolute URI.");
        }
        _ = FederationJson.AbsoluteUri(documentBase);
        return document.WithBase(documentBase);
    }

    private static JsonElement LinkedDocument(RegistryJson bundle, string mapName, string entryName)
    {
        var map = bundle.RootElement.TryGetProperty(mapName, out var named)
            ? named : bundle.RootElement.GetProperty("entries");
        return map.GetProperty(entryName).GetProperty("document");
    }

    private static (FederationDocument Document, bool HasExactSourceBytes) ReadEmbeddedDocument(
        RegistryJson bundle, string mapName, string entryName, string origin, RegistryJsonLimits limits, FederationReadBudget? binaryBudget,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var linked = LinkedDocument(bundle, mapName, entryName);
        var documentBase = linked.TryGetProperty("baseurl", out var declaredBase) ? declaredBase.GetString()! : origin;
        var hasBytes = linked.TryGetProperty("contentbase64", out var encoded);
        byte[] bytes;
        if (hasBytes)
        {
            var base64 = encoded.GetString()!;
            if (!ScalarValues.IsCanonicalBase64(base64, out var size) || size > limits.MaxBytes)
            {
                throw FederationJson.Invalid("The bundled document bytes exceed the limit or are not canonical Base64.");
            }
            if (binaryBudget is not null)
            {
                binaryBudget.CheckObjectBytes(size);
                binaryBudget.ChargeBytes(size);
            }
            bytes = Convert.FromBase64String(base64);
        }
        else
        {
            var json = linked.GetProperty("content").GetRawText();
            if (Encoding.UTF8.GetByteCount(json) > limits.MaxBytes)
            {
                throw FederationJson.Invalid("The bundled JSON exceeds the document byte limit.");
            }
            bytes = Encoding.UTF8.GetBytes(json);
            _ = RegistryJson.Parse(bytes, limits);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return (new FederationDocument(bytes, linked.GetProperty("contenttype").GetString(), documentBase, origin), hasBytes);
    }

    private static async ValueTask<RegistryJson> AcquireAsync(XRegistryHttpClient client, Uri metadataRequestUri,
        RegistryJson selectedMetadata, bool negotiate, RegistryJsonLimits? limits, CancellationToken cancellationToken,
        EntityTagHeaderValue? ifMatch = null) =>
        (await AcquireHttpResultAsync(client, metadataRequestUri, selectedMetadata, negotiate, limits, cancellationToken, ifMatch)
            .ConfigureAwait(false)).Bundle;

    private static async ValueTask<DescriptorBundleHttpResult> AcquireHttpResultAsync(XRegistryHttpClient client, Uri metadataRequestUri,
        RegistryJson selectedMetadata, bool negotiate, RegistryJsonLimits? limits, CancellationToken cancellationToken,
        EntityTagHeaderValue? ifMatch = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(metadataRequestUri);
        ArgumentNullException.ThrowIfNull(selectedMetadata);
        limits ??= new RegistryJsonLimits();
        limits.Validate();
        var metadata = selectedMetadata.RootElement;
        RegistryDomainRules.ValidateDescriptorBundleMetadata(metadata, cancellationToken);
        var selected = ReadVersion(metadata);
        if (!negotiate && !metadata.TryGetProperty("bundleurl", out _))
        {
            throw new FederationException(FederationErrorCode.Unavailable, "The selected Descriptor does not advertise direct bundle retrieval.");
        }

        var link = negotiate ? "" : metadata.GetProperty("bundleurl").GetString()!;
        var (requestUri, response) = ifMatch is not null
            ? await client.GetLinkIfMatchAsync(metadataRequestUri, link, negotiate ? NegotiatedMediaType : null, ifMatch, cancellationToken).ConfigureAwait(false)
            : negotiate
                ? await client.GetLinkWithAcceptAsync(metadataRequestUri, link, NegotiatedMediaType, cancellationToken).ConfigureAwait(false)
                : await client.GetLinkAsync(metadataRequestUri, link, cancellationToken).ConfigureAwait(false);
        using (response)
        {
            var strongTag = response.ReadStrongEntityTag()?.Tag;
            if (ifMatch is not null && (response.StatusCode == HttpStatusCode.PreconditionFailed ||
                response.StatusCode == HttpStatusCode.OK && strongTag != ifMatch.Tag))
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The Descriptor bundle response did not confirm the requested strong ETag.")
                { HttpStatusCode = (int)response.StatusCode };
            }
            RequireCompleteHttpRepresentation(response, "Descriptor bundle");
            var expectedMediaType = negotiate ? NegotiatedMediaType : "application/json";
            RequireHttpMediaType(response, expectedMediaType, "Descriptor bundle");
            using var document = await response.ReadMetadataWithinLimitAsync(limits.MaxBytes, cancellationToken)
                .ConfigureAwait(false);
            var bundle = RegistryJson.FromElement(document.RootElement, limits);
            ValidateSelectedBundle(metadata, selected, bundle, requireExactPath: !negotiate, limits, cancellationToken);
            if (!negotiate) { ValidateDirectBundleSelfLink(bundle, requestUri); }
            cancellationToken.ThrowIfCancellationRequested();
            return new(bundle, requestUri, strongTag);
        }
    }

    private static void RequireCompleteHttpRepresentation(XRegistryHttpResponse response, string subject)
    {
        if (response.StatusCode != HttpStatusCode.OK)
        {
            throw new HttpRequestException($"The selected {subject} did not return HTTP 200.", null, response.StatusCode);
        }
        if (response.ContentHeaders.NonValidated.Contains("Content-Range"))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                $"A complete {subject} response cannot carry Content-Range.")
            { HttpStatusCode = (int)response.StatusCode };
        }
    }

    private static void RequireHttpMediaType(XRegistryHttpResponse response, string expected, string subject)
    {
        if (!response.ContentHeaders.NonValidated.TryGetValues("Content-Type", out var fields) || fields.Count != 1 ||
            !MediaTypeHeaderValue.TryParse(fields.First(), out var mediaType) ||
            !string.Equals(mediaType.MediaType, expected, StringComparison.OrdinalIgnoreCase) ||
            !HasValidBundleMediaParameters(mediaType))
        {
            throw FederationJson.Invalid($"The {subject} must use one {expected} Content-Type with UTF-8 encoding.");
        }
    }

    private static bool HasValidBundleMediaParameters(MediaTypeHeaderValue mediaType)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in mediaType.Parameters)
        {
            if (parameter.Value is not { Length: > 0 } value || !names.Add(parameter.Name) ||
                parameter.Name.Equals("charset", StringComparison.OrdinalIgnoreCase) &&
                !FederationJson.Unquote(value).Equals("utf-8", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static void ValidateDirectBundleSelfLink(RegistryJson bundle, Uri bundleUri)
    {
        if (bundle.RootElement.TryGetProperty("bundleurl", out var selfLink) &&
            !DocumentUriReference.DocumentIdentityComparer.Equals(bundleUri, FederationJson.AbsoluteUri(selfLink.GetString()!)))
        {
            throw FederationJson.Invalid("The Descriptor bundle self-link does not identify the retrieved bundle.");
        }
    }

    private static void ValidateSelectedBundle(JsonElement metadata, RegistryPath selected, RegistryJson bundle,
        bool requireExactPath, RegistryJsonLimits? limits, CancellationToken cancellationToken)
    {
        try
        {
            RegistryDomainRules.ValidateDescriptorBundle(bundle, limits, cancellationToken);
        }
        catch (RegistryException exception) when (exception.Diagnostic.Code == "byte_limit")
        {
            throw FederationJson.FromCore(exception);
        }
        var actual = ReadVersion(bundle.RootElement, requireExactPath);
        if (actual.ToXid() != selected.ToXid() || !MatchesMetadata(metadata, bundle.RootElement, cancellationToken))
        {
            throw FederationJson.Invalid("The bundle does not describe the selected Descriptor Version and entries.");
        }
    }

    private static RegistryPath ReadVersion(JsonElement value, bool requireExactPath = false)
    {
        if (!value.TryGetProperty("xid", out var xid) || xid.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("descriptorid", out var descriptor) || descriptor.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("versionid", out var version) || version.ValueKind != JsonValueKind.String ||
            !RegistryId.IsValid(version.GetString()))
        {
            throw FederationJson.Invalid("An xRegistry Descriptor must identify its Resource and selected Version.");
        }
        RegistryPath route;
        try { route = RegistryPath.Parse(xid.GetString()!); }
        catch (RegistryException exception) { throw FederationJson.FromCore(exception); }
        if (route.Kind is not (RegistryPathKind.Resource or RegistryPathKind.Version) || route.HasView || !IsDescriptorPath(route) ||
            route.ResourceId!.Value != descriptor.GetString() ||
            (requireExactPath && route.Kind != RegistryPathKind.Version) ||
            (route.Kind == RegistryPathKind.Version && route.VersionId!.Value != version.GetString()))
        {
            throw FederationJson.Invalid("Descriptor identifiers do not agree with the selected XID.");
        }
        return RegistryPath.ForVersion(route.GroupType!, route.GroupId!,
            route.ResourceType!, route.ResourceId, RegistryId.Parse(version.GetString()!));
    }

    private static bool IsDescriptorPath(RegistryPath path) =>
        path.GroupType == "descriptorgroups" && path.ResourceType == "descriptors";

    private static bool MatchesMetadata(JsonElement metadata, JsonElement bundle, CancellationToken token)
    {
        var budget = new FederationReadBudget();
        if (!MatchField("entityid") || !MatchField("entitytype") || !MatchField("opcua") ||
            !MatchField("endpoint") || !MatchField("message") || !MatchField("documentation"))
        {
            return false;
        }
        foreach (var name in new[] { "entries", "thingdescription", "thingmodel", "usdasset", "schema" })
        {
            if (metadata.TryGetProperty(name, out var expected) != bundle.TryGetProperty(name, out var actual)) { return false; }
            if (expected.ValueKind != actual.ValueKind ||
                expected.ValueKind == JsonValueKind.Object && !MatchesEntries(expected, actual, budget, token)) { return false; }
        }
        return true;

        bool MatchField(string name) =>
            metadata.TryGetProperty(name, out var expected) == bundle.TryGetProperty(name, out var actual) &&
            (expected.ValueKind == JsonValueKind.Undefined ||
             FederationJson.EqualBounded(expected, actual, budget, token));
    }

    private static bool MatchesEntries(JsonElement entries, JsonElement actualEntries, FederationReadBudget budget,
        CancellationToken token)
    {
        var expectedEntries = Index(entries);
        var matched = 0;
        foreach (var actualEntry in actualEntries.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (!expectedEntries.TryGetValue(actualEntry.Name, out var expectedEntry))
            {
                return false;
            }
            var expectedFields = Index(expectedEntry);
            var fields = 0;
            foreach (var field in actualEntry.Value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                if (field.NameEquals("document")) { continue; }
                if (!expectedFields.TryGetValue(field.Name, out var expected) ||
                    !FederationJson.EqualBounded(expected, field.Value, budget, token))
                {
                    return false;
                }
                fields++;
            }
            if (fields != expectedFields.Count) { return false; }
            matched++;
        }
        return matched == expectedEntries.Count;

        Dictionary<string, JsonElement> Index(JsonElement value)
        {
            var index = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in value.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                budget.ChargeWork();
                index.Add(field.Name, field.Value);
            }
            return index;
        }
    }
}
