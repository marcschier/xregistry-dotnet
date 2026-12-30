// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciContextTests
{
    [Test]
    public async Task SnapshotRetainsAnExistingCatalogOriginInNativeAndFederationResults()
    {
        await using var catalogSource = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline");
        var catalogContext = new NativeRegistryContext("git", "https://catalog.example/repository", "catalog-commit", true);
        const string descriptionXid = "/categories/public/registries/schemas/versions/catalog-v2";
        var description = CatalogDescription.Parse("""
            {"versionid":"catalog-v2","federationprofiles":[{
              "binding":"file","endpoint":"file:///fixtures/oci/",
              "parameters":{"layout":"oci-layout","reference":"offline"}
            }]}
            """u8.ToArray());
        await using var catalogSelection = await CatalogSourceSelection.OpenAsync(description, catalogContext,
            descriptionXid, new(["file"]), (_, _, _) => ValueTask.FromResult(
                new FederationSourceLease(catalogSource, static () => ValueTask.CompletedTask)));
        var origin = catalogSelection.Source.Context.CatalogOrigin!;
        var tree = MemoryLayout.Load();
        tree.Context = new("file", "file:///fixtures/oci/")
        {
            CatalogOrigin = origin,
            RootPath = "layout"
        };

        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");
        var target = "/dirs/main/files/sample/versions/v2";
        var result = await ((IFederationReadSource)snapshot).ReadAsync(new(FederationOperation.Document, target));
        var native = await snapshot.ReadExternalDocumentDescriptorAsync(target);
        await Assert.That(ReferenceEquals(snapshot.Context.CatalogOrigin, origin)).IsTrue();
        await Assert.That(ReferenceEquals(result.Context.CatalogOrigin, origin)).IsTrue();
        await Assert.That(ReferenceEquals(native.Context.CatalogOrigin, origin)).IsTrue();
        await Assert.That(result.Context.Source).IsEqualTo("file:///fixtures/oci/");
        await Assert.That(result.Context.Revision).IsEqualTo(OciBootstrapTests.Linked);
        await Assert.That(result.Context.RequestedRevision).IsEqualTo("linked");
        await Assert.That(result.Context.RootPath).IsEqualTo("layout");
        await Assert.That(result.Context.CatalogOrigin!.CatalogContext.Revision).IsEqualTo("catalog-commit");
        await Assert.That(result.Context.CatalogOrigin.DescriptionVersionXid).IsEqualTo(descriptionXid);

        tree.Context = tree.Context with { CatalogOrigin = null };
        await Check.Error(() => ((IFederationReadSource)snapshot).ReadAsync(
            new(FederationOperation.Document, target)).AsTask(), FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    [Arguments("/dirs/main/files/sample/versions/v2")]
    [Arguments("/imports/shared/files/alias/versions/v2")]
    public async Task FederationExternalDocumentsUseTheSharedDescriptorWithoutChangingNativeReads(string target)
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");
        var request = new FederationReadRequest(FederationOperation.Document, target);
        var result = await ((IFederationReadSource)snapshot).ReadAsync(request);
        await Check.Json(result.ExternalDocument, """
            {"kind":"external","uri":"https://documents.example.org/sample-v2.json"}
            """);
        await Assert.That(result.SelectedXid).IsEqualTo("/dirs/main/files/sample/versions/v2");
        await Assert.That(result.Context.Revision).IsEqualTo(OciBootstrapTests.Linked);
        await Assert.That(result.Context.Source).IsEqualTo("file:///fixtures/oci/");
        await Assert.That(result.Document).IsNull();
        await Assert.That(result.Metadata.ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Undefined);
        await Assert.That(tree.Reads.Contains(
            "blobs/sha256/44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a")).IsFalse();
        await Check.Error(() => snapshot.ReadAsync(request).AsTask(), FederationErrorCode.Unavailable);
        var nativeDescriptor = await snapshot.ReadExternalDocumentDescriptorAsync(target);
        await Check.Json(nativeDescriptor.ExternalDocument, """
            {"mode":"external","url":"https://documents.example.org/sample-v2.json","contenttype":"application/schema+json"}
            """);
        await Assert.That(nativeDescriptor.Target).IsEqualTo(target);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
        await snapshot.DisposeAsync();
        await Check.Json(result.ExternalDocument, """
            {"kind":"external","uri":"https://documents.example.org/sample-v2.json"}
            """);
    }

    [Test]
    [Arguments("https://[v1.a:~]/documents/api.json")]
    [Arguments("https://documents.example:65536/api.json")]
    public async Task ExternalDocumentUrlsRemainOpaqueWhenRuntimeUriCannotRepresentThem(string uri)
    {
        var tree = MemoryLayout.Load();
        const string version = OciDocumentTests.Sample + "/versions/v2";
        GraphFixture.LinkedExternalDocumentUrl(tree, version, uri);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");

        var federation = await ((IFederationReadSource)snapshot).ReadAsync(new(FederationOperation.Document, version));
        var native = await snapshot.ReadExternalDocumentDescriptorAsync(version);

        await Assert.That(federation.Document).IsNull();
        await Assert.That(federation.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(uri);
        await Assert.That(native.ExternalDocument.GetProperty("url").GetString()).IsEqualTo(uri);
        await Assert.That(tree.Reads.Contains(
            "blobs/sha256/44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a")).IsFalse();
    }

    [Test]
    [Arguments("documents/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//documents.example/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("https://documents.example:port/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("https://documents.example/%ZZ", FederationErrorCode.InvalidPackage)]
    [Arguments("https://user@documents.example/api.json", FederationErrorCode.PolicyDenied)]
    public async Task ExternalDocumentUrlsRequireAbsoluteCredentialFreeCoreUriSyntax(
        string uri, FederationErrorCode expected)
    {
        var tree = MemoryLayout.Load();
        const string version = OciDocumentTests.Sample + "/versions/v2";
        GraphFixture.LinkedExternalDocumentUrl(tree, version, uri);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");

        await Check.Error(() => ((IFederationReadSource)snapshot).ReadAsync(
            new(FederationOperation.Document, version)).AsTask(), expected);
        await Assert.That(tree.Reads.Contains(
            "blobs/sha256/44136fa355b3678a1146ad16f7e8649e94fb4fc21fe77e8310c060f61caaff8a")).IsFalse();
    }

    [Test]
    public async Task FederationAcquisitionUnavailableIsNotRetriedAsAnExternalDescriptor()
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");
        var reads = tree.Reads.Count;
        var unavailable = new FederationException(FederationErrorCode.Unavailable, "Injected acquisition failure.");
        tree.BeforeRead = (_, _) => ValueTask.FromException(unavailable);
        var error = await Check.Error(() => ((IFederationReadSource)snapshot).ReadAsync(
            new(FederationOperation.Document, "/dirs/main/files/sample/versions/v2")).AsTask(), FederationErrorCode.Unavailable);
        await Assert.That(ReferenceEquals(error, unavailable)).IsTrue();
        await Assert.That(tree.Reads.Count).IsEqualTo(reads + 1);
    }

    [Test]
    public async Task ExplicitExternalDescriptorRetainsSnapshotAndResolvedIdentityWithoutAcquisition()
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");
        var result = await snapshot.ReadExternalDocumentDescriptorAsync("/imports/shared/files/alias/versions/v2");
        await Assert.That(result.Target).IsEqualTo("/imports/shared/files/alias/versions/v2");
        await Assert.That(result.SelectedXid).IsEqualTo(OciDocumentTests.Sample + "/versions/v2");
        await Assert.That(result.Context.Revision).IsEqualTo(OciBootstrapTests.Linked);
        await Assert.That(result.Document).IsNull();
        await Check.Json(result.ExternalDocument, """
            {"mode":"external","url":"https://documents.example.org/sample-v2.json","contenttype":"application/schema+json"}
            """);
        await Assert.That(tree.Reads.All(p => p is "oci-layout" or "index.json" || p.StartsWith("blobs/sha256/", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task EmbeddedBaseAndOriginAreNotSnapshotLocatorsAndOpaqueBytesRemainUnchanged()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, OciDocumentTests.Sample + "/versions/v1", node =>
        {
            node["document"]!["base"] = "https://documents.example.org/original/";
            node["document"]!["origin"] = "https://documents.example.org/original/schema.json";
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var result = await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample));
        await Assert.That(result.Document!.Base).IsEqualTo("https://documents.example.org/original/");
        await Assert.That(result.Document.Origin).IsEqualTo("https://documents.example.org/original/schema.json");
        await Assert.That(result.Context.Source).IsEqualTo("file:///fixtures/oci/");
        await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(result.Document))).IsEqualTo("{\"type\":\"string\"}\n");
    }

    [Test]
    [Arguments("base", "https://[v1.a:~]/documents/api.json")]
    [Arguments("origin", "https://[v1.a:~]/documents/api.json")]
    [Arguments("base", "https://documents.example:65536/api.json")]
    [Arguments("origin", "https://documents.example:65536/api.json")]
    [Arguments("base", "http://[fe80::1%251]/documents/api.json")]
    [Arguments("origin", "http://[fe80::1%251]/documents/api.json")]
    public async Task EmbeddedDocumentLocationsRetainAbsoluteUriSyntaxAndScopedBases(string field, string uri)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, OciDocumentTests.Sample + "/versions/v1",
            node => node["document"]![field] = uri);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var result = await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample));

        await Assert.That(field == "base" ? result.Document!.Base : result.Document!.Origin).IsEqualTo(uri);
        await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(result.Document!))).IsEqualTo("{\"type\":\"string\"}\n");
    }

    [Test]
    public async Task FederationSourceMaterializesCompleteEnvelopesRatherThanExposingStorageConfigs()
    {
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline");
        IFederationReadSource source = snapshot;
        var collection = await source.ReadAsync(new(FederationOperation.Collection, "/dirs/main/notes"));
        await Assert.That(collection.Metadata.GetProperty("complete").GetBoolean()).IsTrue();
        var entity = collection.Metadata.GetProperty("entities").GetProperty("info");
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entities/info");
        await Assert.That(entity.TryGetProperty("formatversion", out _)).IsFalse();
        var selectedMeta = await source.ReadAsync(new(FederationOperation.Entity, OciDocumentTests.Sample + "/meta"));
        var meta = selectedMeta.Metadata.GetProperty("entity");
        await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo(OciDocumentTests.Sample + "/meta");
        var version = OciMetadataTests.Resolve(selectedMeta.Metadata, meta.GetProperty("defaultversionurl").GetString()!);
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("v1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelReadsChargeCopiedValuesAndHonorInclusiveWorkLimits(bool federation)
    {
        var tree = MemoryLayout.Load();
        var measured = new FederationReadBudget();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline", measured);
        var before = measured.Work;
        var reads = tree.Reads.Count;
        var value = await ReadModel(snapshot, federation);
        var copiedValues = CountValues(value.GetProperty("model")) +
            CountValues(value.GetProperty("modelsource")) + CountValues(value.GetProperty("resolvedmodelsource"));

        await Assert.That(value.GetProperty("model").GetProperty("groups").GetProperty("dirs")
            .GetProperty("singular").GetString()).IsEqualTo("dir");
        await Assert.That(value.GetProperty("modelsource").GetProperty("groups").GetProperty("dirs")
            .GetProperty("singular").GetString()).IsEqualTo("dir");
        await Assert.That(value.GetProperty("resolvedmodelsource").GetProperty("groups").GetProperty("imports")
            .GetProperty("ximportresources")[0].GetString()).IsEqualTo("/dirs/files");
        await Assert.That(measured.Work - before).IsEqualTo(1 + 2 * copiedValues);
        await Assert.That(tree.Reads.Count).IsEqualTo(reads);

        var exactBudget = new FederationReadBudget(new(maxWork: measured.Work));
        var exactTree = MemoryLayout.Load();
        await using var exact = await OciSnapshot.OpenLayoutAsync(exactTree, "offline", exactBudget);
        var exactReads = exactTree.Reads.Count;
        await ReadModel(exact, federation);
        await Assert.That(exactBudget.Work).IsEqualTo(measured.Work);
        await Assert.That(exactTree.Reads.Count).IsEqualTo(exactReads);

        var limitedBudget = new FederationReadBudget(new(maxWork: measured.Work - 1));
        var limitedTree = MemoryLayout.Load();
        await using var limited = await OciSnapshot.OpenLayoutAsync(limitedTree, "offline", limitedBudget);
        var limitedReads = limitedTree.Reads.Count;
        await Check.Error(async () => { await ReadModel(limited, federation); }, FederationErrorCode.LimitExceeded);
        await Assert.That(limitedTree.Reads.Count).IsEqualTo(limitedReads);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapturedModelComparisonChargesBothValuesAndHonorsInclusiveWorkLimits(bool equal)
    {
        var left = RegistryJson.Parse("""{"items":[1,2]}""").RootElement;
        var right = RegistryJson.Parse(equal ? """{"items":[1,2]}""" : """{"items":[1,3]}""").RootElement;
        var expectedWork = CountValues(left) + CountValues(right);
        var exact = new FederationReadBudget(new(maxWork: expectedWork));

        await Assert.That(OciJson.Equal(left, right, exact, CancellationToken.None)).IsEqualTo(equal);
        await Assert.That(exact.Work).IsEqualTo(expectedWork);

        var limited = new FederationReadBudget(new(maxWork: expectedWork - 1));
        await Check.Error(() => Task.FromResult(OciJson.Equal(left, right, limited, CancellationToken.None)),
            FederationErrorCode.LimitExceeded);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceled = new FederationReadBudget();
        await Assert.That(() => OciJson.Equal(left, right, canceled, cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(canceled.Work).IsEqualTo(0L);
    }

    [Test]
    public async Task CapturedModelBootstrapHonorsInclusiveSharedWorkLimits()
    {
        var measured = new FederationReadBudget();
        await using var baseline = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline", measured);

        var exact = new FederationReadBudget(new(maxWork: measured.Work));
        await using var opened = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline", exact);
        await Assert.That(exact.Work).IsEqualTo(measured.Work);
        await Assert.That(opened.Model.Groups["dirs"].Singular).IsEqualTo("dir");

        var limited = new FederationReadBudget(new(maxWork: measured.Work - 1));
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline", limited).AsTask(),
            FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelReadsHonorInclusiveResultSizeAndCancellation(bool federation)
    {
        await using var baseline = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline");
        var expected = await ReadModel(baseline, federation);
        var size = Encoding.UTF8.GetByteCount(expected.GetRawText());

        var tree = MemoryLayout.Load();
        var budget = new FederationReadBudget(new(maxResultBytes: size));
        await using var exact = await OciSnapshot.OpenLayoutAsync(tree, "offline", budget);
        var reads = tree.Reads.Count;
        var result = await ReadModel(exact, federation);
        await Assert.That(result.GetRawText()).IsEqualTo(expected.GetRawText());
        await Assert.That(tree.Reads.Count).IsEqualTo(reads);

        var limitedTree = MemoryLayout.Load();
        await using var limited = await OciSnapshot.OpenLayoutAsync(limitedTree, "offline",
            new(new(maxResultBytes: size - 1)));
        var limitedReads = limitedTree.Reads.Count;
        await Check.Error(async () => { await ReadModel(limited, federation); }, FederationErrorCode.LimitExceeded);
        await Assert.That(limitedTree.Reads.Count).IsEqualTo(limitedReads);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var work = budget.Work;
        await Assert.That(async () => { await ReadModel(exact, federation, cancellation.Token); })
            .Throws<OperationCanceledException>();
        await Assert.That(budget.Work).IsEqualTo(work);
        await Assert.That(tree.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("bytes", 23_084, false)]
    [Arguments("bytes", 23_083, true)]
    [Arguments("objects", 5, false)]
    [Arguments("objects", 4, true)]
    [Arguments("requests", 5, false)]
    [Arguments("requests", 4, true)]
    [Arguments("object-size", 65_536, false)]
    [Arguments("object-size", 65_535, true)]
    public async Task BootstrapBudgetsHaveInclusiveExactLimits(string bound, int limit, bool exceeds)
    {
        var budget = new FederationReadBudget(new(
            maxObjectBytes: bound == "object-size" ? limit : 16 * 1024 * 1024,
            maxTotalBytes: bound == "bytes" ? limit : 64 * 1024 * 1024,
            maxRequests: bound == "requests" ? limit : 4096,
            maxObjects: bound == "objects" ? limit : 4096));
        var tree = MemoryLayout.Load();
        var expectedBytes = 23_084L;
        if (bound == "object-size")
        {
            // Make the measured wire object larger than the interpreted model's JSON.
            var index = tree.Files["index.json"];
            var padded = new byte[65_536];
            index.CopyTo(padded, 0);
            padded.AsSpan(index.Length).Fill((byte)' ');
            tree.Files["index.json"] = padded;
            expectedBytes += padded.Length - index.Length;
        }
        if (exceeds)
        {
            await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline", budget).AsTask(), FederationErrorCode.LimitExceeded);
        }
        else
        {
            await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline", budget);
            await Assert.That(budget.BytesRead).IsEqualTo(expectedBytes);
            await Assert.That(budget.Requests).IsEqualTo(5L);
            await Assert.That(budget.ObjectsRead).IsEqualTo(5L);
        }
    }

    [Test]
    public async Task WorkDepthAndResultExhaustionNeverReturnPartialSuccess()
    {
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline",
            new(new(maxWork: 1))).AsTask(), FederationErrorCode.LimitExceeded);
        await using var depth = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline", new(new(maxDepth: 2)));
        await Check.Error(() => depth.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample)).AsTask(),
            FederationErrorCode.LimitExceeded);
        await using var result = await OciSnapshot.OpenLayoutAsync(MemoryLayout.Load(), "offline", new(new(maxResultBytes: 17)));
        await Check.Error(() => result.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample)).AsTask(),
            FederationErrorCode.LimitExceeded);
        await Check.Error(() => result.ReadAsync(new(FederationOperation.Collection, "/dirs")).AsTask(),
            FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task CancellationReentryAndDisposalKeepOwnershipAndAllowLaterSequentialReads()
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        using var cancellation = new CancellationTokenSource();
        tree.BeforeRead = async (_, _) =>
        {
            tree.BeforeRead = null;
            await Assert.That(async () => { await snapshot.ReadAsync(new(FederationOperation.Model, "/")); }).Throws<InvalidOperationException>();
            await Assert.That(() => snapshot.DisposeAsync().AsTask()).Throws<InvalidOperationException>();
            cancellation.Cancel();
        };
        await Assert.That(async () =>
        {
            await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample),
            cancellation.Token);
        }).Throws<OperationCanceledException>();
        var result = await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample));
        await snapshot.DisposeAsync();
        await Assert.That(async () => { await snapshot.ReadAsync(new(FederationOperation.Model, "/")); }).Throws<ObjectDisposedException>();
        await Assert.That(Encoding.UTF8.GetString(await Check.Bytes(result.Document!))).IsEqualTo("{\"type\":\"string\"}\n");
        await using var first = result.Document!.OpenRead();
        await using var second = result.Document.OpenRead();
        await Assert.That(first.ReadByte()).IsEqualTo((int)'{');
        await Assert.That(second.Position).IsEqualTo(0L);
        await Assert.That(first.CanWrite).IsFalse();
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    public async Task ChangedAcquisitionContextFailsEvenWhenTheReadWouldUseOnlyCachedMetadata()
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        tree.Context = new("file", "file:///different/root/");
        await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Model, "/")).AsTask(),
            FederationErrorCode.InconsistentSnapshot);
        await Assert.That(tree.Reads.Count).IsEqualTo(5);
    }

    [Test]
    public async Task ProducerResolutionSignalUsesTheActualFieldAndDoesNotCauseCatalogRetraversal()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", node =>
            node["entity"]!["capabilities"]!["federation"] = new JsonObject { ["resolution"] = "producer" });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(FederationCapabilities.GetResolutionOwner(snapshot.Capabilities)).IsEqualTo(FederationResolutionOwner.Producer);
        var count = tree.Reads.Count;
        var result = await snapshot.ReadAsync(new(FederationOperation.Capabilities, "/"));
        await Assert.That(result.Value.GetProperty("federation").GetProperty("resolution").GetString()).IsEqualTo("producer");
        await Assert.That(tree.Reads.Count).IsEqualTo(count);
    }

    private static async Task<JsonElement> ReadModel(OciSnapshot snapshot, bool federation,
        CancellationToken cancellationToken = default)
    {
        var request = new FederationReadRequest(FederationOperation.Model, "/");
        return federation
            ? (await ((IFederationReadSource)snapshot).ReadAsync(request, cancellationToken)).Metadata
            : (await snapshot.ReadAsync(request, cancellationToken)).Value;
    }

    private static long CountValues(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => 1L + value.EnumerateObject().Sum(property => CountValues(property.Value)),
        JsonValueKind.Array => 1L + value.EnumerateArray().Sum(CountValues),
        _ => 1L
    };
}
