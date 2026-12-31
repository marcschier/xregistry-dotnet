// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Collections.ObjectModel;
using System.Text;
using XRegistry.Federation;

namespace XRegistry.Bindings.Oci;

/// <summary>Owned coherent producer input: portable entity records plus exactly the embedded Version documents.</summary>
/// <remarks>
/// Capture records under the source's coherent-read contract before constructing this input. This type
/// copies collections and retains only immutable owned values; later caller collection changes cannot
/// tear a publication. It does not infer a global snapshot from a Registry epoch or fetch include/document URIs.
/// Records use the published OCI record schema, including the Registry's model, original source and modelresolved.
/// </remarks>
public sealed class OciSnapshotInput
{
    /// <summary>Resolves a source Version's external locator before writing its portable config.</summary>
    /// <remarks>Use the original retrieval base of the locator, not the document's internal base or
    /// the destination repository. An already absolute locator retains its original spelling.</remarks>
    public static string ResolveExternalLocator(string reference, Uri? retrievalBase)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var budget = new FederationReadBudget(OciWriteOptions.DefaultLimits);
        if (FederationJson.DocumentUrlReference(reference, budget, default)) { return reference; }
        if (retrievalBase is not { IsAbsoluteUri: true })
        {
            throw OciJson.Invalid("A relative external locator requires its original absolute retrieval base.");
        }
        FederationJson.DocumentAbsoluteReference(retrievalBase.OriginalString, budget, default);
        if (!DocumentUriReference.TryResolve(retrievalBase, reference, out var resolved))
        {
            throw OciJson.Invalid("The external locator cannot be resolved against its retrieval base.");
        }
        var locator = DocumentUriReference.ResolveSpelling(retrievalBase, reference, resolved);
        FederationJson.DocumentAbsoluteReference(locator, budget, default);
        return locator;
    }

    /// <summary>Captures input between two observations of the same source-wide generation.</summary>
    /// <remarks>The source must issue a new, never reused token for every visible change, including
    /// configuration and document changes. A Registry epoch, tag or per-entity validator is insufficient.
    /// The capture callback must acquire and copy all records and bytes before returning.</remarks>
    public static async ValueTask<OciSnapshotInput> CaptureAsync(
        Func<CancellationToken, ValueTask<string>> readGeneration,
        Func<CancellationToken, ValueTask<OciSnapshotInput>> capture,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(readGeneration);
        ArgumentNullException.ThrowIfNull(capture);
        cancellationToken.ThrowIfCancellationRequested();
        var initial = await readGeneration(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(initial))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The source supplied no generation for the OCI capture.");
        }
        var input = await capture(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The OCI capture returned no input.");
        cancellationToken.ThrowIfCancellationRequested();
        var final = await readGeneration(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(initial, final, StringComparison.Ordinal))
        {
            throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                "The source generation changed during OCI capture.");
        }
        return input;
    }

    /// <summary>Captures immutable records and exact documents under finite input bounds.</summary>
    public OciSnapshotInput(IReadOnlyList<RegistryJson> records,
        IReadOnlyDictionary<string, FederationDocument>? documents = null, FederationReadLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        var budget = new FederationReadBudget(limits ?? OciWriteOptions.DefaultLimits);
        var captured = new List<RegistryJson>();
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            budget.ChargeObject();
            var size = Encoding.UTF8.GetByteCount(record.RootElement.GetRawText());
            budget.CheckObjectBytes(size);
            budget.ChargeBytes(size);
            captured.Add(record);
        }
        var blobs = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
        if (documents is not null)
        {
            foreach (var item in documents)
            {
                ArgumentNullException.ThrowIfNull(item.Value);
                OciFormat.Xid(item.Key);
                budget.ChargeObject();
                budget.CheckObjectBytes(item.Value.Length);
                budget.ChargeBytes(item.Value.Length);
                if (!blobs.TryAdd(item.Key, item.Value)) { throw OciJson.Invalid("Duplicate producer document XID."); }
            }
        }
        Records = captured.AsReadOnly();
        Documents = new ReadOnlyDictionary<string, FederationDocument>(blobs);
    }

    /// <summary>The immutable captured portable configs; exactly one record describes the Registry root.</summary>
    public ReadOnlyCollection<RegistryJson> Records { get; }
    /// <summary>The complete exact-byte map for embedded Versions, never placeholders for absent content.</summary>
    public IReadOnlyDictionary<string, FederationDocument> Documents { get; }
}

/// <summary>Deterministic producer partition choices and finite staging/validation budgets.</summary>
public sealed record OciWriteOptions
{
    internal static FederationReadLimits DefaultLimits { get; } = new(
        maxTotalBytes: 256 * 1024 * 1024, maxRequests: 32_768, maxObjects: 32_768, maxWork: 4_000_000);

    /// <summary>Maximum descriptors per routing index, from 2 through the normative 256. Fixed controls are not reduced by this choice.</summary>
    public int MaxDescriptorsPerIndex { get; init; } = 256;
    /// <summary>Maximum exact bytes per index, including fixed entity indexes; at most the normative 1,048,576.</summary>
    public int MaxIndexBytes { get; init; } = 1_048_576;
    /// <summary>Finite cumulative input, staging and complete validation bounds for one producer operation.</summary>
    public FederationReadLimits Limits { get; init; } = DefaultLimits;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxDescriptorsPerIndex, 2);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxDescriptorsPerIndex, OciFormat.MaxDescriptors);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxIndexBytes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxIndexBytes, OciFormat.MaxIndexBytes);
        ArgumentNullException.ThrowIfNull(Limits);
    }
}
