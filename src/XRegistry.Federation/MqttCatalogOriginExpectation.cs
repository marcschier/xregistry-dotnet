// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;

namespace XRegistry.Federation;

/// <summary>Independently established evidence about how the serving Registry selected an MQTT reply origin.</summary>
public sealed class MqttCatalogOriginExpectation
{
    private MqttCatalogOriginExpectation(string? descriptionVersionXid, CatalogAdvertisement? advertisement)
    {
        DescriptionVersionXid = descriptionVersionXid;
        Advertisement = advertisement;
    }

    /// <summary>Evidence that the serving Registry selected the source without a catalog.</summary>
    public static MqttCatalogOriginExpectation NoCatalog { get; } = new(null, null);

    /// <summary>Creates evidence from the exact selected description Version and advertisement.</summary>
    public static MqttCatalogOriginExpectation ForCatalog(string descriptionVersionXid, CatalogAdvertisement advertisement)
    {
        ArgumentNullException.ThrowIfNull(advertisement);
        if (RegistryPath.Parse(descriptionVersionXid) is not { Kind: RegistryPathKind.Version, IsDetails: false })
        {
            throw new ArgumentException("Expected an exact catalog-description Version XID.", nameof(descriptionVersionXid));
        }
        return new(descriptionVersionXid, advertisement);
    }

    private string? DescriptionVersionXid { get; }
    private CatalogAdvertisement? Advertisement { get; }

    internal static void Validate(JsonElement result, RegistryPath target,
        Func<RegistryPath, string?, MqttCatalogOriginExpectation?>? expectation, CancellationToken cancellationToken)
    {
        if (expectation is null || result.ValueKind != JsonValueKind.Object) { return; }
        var budget = new FederationReadBudget();
        if (result.TryGetProperty("origin", out var origin))
        {
            Check(origin, member: null);
        }
        if (result.TryGetProperty("memberorigins", out var members))
        {
            foreach (var member in members.EnumerateObject()) { Check(member.Value, member.Name); }
        }

        void Check(JsonElement reported, string? member)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(1L + (member?.Length ?? 0));
            var known = expectation(target, member);
            cancellationToken.ThrowIfCancellationRequested();
            if (known is null) { return; }
            var hasCatalog = reported.TryGetProperty("catalog", out var catalog);
            if (known.Advertisement is { } expected
                ? !hasCatalog || !FederationSyntax.SameXid(catalog.GetProperty("selectedxid").GetString()!,
                    known.DescriptionVersionXid!) ||
                    !FederationJson.EqualBounded(catalog.GetProperty("advertisement"), expected.Data,
                        budget, cancellationToken)
                : hasCatalog)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                    "The MQTT reply's catalog origin contradicts the known serving Registry selection.");
            }
        }
    }
}
