// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciBootstrapTests
{
    [Test]
    [Arguments("before", 0)]
    [Arguments("missing", 1)]
    [Arguments("close", 1)]
    public async Task CancelledLayoutBootstrapDoesNotAcceptMissingOrClosedEntrypoints(string phase, int requests)
    {
        using var cancellation = new CancellationTokenSource();
        if (phase == "before") { cancellation.Cancel(); }
        var budget = new FederationReadBudget();
        var reader = new CancellingBootstrapReader(phase, cancellation);
        var failure = await Assert.That(async () =>
                await OciLayout.BootstrapAsync(reader, "index.json", budget, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(budget.Requests).IsEqualTo((long)requests);
        await Assert.That(reader.Opens).IsEqualTo(requests);
    }

    private sealed class CancellingBootstrapReader(string phase, CancellationTokenSource cancellation) : IDocumentTreeReader
    {
        public NativeRegistryContext Context { get; } = new("file", "file:///fixtures/oci/");
        internal int Opens { get; private set; }

        public ValueTask<Stream?> OpenReadAsync(string rootRelativePath, CancellationToken cancellationToken = default)
        {
            Opens++;
            if (phase == "missing")
            {
                cancellation.Cancel();
                return ValueTask.FromResult<Stream?>(null);
            }
            return ValueTask.FromResult<Stream?>(new CancelOnClose(cancellation));
        }

        private sealed class CancelOnClose(CancellationTokenSource source) : MemoryStream("{}"u8.ToArray(), writable: false)
        {
            protected override void Dispose(bool disposing)
            {
                if (disposing) { source.Cancel(); }
                base.Dispose(disposing);
            }
        }
    }

    internal const string Offline = "sha256:c937f902c54ca9c63e510bab3b4ec07ec3775ad338ac030ac93d916a736efba6";
    internal const string Linked = "sha256:dff871378d2678ee851fb7d97bae5a6b69b05c3d668f224a2f97127e8e8dee88";

    [Test]
    [Arguments("offline", Offline, "offline-complete")]
    [Arguments("linked", Linked, "linked")]
    public async Task FrozenRootsPinExactBytesAndPreserveCapturedModel(string reference, string digest, string snapshotClass)
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, reference);
        await Assert.That(snapshot.RootDigest).IsEqualTo(digest);
        await Assert.That(snapshot.Context.Revision).IsEqualTo(digest);
        await Assert.That(snapshot.Context.Source).IsEqualTo("file:///fixtures/oci/");
        await Assert.That(snapshot.Context.RequestedRevision).IsEqualTo(reference);
        await Assert.That(snapshot.Context.IsImmutable).IsTrue();
        await Assert.That(snapshot.SnapshotClass).IsEqualTo(snapshotClass);
        await Assert.That(snapshot.ModelSource.GetProperty("groups").GetProperty("imports")
            .GetProperty("ximportresources")[0].GetString()).IsEqualTo("/dirs/files");
        await Assert.That(snapshot.ResolvedModelSource.GetProperty("groups").GetProperty("imports")
            .GetProperty("ximportresources")[0].GetString()).IsEqualTo("/dirs/files");
        await Assert.That(ReferenceEquals(snapshot.Model.Groups["dirs"].Resources["files"],
            snapshot.Model.Groups["imports"].Resources["files"])).IsTrue();
        await Assert.That(snapshot.Model.Groups["dirs"].Resources["notes"].HasDocument).IsFalse();
        await Assert.That(FederationCapabilities.GetResolutionOwner(snapshot.Capabilities))
            .IsEqualTo(FederationResolutionOwner.Consumer);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
        await Assert.That(tree.Reads.Count).IsEqualTo(5);
    }

    [Test]
    [Arguments("mediaType", true)]
    [Arguments("artifactType", true)]
    [Arguments("mediaType", false)]
    [Arguments("artifactType", false)]
    public async Task TaggedLayoutSelectionIgnoresEntriesThatDoNotAdvertiseRegistryRoots(string field, bool eligible)
    {
        var tree = MemoryLayout.Load();
        var index = JsonNode.Parse(tree.Files["index.json"])!;
        var entries = index["manifests"]!.AsArray();
        var other = entries[0]!.DeepClone();
        other[field] = field == "mediaType" ? "application/vnd.oci.image.manifest.v1+json" : "application/example";
        if (!eligible) { entries.RemoveAt(0); }
        entries.Insert(0, other);
        tree.Files["index.json"] = GraphFixture.Encode(index);

        if (eligible)
        {
            await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
            await Assert.That(snapshot.RootDigest).IsEqualTo(Offline);
        }
        else
        {
            await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.NotFound);
            await Assert.That(tree.Reads.SequenceEqual(["oci-layout", "index.json"])).IsTrue();
        }
    }

    [Test]
    public async Task LayoutSelectionRejectsDuplicateTagsEvenWhenDigestsMatch()
    {
        var tree = MemoryLayout.Load();
        var index = JsonNode.Parse(tree.Files["index.json"])!;
        index["manifests"]!.AsArray().Add(index["manifests"]![0]!.DeepClone());
        tree.Files["index.json"] = System.Text.Encoding.UTF8.GetBytes(index.ToJsonString());
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.Ambiguous);
        await Assert.That(tree.Reads.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnqualifiedLayoutSelectionChecksDuplicateRootSizes(bool conflict, bool reverse)
    {
        var tree = MemoryLayout.Load();
        var index = JsonNode.Parse(tree.Files["index.json"])!;
        var entries = index["manifests"]!.AsArray();
        var original = entries[0]!.DeepClone();
        var repeated = original.DeepClone();
        if (conflict) { repeated["size"] = original["size"]!.GetValue<long>() + 1; }
        entries.Clear();
        entries.Add(reverse ? repeated : original);
        entries.Add(reverse ? original : repeated);
        tree.Files["index.json"] = GraphFixture.Encode(index);

        if (conflict)
        {
            await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree).AsTask(), FederationErrorCode.IntegrityError);
            await Assert.That(tree.Reads.SequenceEqual(["oci-layout", "index.json"])).IsTrue();
        }
        else
        {
            await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree);
            await Assert.That(snapshot.RootDigest).IsEqualTo(Offline);
        }
    }

    [Test]
    public async Task DigestSelectsAnUnadvertisedRootAndUnqualifiedSelectionIsAmbiguous()
    {
        var tree = MemoryLayout.Load();
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree).AsTask(), FederationErrorCode.Ambiguous);
        tree.Files["index.json"] = """{"schemaVersion":2,"manifests":[]}"""u8.ToArray();
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree).AsTask(), FederationErrorCode.NotFound);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, Offline);
        await Assert.That(snapshot.RootDigest).IsEqualTo(Offline);
    }

    [Test]
    public async Task CopierEntriesWithoutRegistryArtifactTypeRequireDigestSelection()
    {
        var tree = MemoryLayout.Load();
        var index = JsonNode.Parse(tree.Files["index.json"])!.AsObject();
        var root = index["manifests"]!.AsArray().Single(entry => entry!["digest"]!.GetValue<string>() == Offline)!
            .DeepClone().AsObject();
        root.Remove("artifactType");
        root["annotations"] = new JsonObject { ["org.opencontainers.image.ref.name"] = "returned" };
        var graph = JsonNode.Parse(tree.Files["blobs/sha256/" + Offline[7..]])!.AsObject();
        var entries = new JsonArray(root);
        foreach (var child in graph["manifests"]!.AsArray())
        {
            var copiedChild = child!.DeepClone().AsObject();
            copiedChild.Remove("artifactType");
            entries.Add((JsonNode)copiedChild);
        }
        index["manifests"] = entries;
        tree.Files["index.json"] = GraphFixture.Encode(index);

        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "returned").AsTask(), FederationErrorCode.NotFound);
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree).AsTask(), FederationErrorCode.NotFound);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, Offline);
        var inventory = await snapshot.ValidateAsync();
        await Assert.That(inventory.RootDigest).IsEqualTo(Offline);
        await Assert.That(inventory.Objects).IsEqualTo(99);
        await Assert.That(inventory.Documents).IsEqualTo(4);
    }

    [Test]
    public async Task RootIntegrityPrecedesParsing()
    {
        var tree = MemoryLayout.Load();
        tree.Files["blobs/sha256/" + Offline[7..]] = [0xff];
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.IntegrityError);
        await Assert.That(tree.Reads.Count).IsEqualTo(3);
        await Assert.That(tree.DisposedStreams).IsEqualTo(3);
    }
}
