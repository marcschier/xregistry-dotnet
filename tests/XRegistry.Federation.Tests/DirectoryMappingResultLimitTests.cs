// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingResultLimitTests
{
    [Test]
    [Arguments(FederationOperation.Capabilities)]
    [Arguments(FederationOperation.Model)]
    [Arguments(FederationOperation.Entity)]
    [Arguments(FederationOperation.Collection)]
    public async Task EveryMetadataResultHonorsItsExactEncodedByteBudget(FederationOperation operation)
    {
        var request = new FederationReadRequest(operation, operation == FederationOperation.Collection ? "/documents" : "/");
        await using var baseline = await DirectoryMapping.OpenAsync(MemoryTreeReader.Load());
        var expected = JsonNode.Parse((await baseline.ReadAsync(request)).Metadata.GetRawText())!.ToJsonString();
        var exact = Encoding.UTF8.GetByteCount(expected);
        await using var accepted = await DirectoryMapping.OpenAsync(MemoryTreeReader.Load(),
            new(new(maxResultBytes: exact)));
        var result = await accepted.ReadAsync(request);
        await Assert.That(JsonNode.Parse(result.Metadata.GetRawText())!.ToJsonString()).IsEqualTo(expected);

        var limitedTree = MemoryTreeReader.Load();
        await using var rejected = await DirectoryMapping.OpenAsync(limitedTree, new(new(maxResultBytes: exact - 1)));
        await Check.Error(() => rejected.ReadAsync(request).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(limitedTree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
        await Assert.That(limitedTree.DisposedStreams).IsEqualTo(limitedTree.Reads.Count);
    }

    [Test]
    public async Task UndersizedCollectionEnvelopeDoesNotOpenAnyMembers()
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree, new(new(maxResultBytes: 1)));
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, "/documents")).AsTask(),
            FederationErrorCode.LimitExceeded);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json,indexes/n3.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentSizePreflightDoesNotOpenThePinnedBlob(bool aggregateLimit)
    {
        var request = new FederationReadRequest(FederationOperation.Document, "/documents/main/assets/item/versions/v1");
        var baselineBudget = new FederationReadBudget();
        await using var baseline = await DirectoryMapping.OpenAsync(MemoryTreeReader.Load(), baselineBudget);
        var length = (await baseline.ReadAsync(request)).Document!.Length;
        var tree = MemoryTreeReader.Load();
        var budget = new FederationReadBudget(aggregateLimit
            ? new(maxTotalBytes: baselineBudget.BytesRead - 1)
            : new(maxResultBytes: checked((int)length - 1)));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        await Check.Error(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(tree.Reads.Contains("documents/n1.bin")).IsFalse();
        await Assert.That(budget.BytesRead).IsEqualTo(baselineBudget.BytesRead - length);
    }

    [Test]
    public async Task MetadataSizePreflightDoesNotOpenThePinnedIndex()
    {
        var tree = MemoryTreeReader.Load();
        var rootLength = tree.Files["registry.json"].LongLength;
        var budget = new FederationReadBudget(new(maxTotalBytes: rootLength + tree.Files["indexes/n3.json"].Length - 1));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, "/documents")).AsTask(),
            FederationErrorCode.LimitExceeded);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(budget.BytesRead).IsEqualTo(rootLength);
    }

    [Test]
    [Arguments(FederationOperation.Document, "/documents/main/assets/item/versions/v1", "documents/n1.bin")]
    [Arguments(FederationOperation.Collection, "/documents", "indexes/n3.json")]
    public async Task OversizedMappingObjectStopsAfterThePinnedSizePlusOneByte(
        FederationOperation operation, string xid, string blobPath)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var length = tree.Files[blobPath].Length;
        using var blob = new ObservedBlob(new byte[length + 16_384]);
        tree.Open = path => path == blobPath ? blob : new MemoryStream(tree.Files[path], writable: false);
        await Check.Error(() => mapping.ReadAsync(new(operation, xid)).AsTask(), FederationErrorCode.IntegrityError);
        await Assert.That(blob.BytesRead).IsEqualTo(length + 1);
        await Assert.That(blob.CanRead).IsFalse();
    }

    [Test]
    public async Task UnpinnedMappingRootProbesOnlyOneByteBeyondTheAggregateLimit()
    {
        const int limit = 16;
        var tree = MemoryTreeReader.Load();
        using var root = new ObservedBlob(tree.Files["registry.json"]);
        tree.Open = _ => root;
        var budget = new FederationReadBudget(new(maxTotalBytes: limit));
        var failure = await Assert.That(async () => await DirectoryMapping.OpenAsync(tree, budget))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(root.BytesRead).IsEqualTo(limit + 1);
        await Assert.That(budget.BytesRead).IsEqualTo((long)limit);
        await Assert.That(root.CanRead).IsFalse();
    }

    private sealed class ObservedBlob(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        internal int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            BytesRead += read;
            return read;
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task ModelReadUsesTheSharedInclusiveWorkBudget(int delta)
    {
        var request = new FederationReadRequest(FederationOperation.Model, "/");
        var measured = new FederationReadBudget();
        await using var baseline = await DirectoryMapping.OpenAsync(MemoryTreeReader.Load(), measured);
        var expected = await baseline.ReadAsync(request);
        var work = measured.Work;

        var budget = new FederationReadBudget(new(maxWork: work + delta));
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        if (delta < 0)
        {
            await Check.Error(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.LimitExceeded);
        }
        else
        {
            var actual = await mapping.ReadAsync(request);
            await Assert.That(actual.Metadata.GetRawText()).IsEqualTo(expected.Metadata.GetRawText());
            await Assert.That(budget.Work).IsEqualTo(work);
        }
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }
}
