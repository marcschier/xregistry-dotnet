// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json;
using XRegistry.Models;

namespace XRegistry.Federation;

/// <summary>One field association in a composed OpenUSD stage.</summary>
public sealed record DescriptorOpenUsdFieldAssociation(string FieldPointer, string PrimPath);

/// <summary>Associations for one selected asset; unresolved explicit targets are reported separately.</summary>
public sealed record DescriptorOpenUsdAssociationResult(string EntryName, string AssetUrl, string? AnchorPrim,
    IReadOnlyList<DescriptorOpenUsdFieldAssociation> Fields, IReadOnlyList<DescriptorOpenUsdFieldAssociation> UnresolvedFields);

/// <summary>A caller-composed stage retained for the duration of Descriptor association checks.</summary>
public interface IDescriptorOpenUsdStage : IAsyncDisposable
{
    /// <summary>Checks an exact absolute prim path without modifying the stage.</summary>
    bool ContainsPrim(string absolutePath);
}

/// <summary>Composes a stage from the exact selected root asset and transfers ownership of the stage.</summary>
/// <remarks>The callback must use the supplied root bytes and effective base, separately authorize
/// dependencies, and return null if the requested stage cannot be composed.</remarks>
public delegate ValueTask<IDescriptorOpenUsdStage?> DescriptorOpenUsdStageComposer(DescriptorOpenUsdAsset asset,
    CancellationToken cancellationToken);

/// <summary>One authorized Asset Container's root and its Resource or exact Version selections.</summary>
public sealed record DescriptorOpenUsdContainer(IFederationReadSource Source, string? RootIdentifier,
    IReadOnlyList<string> Selections)
{
    /// <summary>Gets the authorized delegated reader, if the selected source declares external documents.</summary>
    public OpenUsdExternalArtifactReader? ResolveExternal { get; init; }
    /// <summary>Optional independent publisher check for every acquired Version. When supplied,
    /// each artifact must pass before composition. A document digest alone is not provenance.</summary>
    public Func<OpenUsdAcquiredArtifact, CancellationToken, ValueTask<bool>>? VerifyProvenance { get; init; }
}

/// <summary>Composes a stage from a matched Descriptor asset and verified declared closure.</summary>
/// <remarks>The callback owns native composition and transfers stage ownership. It must not
/// silently substitute for unresolved authored dependencies.</remarks>
public delegate ValueTask<IDescriptorOpenUsdStage?> DescriptorOpenUsdClosureComposer(DescriptorOpenUsdAsset asset,
    IReadOnlyList<OpenUsdAcquiredArtifact> closure, CancellationToken cancellationToken);

/// <summary>Resolves Descriptor field associations against a caller-supplied composed OpenUSD stage.</summary>
public static class DescriptorOpenUsdAssociations
{
    /// <summary>Acquires the selected root asset, composes its stage, then checks the event's prim associations.</summary>
    /// <remarks>No alternate asset is selected on failure. The composed stage is disposed before returning.</remarks>
    public static async ValueTask<DescriptorOpenUsdAssociationResult> ResolveAsync(RegistryJson metadata, RegistryJson data,
        DescriptorOpenUsdAssetReader reader, DescriptorOpenUsdStageComposer composeStage, RegistryJson? bundle = null,
        string? namedEntry = null, RegistryJsonLimits? limits = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(composeStage);
        budget ??= new();
        var (asset, entry) = await DescriptorBundleAcquirer.AcquireSelectedOpenUsdAssetAsync(metadata, reader, bundle, namedEntry, limits, budget,
            cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var stage = await composeStage(asset, cancellationToken).ConfigureAwait(false);
        return await ResolveStageAsync(data, entry, stage, budget, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Composes a Descriptor asset with its explicitly selected, verified declared closure.</summary>
    /// <remarks>The acquired Descriptor root must agree with the captured root bytes, any captured
    /// base, and the media type when both sides supply one. Composition does not begin if
    /// acquisition, integrity, or root agreement fails.</remarks>
    public static async ValueTask<DescriptorOpenUsdAssociationResult> ResolveFromContainerAsync(RegistryJson metadata,
        RegistryJson data, DescriptorOpenUsdAssetReader reader, DescriptorOpenUsdContainer container,
        DescriptorOpenUsdClosureComposer composeStage, RegistryJson? bundle = null, string? namedEntry = null,
        RegistryJsonLimits? limits = null, FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(composeStage);
        budget ??= new();
        var (asset, entry) = await DescriptorBundleAcquirer.AcquireSelectedOpenUsdAssetAsync(metadata, reader, bundle, namedEntry, limits, budget,
            cancellationToken).ConfigureAwait(false);
        var closure = await OpenUsdDeclaredClosure.AcquireFromSelectionsAsync(container.Source, container.RootIdentifier,
            container.Selections, budget, container.ResolveExternal, cancellationToken).ConfigureAwait(false);
        var root = closure[0].Document;
        cancellationToken.ThrowIfCancellationRequested();
        if (root.Length == asset.Document.Length) { budget.ChargeWork(root.Length); }
        if (root.Length != asset.Document.Length || !root.ExactBytes.SequenceEqual(asset.Document.ExactBytes) ||
            root.Base is { } recordedBase && !string.Equals(recordedBase, asset.Document.Base, StringComparison.Ordinal) ||
            root.ContentType is { } recordedType && asset.Document.ContentType is { } assetType &&
                !FederationJson.SameDocumentMediaType(recordedType, assetType, budget))
        {
            throw new FederationException(FederationErrorCode.IntegrityError,
                "The Descriptor asset disagrees with the captured OpenUSD root bytes, base, or media type.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (container.VerifyProvenance is { } verify)
        {
            foreach (var artifact in closure)
            {
                budget.ChargeWork(artifact.Document.Length + 1);
                var pending = verify(artifact, cancellationToken);
                var accepted = pending.IsCompletedSuccessfully ? pending.Result :
                    await pending.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!accepted)
                {
                    throw new FederationException(FederationErrorCode.PolicyDenied,
                        "An OpenUSD artifact failed the configured publisher policy.");
                }
            }
            OpenUsdDeclaredClosure.RecheckRetainedArtifactPolicies(container.Source, closure, budget, cancellationToken);
        }
        var stage = await composeStage(asset, closure, cancellationToken).ConfigureAwait(false);
        return await ResolveStageAsync(data, entry, stage, budget, cancellationToken,
            () => OpenUsdDeclaredClosure.RecheckRetainedArtifactPolicies(container.Source, closure, budget, cancellationToken))
            .ConfigureAwait(false);
    }

    private static async ValueTask<DescriptorOpenUsdAssociationResult> ResolveStageAsync(RegistryJson data,
        JsonProperty entry, IDescriptorOpenUsdStage? stage, FederationReadBudget budget, CancellationToken cancellationToken,
        Action? recheckPolicy = null)
    {
        if (stage is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new FederationException(FederationErrorCode.Unavailable, "The selected OpenUSD asset could not be composed.");
        }
        DescriptorOpenUsdAssociationResult result;
        Exception? associationFailure = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            recheckPolicy?.Invoke();
            result = ResolveSelectedEntry(entry, data, (_, path) => stage.ContainsPrim(path), budget, cancellationToken);
        }
        catch (Exception exception)
        {
            associationFailure = exception;
            throw;
        }
        finally
        {
            try { await stage.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanupFailure) when (associationFailure is not null)
            {
                associationFailure.Data["DescriptorOpenUsd.StageDisposeFailure"] = cleanupFailure;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        recheckPolicy?.Invoke();
        return result;
    }

    /// <summary>Selects an exact asset entry and checks its prim associations without changing the stage.</summary>
    /// <remarks>The callback must check exact absolute prim paths in the stage composed for the selected asset
    /// URL, including its authorized dependencies. The resolver does not retrieve or compose assets.</remarks>
    public static DescriptorOpenUsdAssociationResult Resolve(RegistryJson metadata, RegistryJson data,
        Func<string, string, bool> primExists, string? namedEntry = null, FederationReadBudget? budget = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(primExists);
        budget ??= new();
        return ResolveSelectedEntry(SelectAsset(metadata, namedEntry, budget, cancellationToken), data, primExists,
            budget, cancellationToken);
    }

    private static DescriptorOpenUsdAssociationResult ResolveSelectedEntry(JsonProperty asset, RegistryJson data,
        Func<string, string, bool> primExists, FederationReadBudget budget, CancellationToken cancellationToken)
    {
        var url = asset.Value.GetProperty("url").GetString()!;
        long resultBytes = (long)Encoding.UTF8.GetByteCount(asset.Name) + Encoding.UTF8.GetByteCount(url);
        budget.CheckResultBytes(resultBytes);
        if (!asset.Value.TryGetProperty("primpath", out var anchorValue))
        {
            return new(asset.Name, url, null, [], []);
        }

        var anchor = anchorValue.GetString()!;
        resultBytes += Encoding.UTF8.GetByteCount(anchor);
        budget.CheckResultBytes(resultBytes);
        if (!Exists(anchor)) { throw FederationJson.Invalid("The OpenUSD anchor prim is not present in the composed stage."); }
        var explicitFields = new HashSet<string>(StringComparer.Ordinal);
        var mapped = new List<DescriptorOpenUsdFieldAssociation>();
        var unresolved = new List<DescriptorOpenUsdFieldAssociation>();
        if (asset.Value.TryGetProperty("fieldmappings", out var mappings))
        {
            foreach (var mapping in mappings.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var pointer = mapping.GetProperty("field").GetString()!;
                budget.ChargeWork(pointer.Length + 1L);
                explicitFields.Add(pointer);
                if (!ContainsField(data.RootElement, pointer, budget, cancellationToken)) { continue; }
                var path = anchor + "/" + mapping.GetProperty("prim").GetString();
                AddAssociation(Exists(path) ? mapped : unresolved, pointer, path);
            }
        }
        if (asset.Value.TryGetProperty("fieldmode", out _) && data.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in data.RootElement.EnumerateObject())
            {
                cancellationToken.ThrowIfCancellationRequested();
                budget.ChargeWork(field.Name.Length + 1L);
                if (!RegistryDomainRules.IsPortableOpenUsdPrimName(field.Name))
                {
                    continue;
                }
                var pointer = "/" + field.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                if (explicitFields.Contains(pointer)) { continue; }
                var path = anchor + "/" + field.Name;
                if (Exists(path)) { AddAssociation(mapped, pointer, path); }
            }
        }
        return new(asset.Name, url, anchor, mapped.AsReadOnly(), unresolved.AsReadOnly());

        void AddAssociation(List<DescriptorOpenUsdFieldAssociation> associations, string pointer, string path)
        {
            resultBytes += (long)Encoding.UTF8.GetByteCount(pointer) + Encoding.UTF8.GetByteCount(path);
            budget.CheckResultBytes(resultBytes);
            associations.Add(new(pointer, path));
        }

        bool Exists(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork(path.Length + 1L);
            var exists = primExists(url, path);
            cancellationToken.ThrowIfCancellationRequested();
            return exists;
        }
    }

    internal static JsonProperty SelectAsset(RegistryJson metadata, string? namedEntry, FederationReadBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        FederationJson.CountWork(metadata.RootElement, budget, cancellationToken);
        RegistryDomainRules.ValidateDescriptorMetadata(metadata.RootElement, cancellationToken);
        if (!metadata.RootElement.TryGetProperty("usdasset", out var assets) || assets.ValueKind != JsonValueKind.Object)
        {
            throw FederationJson.Invalid("The Descriptor has no usdasset map.");
        }
        foreach (var entry in assets.EnumerateObject())
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (entry.Name == namedEntry) { return entry; }
        }
        throw FederationJson.Invalid("Select an OpenUSD asset by its exact agreed name; there is no default.");
    }

    private static bool ContainsField(JsonElement value, string pointer, FederationReadBudget budget, CancellationToken token)
    {
        budget.CheckDepth(FederationJson.CountPointerDepth(pointer, token));
        foreach (var encoded in pointer[1..].Split('/'))
        {
            token.ThrowIfCancellationRequested();
            budget.ChargeWork(encoded.Length + 1L);
            var part = encoded.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            if (value.ValueKind == JsonValueKind.Object)
            {
                var next = default(JsonElement);
                foreach (var property in value.EnumerateObject())
                {
                    token.ThrowIfCancellationRequested();
                    budget.ChargeWork(part.Length + 1L);
                    if (property.NameEquals(part)) { next = property.Value; break; }
                }
                if (next.ValueKind == JsonValueKind.Undefined) { return false; }
                value = next;
            }
            else if (value.ValueKind == JsonValueKind.Array && part.Length > 0 &&
                (part.Length == 1 || part[0] != '0') && part.AsSpan().IndexOfAnyExceptInRange('0', '9') < 0 &&
                int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < value.GetArrayLength())
            {
                budget.ChargeWork(index + 1L);
                value = value[index];
            }
            else { return false; }
        }
        return true;
    }
}
