// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Client;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciIncrementalPublicationTests
{
    [Test]
    [Arguments(1)]
    [Arguments(8)]
    public async Task FirstPublicationStoresEveryObjectClosureFirstAndCommitsLast(int concurrency)
    {
        var package = await CreateAsync();
        var sink = new RecordingPublisher();
        var result = await package.PublishAsync(sink, "release", new OciPublishOptions { MaxConcurrency = concurrency });

        await Assert.That(sink.ReferenceDigest).IsEqualTo(package.RootDigest);
        await Assert.That(sink.Calls[^1]).IsEqualTo("reference release");
        await Assert.That(sink.Calls[^2]).IsEqualTo("manifest " + package.RootDigest);
        await Assert.That(sink.Objects.Count).IsEqualTo(package.Objects.Count);
        await Assert.That(result).IsEqualTo(new OciPublishResult(
            package.Objects.Count(o => !o.IsManifest), package.Objects.Count(o => o.IsManifest), 0, 0));
    }

    [Test]
    public async Task UnchangedSnapshotOnlyReadsThePreviousRootAndCommits()
    {
        var package = await CreateAsync();
        var sink = new RecordingPublisher();
        await package.PublishAsync(sink, "release");
        var destination = new DestinationReader(sink);
        sink.Calls.Clear();

        var result = await package.PublishAsync(sink, "next", Previous(destination, "release"));

        await Assert.That(string.Join(",", sink.Calls)).IsEqualTo("reference next");
        await Assert.That(string.Join(",", destination.Reads)).IsEqualTo("release");
        await Assert.That(result).IsEqualTo(new OciPublishResult(0, 0, package.Objects.Count, 1));
    }

    [Test]
    [Arguments(1)]
    [Arguments(8)]
    public async Task ChangedDocumentStoresOnlyItsPathAndReadsOnlyTheReplacedPath(int concurrency)
    {
        var previous = await CreateAsync();
        var sink = new RecordingPublisher();
        await previous.PublishAsync(sink, "release");
        var destination = new DestinationReader(sink);
        var changed = await CreateAsync("{\"type\":\"integer\"}\n");
        sink.Calls.Clear();

        var result = await changed.PublishAsync(sink, "next", Previous(destination, "release") with { MaxConcurrency = concurrency });

        var before = previous.Objects.Select(o => (o.IsManifest, o.Digest)).ToHashSet();
        var added = changed.Objects.Where(o => !before.Contains((o.IsManifest, o.Digest))).ToList();
        var after = changed.Objects.Select(o => (o.IsManifest, o.Digest)).ToHashSet();
        var replaced = previous.Objects.Count(o => o.IsManifest && !after.Contains((true, o.Digest)));
        await Assert.That(added.Count(o => !o.IsManifest)).IsEqualTo(1);
        await Assert.That(string.Join(",", sink.Calls.Take(sink.Calls.Count - 1).Order(StringComparer.Ordinal)))
            .IsEqualTo(string.Join(",", added.Select(o => (o.IsManifest ? "manifest " : "blob ") + o.Digest).Order(StringComparer.Ordinal)));
        await Assert.That(sink.ReferenceDigest).IsEqualTo(changed.RootDigest);
        await Assert.That(destination.Reads.Count).IsEqualTo(replaced);
        await Assert.That(result).IsEqualTo(new OciPublishResult(
            1, added.Count - 1, changed.Objects.Count - added.Count, replaced));
        await using var snapshot = await OciSnapshot.OpenAsync(new DestinationReader(sink), "next");
        var read = await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample + "/versions/v1"));
        await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(read.Document!))).IsEqualTo("{\"type\":\"integer\"}\n");
    }

    [Test]
    public async Task ShrinkingSnapshotReadsNoMoreOfTheRemovedPartThanItCouldSave()
    {
        var previous = await OciSnapshotWriter.CreateAsync(new(AuthoredCapture.Groups(300)), new() { MaxDescriptorsPerIndex = 2 });
        var sink = new RecordingPublisher();
        await previous.PublishAsync(sink, "release", new OciPublishOptions { MaxConcurrency = 8 }, new(new(maxObjects: 32_768, maxRequests: 32_768)));
        var destination = new DestinationReader(sink);
        var shrunk = await OciSnapshotWriter.CreateAsync(new(AuthoredCapture.Groups(3)), new() { MaxDescriptorsPerIndex = 2 });
        sink.Calls.Clear();

        var result = await shrunk.PublishAsync(sink, "next", Previous(destination, "release"));

        var replaced = previous.Objects.Count(o => o.IsManifest && !shrunk.Objects.Any(n => n.IsManifest && n.Digest == o.Digest));
        await Assert.That(replaced > 4 * shrunk.Objects.Count).IsTrue();
        await Assert.That(destination.Reads.Count <= 2 * shrunk.Objects.Count).IsTrue();
        await Assert.That(result.PreviousManifestsRead).IsEqualTo(destination.Reads.Count);
        await Assert.That(sink.ReferenceDigest).IsEqualTo(shrunk.RootDigest);
        await using var snapshot = await OciSnapshot.OpenAsync(new DestinationReader(sink), "next");
        await Assert.That((await snapshot.ValidateAsync()).Objects).IsEqualTo(shrunk.Objects.Count);
    }

    [Test]
    public async Task AbsentPreviousReferencePublishesEverything()
    {
        var package = await CreateAsync();
        var sink = new RecordingPublisher();
        var result = await package.PublishAsync(sink, "release", Previous(new DestinationReader(sink), "release"));

        await Assert.That(sink.Objects.Count).IsEqualTo(package.Objects.Count);
        await Assert.That(result.ObjectsReused).IsEqualTo(0);
        await Assert.That(result.PreviousManifestsRead).IsEqualTo(0);
    }

    [Test]
    public async Task IncompletePreviousClosureFailsBeforeAnyStoreOrCommit()
    {
        var previous = await CreateAsync();
        var sink = new RecordingPublisher();
        await previous.PublishAsync(sink, "release");
        var changed = await CreateAsync("{\"type\":\"integer\"}\n");
        var after = changed.Objects.Select(o => o.Digest).ToHashSet();
        var replaced = previous.Objects.First(o => o.IsManifest && o.Digest != previous.RootDigest && !after.Contains(o.Digest));
        sink.Objects.Remove((true, replaced.Digest));
        sink.Calls.Clear();

        await Check.Error(() => changed.PublishAsync(sink, "next", Previous(new DestinationReader(sink), "release")).AsTask(),
            FederationErrorCode.InconsistentSnapshot);
        await Assert.That(sink.Calls.Count).IsEqualTo(0);
        await Assert.That(sink.Reference).IsEqualTo("release");
    }

    [Test]
    public async Task PreviousRootMustComeFromThePublicationDestinationAndMatchItsDigest()
    {
        var package = await CreateAsync();
        var sink = new RecordingPublisher();
        await package.PublishAsync(sink, "release");
        var elsewhere = new DestinationReader(sink) { Context = new("oci", "oci://other.example.org/team/snapshot") };
        await Check.Error(() => package.PublishAsync(sink, "next", Previous(elsewhere, "release")).AsTask(),
            FederationErrorCode.PolicyDenied);

        var tampered = new DestinationReader(sink) { Tamper = true };
        await Check.Error(() => package.PublishAsync(sink, "next", Previous(tampered, package.RootDigest)).AsTask(),
            FederationErrorCode.IntegrityError);
        await Assert.That(sink.Reference).IsEqualTo("release");
    }

    [Test]
    [Arguments(0, false)]
    [Arguments(257, false)]
    [Arguments(1, true)]
    public async Task OptionsAreValidatedBeforeAnyCall(int concurrency, bool previousWithoutDestination)
    {
        var package = await CreateAsync();
        var sink = new RecordingPublisher();
        var options = new OciPublishOptions
        {
            MaxConcurrency = concurrency,
            PreviousReference = previousWithoutDestination ? "release" : null,
        };
        await Assert.That(() => package.PublishAsync(sink, "release", options).AsTask()).Throws<ArgumentException>();
        await Assert.That(sink.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DistributionClientReadsAndStoresOnlyTheChangedPath()
    {
        var previous = await CreateAsync();
        var changed = await CreateAsync("{\"type\":\"integer\"}\n");
        using var handler = new PublicationHandler { ServeManifests = true };
        using var http = new HttpClient(handler);
        var repository = OciRepository.Parse("oci://registry.example.org/team/catalog");
        using var client = new OciDistributionClient(repository, http, new RegistryHttpConnectionPolicy(repository.Origin));
        await previous.PublishAsync(client, "release");
        handler.Requests.Clear();

        await changed.PublishAsync(client, "next", new OciPublishOptions { PreviousReference = "release", Destination = client, MaxConcurrency = 4 });

        var before = previous.Objects.Select(o => o.Digest).ToHashSet();
        var after = changed.Objects.Select(o => o.Digest).ToHashSet();
        var added = changed.Objects.Count(o => !before.Contains(o.Digest));
        var replaced = previous.Objects.Count(o => o.IsManifest && !after.Contains(o.Digest));
        await Assert.That(handler.CommittedDigest).IsEqualTo(changed.RootDigest);
        await Assert.That(handler.Requests.Count(r => r.StartsWith("GET ", StringComparison.Ordinal))).IsEqualTo(replaced);
        await Assert.That(handler.Requests.Count(r => r.StartsWith("PUT ", StringComparison.Ordinal))).IsEqualTo(added + 1);
        await Assert.That(handler.Requests[^1]).IsEqualTo("PUT /v2/team/catalog/manifests/next");
    }

    private static OciPublishOptions Previous(IOciObjectReader destination, string reference) =>
        new() { PreviousReference = reference, Destination = destination };

    private static async Task<OciSnapshotPackage> CreateAsync(string? sample = null)
    {
        var capture = GraphFixture.Capture(MemoryLayout.Load());
        if (sample is not null)
        {
            capture.Documents[OciDocumentTests.Sample + "/versions/v1"] = new FederationDocument(Encoding.UTF8.GetBytes(sample));
        }
        return await OciSnapshotWriter.CreateAsync(new(capture.Records, capture.Documents), new() { MaxDescriptorsPerIndex = 2 });
    }

    /// <summary>Reads what a <see cref="RecordingPublisher"/> stored, with its context, and records each manifest read.</summary>
    private sealed class DestinationReader(RecordingPublisher publisher) : IOciObjectReader
    {
        private readonly object gate = new();
        internal List<string> Reads { get; } = [];
        internal bool Tamper { get; init; }
        public NativeRegistryContext Context { get; init; } = publisher.Context;

        public ValueTask<OciObjectResponse?> OpenManifestAsync(string reference, CancellationToken cancellationToken = default)
        {
            lock (gate) { Reads.Add(reference); }
            var digest = reference == publisher.Reference ? publisher.ReferenceDigest! : reference;
            return Open(true, digest);
        }

        public ValueTask<OciObjectResponse?> OpenBlobAsync(string digest, CancellationToken cancellationToken = default) => Open(false, digest);

        private ValueTask<OciObjectResponse?> Open(bool manifest, string digest)
        {
            if (!publisher.Objects.TryGetValue((manifest, digest), out var bytes)) { return ValueTask.FromResult<OciObjectResponse?>(null); }
            if (Tamper) { bytes = [.. bytes, (byte)' ']; }
            return ValueTask.FromResult<OciObjectResponse?>(new OciObjectResponse(new MemoryStream(bytes, false), contentLength: bytes.Length));
        }
    }
}
