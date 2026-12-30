// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XRegistry.Federation;

namespace XRegistry.Bindings.Oci;

/// <summary>Choices for an incremental and concurrent publication of a snapshot package.</summary>
public sealed record OciPublishOptions
{
    /// <summary>
    /// A reference (tag or digest) in the publication destination that selects a Registry root published earlier with
    /// its closure first, as <see cref="OciSnapshotPackage.PublishAsync(IOciPublisher, string, FederationReadBudget?, CancellationToken)"/>
    /// does. Every object that root reaches is treated as present and is not stored again; only the indexes and manifests
    /// of that root which this package does not contain are read. Absent: nothing is assumed present.
    /// </summary>
    /// <remarks>
    /// A present index or manifest stands for its whole closure. This holds for a root that was committed only after its
    /// closure, and for registries that refuse manifests with missing descendants. A previous root whose closure turns out
    /// to be incomplete fails the publication instead of being repaired.
    /// </remarks>
    public string? PreviousReference { get; init; }

    /// <summary>
    /// The reader that resolves <see cref="PreviousReference"/>. It must have the publisher's context, so the previous root
    /// is read from the publication destination; an <see cref="OciDistributionClient"/> is both.
    /// </summary>
    public IOciObjectReader? Destination { get; init; }

    /// <summary>
    /// Maximum concurrent reads and publisher calls. Blobs, then indexes and manifests level by level from the leaves up,
    /// are published concurrently within a level; a level starts only after the previous one completed, and the reference
    /// is committed last. 1 publishes sequentially.
    /// </summary>
    public int MaxConcurrency { get; init; } = 1;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxConcurrency, 256);
        if (PreviousReference is not null)
        {
            OciFormat.Reference(PreviousReference);
            if (Destination is null)
            {
                throw new ArgumentException("A previous reference requires a destination reader.", nameof(Destination));
            }
        }
    }
}

/// <summary>What an incremental publication stored, reused and read.</summary>
/// <param name="BlobsPublished">Blobs passed to the publisher.</param>
/// <param name="ManifestsPublished">Indexes and manifests passed to the publisher, the root included.</param>
/// <param name="ObjectsReused">Objects of this package that the previous root already reaches.</param>
/// <param name="PreviousManifestsRead">Indexes and manifests read from the destination, the previous root included.</param>
public sealed record OciPublishResult(int BlobsPublished, int ManifestsPublished, int ObjectsReused, int PreviousManifestsRead);

public sealed partial class OciSnapshotPackage
{
    /// <summary>
    /// Publishes the objects of this package that the previous root does not reach, blobs first, then indexes and
    /// manifests from the leaves up, and finally the explicitly selected reference.
    /// </summary>
    /// <remarks>
    /// A failure leaves at most unreferenced immutable objects; it never retries at another root or silently advances a
    /// tag. Whether the publisher checks for an existing blob before uploading it stays its own choice, such as
    /// <see cref="OciDistributionOptions.ReuseExistingBlobs"/>; without a previous root that check usually finds nothing.
    /// </remarks>
    public async ValueTask<OciPublishResult> PublishAsync(IOciPublisher publisher, string reference, OciPublishOptions options,
        FederationReadBudget? budget = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        OciFormat.Reference(reference);
        if (OciFormat.IsDigest(reference) && reference != RootDigest) { throw OciObjectSession.Integrity(); }
        budget ??= new(OciWriteOptions.DefaultLimits);
        var context = publisher.Context;
        if (options.Destination is { } destination && destination.Context != context)
        {
            throw new FederationException(FederationErrorCode.PolicyDenied,
                "The previous root must be read from the authorized publication destination.");
        }
        budget.ChargeSource();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.MaxConcurrency, CancellationToken = cancellationToken };
        var objects = Objects.ToDictionary(o => (o.IsManifest, o.Digest));
        var children = Objects.Where(o => o.IsManifest).ToDictionary(o => o.Digest, o => Descriptors(o.Memory), StringComparer.Ordinal);

        var (present, read) = options.PreviousReference is { } previous
            ? await PresentAsync(options.Destination!, previous, objects, children, budget, parallel, Check).ConfigureAwait(false)
            : ([], 0);

        // The indexes and manifests to store: from the root down, each one not present, with its descendants.
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([RootDigest]);
        while (pending.TryPop(out var digest))
        {
            if (present.Contains((true, digest)) || !missing.Add(digest)) { continue; }
            foreach (var child in children[digest].Where(c => c.Manifest)) { pending.Push(child.Digest); }
        }

        var referenced = missing.SelectMany(m => children[m]).Where(c => !c.Manifest).Select(c => c.Digest).ToHashSet(StringComparer.Ordinal);
        var blobs = Objects.Where(o => !o.IsManifest && referenced.Contains(o.Digest) && !present.Contains((false, o.Digest))).ToList();
        await PutLevelAsync(blobs).ConfigureAwait(false);

        var heights = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var level in Objects.Where(o => missing.Contains(o.Digest) && o.IsManifest)
            .GroupBy(o => Height(o.Digest)).OrderBy(g => g.Key))
        {
            await PutLevelAsync([.. level]).ConfigureAwait(false);
        }

        budget.ChargeRequest();
        Check();
        await publisher.CommitReferenceAsync(reference, Root, cancellationToken).ConfigureAwait(false);
        Check();
        return new(blobs.Count, missing.Count, Objects.Count(o => present.Contains((o.IsManifest, o.Digest))), read);

        int Height(string digest)
        {
            if (!heights.TryGetValue(digest, out var height))
            {
                height = children[digest].Where(c => c.Manifest && missing.Contains(c.Digest))
                    .Select(c => Height(c.Digest) + 1).DefaultIfEmpty(0).Max();
                heights[digest] = height;
            }
            return height;
        }

        async ValueTask PutLevelAsync(List<OciSnapshotObject> level)
        {
            await Parallel.ForEachAsync(level, parallel, async (item, token) =>
            {
                Check();
                budget.CheckObjectBytes(item.Size);
                budget.ChargeObject();
                budget.ChargeBytes(item.Size);
                budget.ChargeRequest();
                if (item.IsManifest) { await publisher.PutManifestAsync(item, token).ConfigureAwait(false); }
                else { await publisher.PutBlobAsync(item, token).ConfigureAwait(false); }
                Check();
            }).ConfigureAwait(false);
        }

        void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            budget.ChargeWork();
            if (context != publisher.Context)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The authorized OCI publication destination changed.");
            }
        }
    }

    /// <summary>
    /// The objects the previous root reaches, as far as this publication needs them. An index or manifest of the previous
    /// root that this package also contains has the same closure in both and is not read; one it does not contain is read,
    /// and so on down, as long as a level does not take more reads than objects of this package remain unknown.
    /// </summary>
    private static async ValueTask<(HashSet<(bool, string)> Present, int Read)> PresentAsync(IOciObjectReader destination,
        string reference, Dictionary<(bool, string), OciSnapshotObject> objects, Dictionary<string, HashSet<(bool Manifest, string Digest)>> children,
        FederationReadBudget budget, ParallelOptions parallel, Action check)
    {
        check();
        budget.ChargeRequest();
        var response = await destination.OpenManifestAsync(reference, parallel.CancellationToken).ConfigureAwait(false);
        if (response is null) { return ([], 0); }
        byte[] root;
        await using (response.ConfigureAwait(false))
        {
            root = await OciObjectSession.ReadAsync(response.Content, budget, OciFormat.MaxIndexBytes, parallel.CancellationToken,
                response.ContentLength).ConfigureAwait(false);
        }
        var rootDigest = OciObjectSession.Hash(root);
        if (OciFormat.IsDigest(reference) && reference != rootDigest) { throw OciObjectSession.Integrity(); }
        OciObjectSession.VerifyHeader(root, response.ContentDigest);

        var present = new HashSet<(bool, string)>();
        var read = 1;
        var level = new List<byte[]> { root };
        Reach((true, rootDigest));
        while (level.Count > 0)
        {
            var next = new List<(string Digest, long Size)>();
            foreach (var manifest in level)
            {
                foreach (var (digest, size, isManifest) in SizedDescriptors(manifest))
                {
                    if (isManifest && !objects.ContainsKey((true, digest)) && !present.Contains((true, digest))) { next.Add((digest, size)); }
                    Reach((isManifest, digest));
                }
            }
            // Reading a level pays only while it can save as much: each read costs a request, and at best saves one
            // store of an object of this package that is not known to be present yet. Below that, a shrinking
            // snapshot stores what it might share instead of reading the part that was removed.
            if (next.Count > objects.Keys.Count(key => !present.Contains(key))) { break; }
            var bytes = new byte[next.Count][];
            await Parallel.ForEachAsync(Enumerable.Range(0, next.Count), parallel, async (i, token) =>
            {
                check();
                budget.ChargeRequest();
                var (digest, size) = next[i];
                var item = await destination.OpenManifestAsync(digest, token).ConfigureAwait(false) ??
                    throw new FederationException(FederationErrorCode.InconsistentSnapshot,
                        "The previous root reaches an index or manifest the destination does not hold.");
                await using (item.ConfigureAwait(false))
                {
                    bytes[i] = await OciObjectSession.ReadAsync(item.Content, budget, OciFormat.MaxIndexBytes, token, size).ConfigureAwait(false);
                }
                if (bytes[i].LongLength != size || OciObjectSession.Hash(bytes[i]) != digest) { throw OciObjectSession.Integrity(); }
            }).ConfigureAwait(false);
            read += next.Count;
            level = [.. bytes];
        }
        return (present, read);

        // A reached object that this package contains brings its closure in the package along, without reads.
        void Reach((bool Manifest, string Digest) item)
        {
            var pending = new Stack<(bool Manifest, string Digest)>([item]);
            while (pending.TryPop(out var current))
            {
                if (!present.Add(current) || !current.Manifest || !children.TryGetValue(current.Digest, out var descendants)) { continue; }
                foreach (var child in descendants) { pending.Push(child); }
            }
        }
    }

    private static HashSet<(bool Manifest, string Digest)> Descriptors(ReadOnlyMemory<byte> manifest) =>
        [.. SizedDescriptors(manifest).Select(d => (d.Manifest, d.Digest))];

    /// <summary>The ordinary descriptors of an index (its manifests) or a manifest (its config and layers).</summary>
    private static List<(string Digest, long Size, bool Manifest)> SizedDescriptors(ReadOnlyMemory<byte> manifest)
    {
        try { return Parse(manifest); }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw OciJson.Invalid("An index or manifest has no valid ordinary descriptors.");
        }
    }

    private static List<(string Digest, long Size, bool Manifest)> Parse(ReadOnlyMemory<byte> manifest)
    {
        using var json = JsonDocument.Parse(manifest);
        var root = json.RootElement;
        var result = new List<(string, long, bool)>();
        if (root.TryGetProperty("manifests", out var manifests))
        {
            foreach (var item in manifests.EnumerateArray()) { result.Add(Descriptor(item, true)); }
        }
        else
        {
            result.Add(Descriptor(root.GetProperty("config"), false));
            if (root.TryGetProperty("layers", out var layers))
            {
                foreach (var item in layers.EnumerateArray()) { result.Add(Descriptor(item, false)); }
            }
        }
        return result;

        static (string, long, bool) Descriptor(JsonElement item, bool manifest)
        {
            var digest = item.GetProperty("digest").GetString() ?? throw OciJson.Invalid("A descriptor requires a digest.");
            OciFormat.Digest(digest);
            var size = item.GetProperty("size").GetInt64();
            if (size < 0) { throw OciObjectSession.Integrity(); }
            return (digest, size, manifest);
        }
    }
}
