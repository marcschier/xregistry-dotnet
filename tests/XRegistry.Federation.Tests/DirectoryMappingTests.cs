// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingTests
{
    private const string Item = "/documents/main/assets/item";
    private const string Version = Item + "/versions/v1";

    [Test]
    public async Task PortablePathLimitCountsUnicodeScalarsNotUtf16Units()
    {
        var path = new string('a', 4094) + "/\U0001F30D";
        await Assert.That(() => DocumentTreePath.Validate(path)).ThrowsNothing();
        await Check.Error(() => DocumentTreePath.Validate(path + "b"), FederationErrorCode.LimitExceeded);
        await Check.Error(() => DocumentTreePath.Validate(path[..^1]), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("urn:example:device", null)]
    [Arguments("urn:example:Device", FederationErrorCode.IntegrityError)]
    [Arguments(null, FederationErrorCode.IntegrityError)]
    public async Task RegistryIdentityIsCheckedAtTheCapturedRootBeforeResolvingTargets(string? identity, FederationErrorCode? error)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        if (identity is not null)
        {
            var source = root["entity"]!["modelsource"]!;
            source["attributes"] ??= new JsonObject();
            source["attributes"]!["registryuri"] = JsonNode.Parse("""{"type":"uriabsolute","readonly":true}""");
            root["entity"]!["registryuri"] = identity;
            tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        }
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var request = new FederationReadRequest(FederationOperation.Document, Item, expectedRegistryUri: "urn:example:device");
        if (error is { } failure)
        {
            await Check.Error(() => mapping.ReadAsync(request).AsTask(), failure);
            await Assert.That(tree.Reads.Single()).IsEqualTo("registry.json");
        }
        else
        {
            var result = await mapping.ReadAsync(request);
            await Assert.That(result.Context.RegistryUri).IsEqualTo(identity);
            await Assert.That(result.OriginXid).IsEqualTo(Version);
        }
    }

    [Test]
    public async Task FrozenVersionMetadataIsDetachedAndSelective()
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));

        await Check.Json(result.Metadata, """
            {"kind":"version","entity":{
              "epoch":1,"createdat":"2026-09-04T00:00:00Z","modifiedat":"2026-09-04T00:00:00Z",
              "xid":"/documents/main/assets/item/versions/v1","assetid":"item","versionid":"v1",
              "isdefault":true,"ancestorid":"v1","labels":{"stage":"production","note":""},
              "contenttype":"application/json","purpose":"primary","self":"#/entity"}}
            """);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo(
            "registry.json,indexes/n3.json,records/n4.json,indexes/n4.json,records/n8.json,records/n9.json,indexes/n6.json,records/na.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(8);
        await mapping.DisposeAsync();
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("purpose").GetString()).IsEqualTo("primary");
    }

    [Test]
    [Arguments(Item, "7B2268656C6C6F223A22776F726C64227D0A", "v1")]
    [Arguments(Version, "7B2268656C6C6F223A22776F726C64227D0A", "v1")]
    [Arguments(Item + "/versions/v2", "", "v2")]
    [Arguments("/documents/main/assets/CON/versions/a:b@c.", "0001FF7F0A", "a:b@c.")]
    public async Task FrozenDefaultAndExplicitDocumentsKeepExactBytes(string target, string hex, string selectedVersion)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, target));
        await Assert.That(result.SelectedXid).IsEqualTo(target.Contains("/versions/", StringComparison.Ordinal)
            ? target : target + "/versions/" + selectedVersion);
        await Assert.That(result.Document!.Length).IsEqualTo(hex.Length / 2L);
        await Assert.That(await ReadHex(result.Document)).IsEqualTo(hex);
        await mapping.DisposeAsync();
        await Assert.That(await ReadHex(result.Document)).IsEqualTo(hex);
        await Assert.That(tree.Reads.Count(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    public async Task AChangedFileIsNotAStableSizeMismatch()
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        tree.Open = path => path == "documents/n1.bin"
            ? new FaultingMappingStream([.. tree.Files[path], 1], false)
            : new MemoryStream(tree.Files[path], writable: false);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document, Version)).AsTask(),
            FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MappingReportsStreamCloseFailuresWithoutReplacingTheReadFailure(bool failRead)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        tree.Open = path => path == "documents/n1.bin"
            ? new FaultingMappingStream(tree.Files[path], failRead)
            : new MemoryStream(tree.Files[path], writable: false);
        var failure = await Assert.That(async () =>
            await mapping.ReadAsync(new(FederationOperation.Document, Version))).Throws<FederationException>();
        await Assert.That(failure!.Message).IsEqualTo(failRead ? "The read failed." : "The close check failed.");
        if (failRead)
        {
            await Assert.That((failure.Data["DirectoryMapping.StreamDisposeFailure"] as FederationException)?.Message)
                .IsEqualTo("The close check failed.");
        }
    }

    private sealed class FaultingMappingStream(byte[] bytes, bool failRead) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            failRead ? ValueTask.FromException<int>(new FederationException(FederationErrorCode.Unavailable, "The read failed.")) :
                base.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                throw new FederationException(FederationErrorCode.InconsistentSnapshot, "The close check failed.");
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShortReadsCompleteAtTheExactOrMaximumObjectLimit(bool useMaximumLimit)
    {
        var tree = MemoryTreeReader.Load();
        tree.Files["registry.json"] = [.. tree.Files["registry.json"], .. Encoding.UTF8.GetBytes(new string(' ', 131_072))];
        tree.Open = path => new ChunkedMappingStream(tree.Files[path]);
        var limit = useMaximumLimit ? int.MaxValue : tree.Files["registry.json"].Length;
        var budget = new FederationReadBudget(new(maxObjectBytes: limit));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, Version));
        await Assert.That(await ReadHex(result.Document!)).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
    }

    private sealed class ChunkedMappingStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1021)], cancellationToken);
    }

    [Test]
    [Arguments("open", 0)]
    [Arguments("data", 1)]
    [Arguments("eof", 2)]
    [Arguments("close", 2)]
    public async Task CancelledDocumentAcquisitionDiscardsTheResultAndClosesTheStream(string phase, int reads)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        using var cancellation = new CancellationTokenSource();
        using var document = new CancellingMappingStream(tree.Files["documents/n1.bin"], phase, cancellation);
        tree.Open = path =>
        {
            if (path != "documents/n1.bin") { return new MemoryStream(tree.Files[path], writable: false); }
            if (phase == "open") { cancellation.Cancel(); }
            return document;
        };
        var failure = await Assert.That(async () =>
            await mapping.ReadAsync(new(FederationOperation.Document, Version), cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        await Assert.That(document.Reads).IsEqualTo(reads);
        await Assert.That(document.CanRead).IsFalse();
    }

    private sealed class CancellingMappingStream(byte[] bytes, string phase, CancellationTokenSource cancellation)
        : MemoryStream(bytes, writable: false)
    {
        internal int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            var count = base.Read(buffer.Span);
            if (phase == (count == 0 ? "eof" : "data")) { cancellation.Cancel(); }
            return ValueTask.FromResult(count);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && phase == "close") { cancellation.Cancel(); }
            base.Dispose(disposing);
        }
    }

    [Test]
    public async Task MetadataOnlyDiffersFromEmptyBinary()
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document,
            "/documents/main/notes/item")).AsTask(), FederationErrorCode.UnsupportedOperation);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        var empty = await mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v2"));
        await Assert.That(empty.Document!.Length).IsEqualTo(0L);
        await Assert.That(empty.Document.ContentType).IsEqualTo("application/octet-stream");
    }

    [Test]
    public async Task FrozenRootHashAndRevisionArePreserved()
    {
        var tree = MemoryTreeReader.Load();
        tree.Context = new("git", "https://git.test/repo", "0123456789abcdef0123456789abcdef01234567", true);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var model = await mapping.ReadAsync(new(FederationOperation.Model, "/"));
        var capabilities = await mapping.ReadAsync(new(FederationOperation.Capabilities, "/"));
        await Assert.That(mapping.Context.RootSha256).IsEqualTo("7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf");
        await Assert.That(model.Context.Revision).IsEqualTo("0123456789abcdef0123456789abcdef01234567");
        await Assert.That(model.Metadata.GetProperty("modelsource").GetProperty("groups")
            .GetProperty("mirrors").GetProperty("ximportresources")[0].GetString()).IsEqualTo("/documents/assets");
        await Assert.That(FederationCapabilities.GetResolutionOwner(capabilities.Metadata))
            .IsEqualTo(FederationResolutionOwner.Consumer);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    public async Task RegistryFileCannotContainAGroupRecord()
    {
        var tree = MemoryTreeReader.Load();
        tree.Files["registry.json"] = """
            {"format":"xregistry-document-tree","formatversion":"1","kind":"group",
             "entity":{"xid":"/documents/main","documentid":"main"},"collections":[]}
            """u8.ToArray();
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Single()).IsEqualTo("registry.json");
    }

    [Test]
    public async Task MissingRootObjectAndXidAreDistinct()
    {
        await Check.Error(() => DirectoryMapping.OpenAsync(new MemoryTreeReader()).AsTask(),
            FederationErrorCode.NotFound);
        var tree = MemoryTreeReader.Load();
        tree.Files.Remove("documents/n1.bin");
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document, Item)).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, "/documents/main/assets/ITEM")).AsTask(),
            FederationErrorCode.NotFound);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, "/unknown/main")).AsTask(),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task IntegrityPrecedesParsing()
    {
        var tree = MemoryTreeReader.Load();
        tree.Files["records/na.json"] = [0xff];
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
            FederationErrorCode.IntegrityError);
        await Assert.That(tree.Reads[^1]).IsEqualTo("records/na.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    public async Task WalkthroughUsesExistingRootRelativeDocumentNames()
    {
        var tree = MemoryTreeReader.Load("Walkthrough");
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/widget"));
        await Assert.That(await ReadHex(result.Document!)).IsEqualTo("7B2274797065223A22737472696E67227D0A");
        await Assert.That(tree.Reads[^1]).IsEqualTo("source/specs/widget.json");
        await Assert.That(tree.Reads.Contains("source/specs/source/specs/widget.json")).IsFalse();
    }

    internal static async Task<string> ReadHex(FederationDocument document)
    {
        await using var stream = document.OpenRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        return Convert.ToHexString(bytes.ToArray());
    }
}
