// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class DescriptorOpenUsdAssociationTests
{
    private const string AssetUrl = "https://assets.example/pump%2Fversion";
    private const string Version = "/descriptorgroups/assets/descriptors/pump/versions/1";
    private const string AssetMetadata = """
        {"xid":"/descriptorgroups/assets/descriptors/pump","descriptorid":"pump","versionid":"1","usdasset":{
          "geometry":{"url":"https://assets.example/pump%2Fversion","primpath":"/Pump"}
        }}
        """;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ComposesOnlyTheAcquiredRootAndDisposesTheStageEvenWhenTheAnchorIsMissing(bool missingAnchor)
    {
        var stage = new TestStage(missingAnchor);
        var document = new FederationDocument([42], "application/octet-stream", "https://cdn.example/root.usd");
        var opened = 0;
        ValueTask<DescriptorOpenUsdAssociationResult> Resolve() => DescriptorOpenUsdAssociations.ResolveAsync(
            RegistryJson.Parse(AssetMetadata), RegistryJson.Parse("{}"),
            (url, _) => url == AssetUrl ? ValueTask.FromResult<FederationDocument?>(document) : throw new InvalidOperationException(url),
            async (asset, _) =>
            {
                opened++;
                await Assert.That(asset.DescriptorVersionXid).IsEqualTo(Version);
                await Assert.That(asset.Document).IsSameReferenceAs(document);
                return stage;
            }, namedEntry: "geometry", budget: new(new(maxWork: 8 + 1 + "/Pump".Length + 1 + 1 + "application/octet-stream".Length)));
        if (missingAnchor)
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<FederationException>();
            await Assert.That(failure!.Message).IsEqualTo("The OpenUSD anchor prim is not present in the composed stage.");
        }
        else
        {
            await Assert.That((await Resolve()).AnchorPrim).IsEqualTo("/Pump");
        }
        await Assert.That(opened).IsEqualTo(1);
        await Assert.That(stage.Disposed).IsTrue();
    }

    [Test]
    [Arguments("canceled")]
    [Arguments("cleanup-only")]
    [Arguments("association-and-cleanup")]
    public async Task StageCleanupDoesNotMaskAssociationFailureOrDeliverAfterCancellation(string scenario)
    {
        using var cancellation = new CancellationTokenSource();
        var cleanupError = new IOException("Stage cleanup failed.");
        var stage = new TestStage(scenario == "association-and-cleanup", () =>
        {
            if (scenario == "canceled")
            {
                cancellation.Cancel();
                return ValueTask.CompletedTask;
            }
            return ValueTask.FromException(cleanupError);
        });
        ValueTask<DescriptorOpenUsdAssociationResult> Resolve() => DescriptorOpenUsdAssociations.ResolveAsync(
            RegistryJson.Parse(AssetMetadata), RegistryJson.Parse("{}"),
            (_, _) => ValueTask.FromResult<FederationDocument?>(new([42])),
            (_, _) => ValueTask.FromResult<IDescriptorOpenUsdStage?>(stage), namedEntry: "geometry", cancellationToken: cancellation.Token);

        if (scenario == "canceled")
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<OperationCanceledException>();
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
        }
        else if (scenario == "cleanup-only")
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<IOException>();
            await Assert.That(failure).IsSameReferenceAs(cleanupError);
        }
        else
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("anchor prim");
            await Assert.That(failure.Data["DescriptorOpenUsd.StageDisposeFailure"]).IsSameReferenceAs(cleanupError);
        }
        await Assert.That(stage.Disposed).IsTrue();
    }

    [Test]
    [Arguments(1, 2)]
    [Arguments(2, 1)]
    public async Task DirectCompositionRejectsRootsOutsideTheReadBudget(int objectBytes, int totalBytes)
    {
        var failure = await Assert.That(async () => await DescriptorOpenUsdAssociations.ResolveAsync(
            RegistryJson.Parse(AssetMetadata), RegistryJson.Parse("{}"),
            (_, _) => ValueTask.FromResult<FederationDocument?>(new([0, 255])),
            (_, _) => throw new InvalidOperationException("The composer must not receive an oversized root."),
            namedEntry: "geometry", budget: new(new(maxObjectBytes: objectBytes, maxTotalBytes: totalBytes)))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task RootReadUsesTheSharedRequestBudgetButAnEmbeddedRootDoesNot()
    {
        var metadata = RegistryJson.Parse(AssetMetadata);
        var bundle = RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1",
             "usdasset":{"geometry":{"url":"https://assets.example/pump%2Fversion","primpath":"/Pump",
               "document":{"contenttype":"application/octet-stream","contentbase64":"Kg=="}}}}
            """);
        var budget = new FederationReadBudget(new(maxRequests: 1, maxObjectBytes: 1, maxTotalBytes: 1));
        budget.ChargeRequest();
        var stage = new TestStage(false);
        ValueTask<DescriptorOpenUsdAssociationResult> Resolve(RegistryJson? suppliedBundle) =>
            DescriptorOpenUsdAssociations.ResolveAsync(metadata, RegistryJson.Parse("{}"),
                (_, _) => throw new InvalidOperationException("No request budget remains."),
                (_, _) => ValueTask.FromResult<IDescriptorOpenUsdStage?>(stage),
                bundle: suppliedBundle, namedEntry: "geometry", budget: budget);

        var failure = await Assert.That(async () => await Resolve(null)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That((await Resolve(bundle)).AnchorPrim).IsEqualTo("/Pump");
        await Assert.That(stage.Disposed).IsTrue();
        var spent = await Assert.That(async () => await Resolve(bundle)).Throws<FederationException>();
        await Assert.That(spent!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task MetadataWorkLimitStopsBeforeExternalRootRetrieval()
    {
        var failure = await Assert.That(async () => await DescriptorOpenUsdAssociations.ResolveAsync(
            RegistryJson.Parse(AssetMetadata), RegistryJson.Parse("{}"),
            (_, _) => throw new InvalidOperationException("Descriptor admission exceeded the work limit."),
            (_, _) => throw new InvalidOperationException("The root was not acquired."),
            namedEntry: "geometry", budget: new(new(maxWork: 7)))).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    public async Task DoesNotComposeWhenTheSelectedRootAssetIsUnavailable()
    {
        var failure = await Assert.That(async () => await DescriptorOpenUsdAssociations.ResolveAsync(
            RegistryJson.Parse(AssetMetadata), RegistryJson.Parse("{}"),
            (_, _) => ValueTask.FromResult<FederationDocument?>(null),
            (_, _) => throw new InvalidOperationException("No root was acquired."), namedEntry: "geometry")).Throws<FederationException>();
        await Assert.That(failure!.Message).IsEqualTo("The selected OpenUSD asset is unavailable.");
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("model/vnd.usda", true)]
    [Arguments("model/*", false)]
    [Arguments("model/vnd.usda; profile=a; PROFILE=b", false)]
    public async Task ExternalAssetMediaTypeIsCheckedBeforeOpeningTheStage(string? mediaType, bool valid)
    {
        var stage = new TestStage(false);
        var retrievals = 0;
        var compositions = 0;
        ValueTask<DescriptorOpenUsdAssociationResult> Resolve() => DescriptorOpenUsdAssociations.ResolveAsync(
            RegistryJson.Parse(AssetMetadata), RegistryJson.Parse("{}"),
            (_, _) =>
            {
                retrievals++;
                return ValueTask.FromResult<FederationDocument?>(new([42], mediaType));
            },
            (asset, _) =>
            {
                compositions++;
                if (asset.Document.ContentType != mediaType) { throw new InvalidOperationException("Asset media type was rewritten."); }
                return ValueTask.FromResult<IDescriptorOpenUsdStage?>(stage);
            }, namedEntry: "geometry");
        if (valid)
        {
            await Assert.That((await Resolve()).AnchorPrim).IsEqualTo("/Pump");
        }
        else
        {
            var failure = await Assert.That(async () => await Resolve()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message).Contains("ambiguous media type");
        }
        await Assert.That(retrievals).IsEqualTo(1);
        await Assert.That(compositions).IsEqualTo(valid ? 1 : 0);
    }

    [Test]
    public async Task ExternalRootUsesTheActualRetrievalOriginWhenNoBaseWasSupplied()
    {
        const string origin = "https://cdn.example/stages/root.usda";
        var asset = await DescriptorBundleAcquirer.AcquireOpenUsdAssetAsync(RegistryJson.Parse(AssetMetadata),
            (url, _) => url == AssetUrl
                ? ValueTask.FromResult<FederationDocument?>(new([42], documentOrigin: origin))
                : throw new InvalidOperationException("The authored asset URL was not preserved."), namedEntry: "geometry");

        await Assert.That(asset.AssetUrl).IsEqualTo(AssetUrl);
        await Assert.That(asset.Document.Base).IsEqualTo(origin);
        await Assert.That(asset.Document.Origin).IsEqualTo(origin);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AcquiresOnlyTheSelectedAssetAndPreservesSourceBytesAndEffectiveBase(bool bundled)
    {
        var metadata = RegistryJson.Parse(AssetMetadata);
        var bundle = bundled ? RegistryJson.Parse("""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/1","descriptorid":"pump","versionid":"1","usdasset":{
              "geometry":{"url":"https://assets.example/pump%2Fversion","primpath":"/Pump",
                "document":{"contenttype":"application/octet-stream","baseurl":"https://cdn.example/root.usd","contentbase64":"AP8="}}
            }}
            """) : null;
        var requests = new List<string>();
        var asset = await DescriptorBundleAcquirer.AcquireOpenUsdAssetAsync(metadata, (url, _) =>
        {
            requests.Add(url);
            return ValueTask.FromResult<FederationDocument?>(new FederationDocument([0, 255], "application/octet-stream"));
        }, bundle, "geometry");
        await Assert.That(asset.DescriptorVersionXid).IsEqualTo(Version);
        await Assert.That(asset.EntryName).IsEqualTo("geometry");
        await Assert.That(asset.AssetUrl).IsEqualTo(AssetUrl);
        await Assert.That(asset.Document.Base).IsEqualTo(bundled ? "https://cdn.example/root.usd" : AssetUrl);
        using var stream = asset.Document.OpenRead();
        await Assert.That(stream.ReadByte()).IsEqualTo(0);
        await Assert.That(stream.ReadByte()).IsEqualTo(255);
        await Assert.That(stream.ReadByte()).IsEqualTo(-1);
        await Assert.That(string.Join(",", requests)).IsEqualTo(bundled ? "" : AssetUrl);
    }

    [Test]
    [Arguments("2", """{"contenttype":"application/octet-stream","contentbase64":"AP8="}""",
        "The bundle does not describe the selected Descriptor Version and entries.")]
    [Arguments("1", """{"contenttype":"application/json","content":{}}""",
        "A bundled OpenUSD asset must carry its source bytes.")]
    public async Task RejectsWrongVersionOrNonByteBundleWithoutExternalFallback(string version, string document, string detail)
    {
        var bundle = RegistryJson.Parse($$$"""
            {"xid":"/descriptorgroups/assets/descriptors/pump/versions/{{{version}}}","descriptorid":"pump","versionid":"{{{version}}}","usdasset":{
              "geometry":{"url":"https://assets.example/pump%2Fversion","primpath":"/Pump",
                "document":{{{document}}}}
            }}
            """);
        var failure = await Assert.That(async () => await DescriptorBundleAcquirer.AcquireOpenUsdAssetAsync(
            RegistryJson.Parse(AssetMetadata), (_, _) => throw new InvalidOperationException("No fallback is allowed."), bundle, "geometry"))
            .Throws<FederationException>();
        await Assert.That(failure!.Message).IsEqualTo(detail);
    }

    [Test]
    public async Task ByNameDoesNotProbeInvalidAsciiPrimIdentifiers()
    {
        var metadata = RegistryJson.Parse("""
            {"usdasset":{"geometry":{"url":"https://assets.example/root.usda",
              "primpath":"/Pump","fieldmode":"byname"}}}
            """);
        var visited = new List<string>();
        var result = DescriptorOpenUsdAssociations.Resolve(metadata,
            RegistryJson.Parse("""{"1Gauge":1,"bad-name":2,"_good2":3,"\u00e9":4}"""),
            (_, path) => { visited.Add(path); return true; }, "geometry");
        await Assert.That(string.Join(",", visited)).IsEqualTo("/Pump,/Pump/_good2,/Pump/\u00e9");
        await Assert.That(result.Fields.Select(static field => field.FieldPointer).Order(StringComparer.Ordinal)
            .SequenceEqual(["/_good2", "/\u00e9"])).IsTrue();
    }

    [Test]
    [Arguments("Descendant/1Gauge")]
    [Arguments("bad-name")]
    public async Task ExplicitMappingRejectsInvalidAsciiPrimIdentifiersBeforeProbing(string prim)
    {
        var metadata = RegistryJson.Parse($$$"""
            {"usdasset":{"geometry":{"url":"https://assets.example/root.usda",
              "primpath":"/Pump","fieldmappings":[{"field":"/x","prim":"{{{prim}}}"}]
            } } }
            """);
        var calls = 0;
        var error = await Assert.That(() => DescriptorOpenUsdAssociations.Resolve(metadata,
            RegistryJson.Parse("""{"x":1}"""), (_, _) => { calls++; return true; }, "geometry")).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/usdasset/geometry/fieldmappings");
        await Assert.That(error.Diagnostic.Message).Contains("relative descendant prim path");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task MapsPresentFieldsAndReportsUnresolvedExplicitTargetsWithoutByNameFallback()
    {
        const string url = "https://assets.example/pump%2Fversion";
        var metadata = RegistryJson.Parse("""
            {"usdasset":{"geometry":{"url":"https://assets.example/pump%2Fversion",
              "primpath":"/Pump","fieldmode":"byname","fieldmappings":[
                {"field":"/pressure","prim":"Sensors/Gauge"},
                {"field":"/samples/0/read~1done","prim":"History"},
                {"field":"/samples/01","prim":"NeverRead"},
                {"field":"/missing","prim":"Absent"}
              ]}}}
            """);
        var data = RegistryJson.Parse("""
            {"pressure":null,"speed":1200,"samples":[{"read/done":1},2],"unsafe/path":2}
            """);
        var requests = new List<string>();
        var result = DescriptorOpenUsdAssociations.Resolve(metadata, data, (asset, prim) =>
        {
            if (asset != url) { throw new InvalidOperationException(asset); }
            requests.Add(prim);
            return prim is "/Pump" or "/Pump/pressure" or "/Pump/speed" or "/Pump/History";
        }, "geometry");
        await Assert.That(result.AnchorPrim).IsEqualTo("/Pump");
        await Assert.That(result.Fields.Count).IsEqualTo(2);
        await Assert.That(result.Fields[0]).IsEqualTo(new DescriptorOpenUsdFieldAssociation("/samples/0/read~1done", "/Pump/History"));
        await Assert.That(result.Fields[1]).IsEqualTo(new DescriptorOpenUsdFieldAssociation("/speed", "/Pump/speed"));
        await Assert.That(result.UnresolvedFields.Single())
            .IsEqualTo(new DescriptorOpenUsdFieldAssociation("/pressure", "/Pump/Sensors/Gauge"));
        await Assert.That(string.Join(",", requests)).IsEqualTo("/Pump,/Pump/Sensors/Gauge,/Pump/History,/Pump/speed,/Pump/samples");
    }

    [Test]
    [Arguments(2, false)]
    [Arguments(3, true)]
    public async Task ExplicitFieldPointersHonorTheSharedDepthLimit(int maxDepth, bool valid)
    {
        var metadata = RegistryJson.Parse("""
            {"usdasset":{"geometry":{"url":"https://assets.example/pump",
              "primpath":"/Pump","fieldmappings":[{"field":"/samples/0/read~1done","prim":"History"}]}}}
            """);
        var data = RegistryJson.Parse("""{"samples":[{"read/done":1}]}""");
        var paths = new List<string>();
        DescriptorOpenUsdAssociationResult Resolve() => DescriptorOpenUsdAssociations.Resolve(metadata, data, (_, path) =>
        {
            paths.Add(path);
            return true;
        }, "geometry", budget: new(new(maxDepth: maxDepth)));

        if (valid)
        {
            await Assert.That(Resolve().Fields.Single().PrimPath).IsEqualTo("/Pump/History");
        }
        else
        {
            var failure = await Assert.That(Resolve).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(paths.SequenceEqual(["/Pump"])).IsTrue();
        }
    }

    [Test]
    public async Task RequiresAnExactSelectionAndNeverGuessesAnAnchor()
    {
        var metadata = RegistryJson.Parse("""
            {"usdasset":{"whole":{"url":"https://assets.example/whole"},
              "anchored":{"url":"https://assets.example/anchor","primpath":"/Pump"}}}
            """);
        var data = RegistryJson.Parse("""{"speed":1}""");
        static bool Unexpected(string _, string __) => throw new InvalidOperationException("No prim should be checked.");
        await Assert.That(() => DescriptorOpenUsdAssociations.Resolve(RegistryJson.Parse(AssetMetadata), data, Unexpected))
            .Throws<FederationException>();
        await Assert.That(() => DescriptorOpenUsdAssociations.Resolve(metadata, data, Unexpected)).Throws<FederationException>();
        await Assert.That(() => DescriptorOpenUsdAssociations.Resolve(metadata, data, Unexpected, "WHOLE")).Throws<FederationException>();
        var result = DescriptorOpenUsdAssociations.Resolve(metadata, data, Unexpected, "whole");
        await Assert.That(result.AnchorPrim).IsNull();
        await Assert.That(result.Fields.Count).IsEqualTo(0);
        await Assert.That(() => DescriptorOpenUsdAssociations.Resolve(metadata, data, (_, _) => false, "anchored"))
            .Throws<FederationException>();
    }

    private sealed class TestStage(bool missingAnchor, Func<ValueTask>? dispose = null) : IDescriptorOpenUsdStage
    {
        public bool Disposed { get; private set; }

        public bool ContainsPrim(string absolutePath) => !Disposed && !missingAnchor && absolutePath == "/Pump";

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return dispose?.Invoke() ?? ValueTask.CompletedTask;
        }
    }
}
