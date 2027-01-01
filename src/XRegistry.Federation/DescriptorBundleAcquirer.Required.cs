// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>A representation required by the agreed event or catalog profile. Name selects an
/// exact map entry. Plan selects the corresponding WoT plan rather than the document.</summary>
public sealed record DescriptorRequiredLink(string Property, string? Name = null, bool Plan = false);

/// <summary>The exact authorized bytes of one required representation, not permission to invoke it.</summary>
public sealed record DescriptorRepresentation(DescriptorRequiredLink Link, Uri Url, FederationDocument Document);

/// <summary>Validated Descriptor metadata and all representations required for this use.</summary>
public sealed record DescriptorUse(RegistryJson Metadata, IReadOnlyList<DescriptorRepresentation> Representations);

/// <summary>Validate the complete Descriptor against any additional applicable schemas and event rules.
/// Return null on rejection or the exact links required by this profile, in processing order.</summary>
public delegate IReadOnlyList<DescriptorRequiredLink>? DescriptorUseProfile(RegistryJson descriptor);

public static partial class DescriptorBundleAcquirer
{
    /// <summary>Retrieves a Descriptor, checks its media type and complete object, applies the
    /// event profile and validates all selected links before returning anything for use.</summary>
    /// <remarks>The reader must authorize each destination, redirect and credential scope independently.
    /// No unselected link is read. The validator must check the exact bytes under the selected domain profile.</remarks>
    public static async ValueTask<DescriptorUse> AcquireForUseAsync(string describedBy, DescriptorUseProfile profile,
        DescriptorCorrelationReader reader, Func<DescriptorRepresentation, CancellationToken, ValueTask<bool>> validate,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(validate);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var url = ReadDescribedByUrl(describedBy);
        budget.ChargeRequest();
        var descriptor = await AwaitCallbackAsync(reader(url, cancellationToken), cancellationToken).ConfigureAwait(false)
            ?? throw new FederationException(FederationErrorCode.Unavailable, "The describedby Descriptor is unavailable.");
        budget.CheckObjectBytes(descriptor.Length);
        budget.ReserveObject(descriptor.Length);
        RequireDescriptorJson(descriptor, "The describedby Descriptor metadata");
        var metadata = RegistryJson.Parse(descriptor.ExactBytes, DocumentLimits(budget));
        return await VerifyRequiredLinksAsync(metadata, profile, reader, validate, budget, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Checks an already acquired or staged Descriptor, including every required linked
    /// representation. A publisher can supply staged bytes through the reader before committing.</summary>
    public static async ValueTask<DescriptorUse> VerifyRequiredLinksAsync(RegistryJson metadata, DescriptorUseProfile profile,
        DescriptorCorrelationReader reader, Func<DescriptorRepresentation, CancellationToken, ValueTask<bool>> validate,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(validate);
        cancellationToken.ThrowIfCancellationRequested();
        budget ??= new();
        var limits = DocumentLimits(budget);
        var root = metadata.RootElement;
        long total = RegistryJson.ValidateElement(root, limits);
        budget.CheckResultBytes(total);
        FederationJson.CountWork(root, budget, cancellationToken);
        RegistryDomainRules.ValidateDescriptorDocument(root, cancellationToken);
        var required = profile(metadata) ?? throw FederationJson.Invalid("The Descriptor failed the selected profile.");
        var selected = new List<(DescriptorRequiredLink Link, Uri Url, JsonElement Entry)>();
        var seen = new HashSet<DescriptorRequiredLink>();
        foreach (var link in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (link is null || !seen.Add(link)) { throw FederationJson.Invalid("A required Descriptor selection is missing or repeated."); }
            var named = link.Property is "thingdescription" or "thingmodel" or "usdasset" or "schema";
            if ((named ? string.IsNullOrEmpty(link.Name) : link.Name is not null ||
                    link.Property is not ("documentation" or "endpoint" or "message")) ||
                link.Plan && link.Property is not ("thingdescription" or "thingmodel"))
            {
                throw FederationJson.Invalid("Invalid required Descriptor property or entry name.");
            }
            var entry = named ? FederationJson.Required(FederationJson.Required(root, link.Property), link.Name!) : root;
            var address = FederationJson.String(entry, named ? link.Plan ? "planurl" : "url" : link.Property);
            budget.ChargeWork(address.Length);
            selected.Add((link, ReadDescribedByUrl(address), entry));
        }

        var accepted = new List<DescriptorRepresentation>();
        foreach (var (link, url, entry) in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeRequest();
            var document = await AwaitCallbackAsync(reader(url, cancellationToken), cancellationToken).ConfigureAwait(false)
                ?? throw new FederationException(FederationErrorCode.Unavailable, "A required Descriptor representation is unavailable.");
            budget.CheckObjectBytes(document.Length);
            budget.ReserveObject(document.Length);
            total += document.Length;
            budget.CheckResultBytes(total);
            var representation = new DescriptorRepresentation(link, url,
                WithEffectiveDocumentBase(document, url.OriginalString, limits));
            if (!link.Plan && link.Property is "thingdescription" or "thingmodel")
            {
                ValidateWotDocumentMediaType(document);
                var view = RegistryJson.Parse(document.ExactBytes, limits);
                FederationJson.CountWork(view.RootElement, budget, cancellationToken);
                _ = RegistryDomainRules.SelectDescriptorAffordance(entry, view.RootElement);
            }
            if (!await AwaitCallbackAsync(validate(representation, cancellationToken), cancellationToken).ConfigureAwait(false))
            {
                throw FederationJson.Invalid("A required Descriptor representation failed profile validation.");
            }
            accepted.Add(representation);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(metadata, accepted.AsReadOnly());
    }

    private static RegistryJsonLimits DocumentLimits(FederationReadBudget budget) =>
        new() { MaxBytes = budget.Limits.MaxObjectBytes, MaxDepth = budget.Limits.MaxJsonDepth };
}
