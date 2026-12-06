// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciModelSemanticsTests
{
    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task CapturedOciModelIncludesHonorSessionDepth(int depth, bool complete)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
        {
            var source = record["modelresolved"]!.DeepClone().AsObject();
            var attributes = source["attributes"] as JsonObject;
            if (attributes is null) { source["attributes"] = attributes = new JsonObject(); }
            attributes["first"] = new JsonObject { ["$include"] = "#/attributes/second" };
            attributes["second"] = new JsonObject { ["$include"] = "#/attributes/third" };
            attributes["third"] = new JsonObject { ["type"] = "string" };
            var model = RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()));
            record["entity"]!["modelsource"] = source;
            record["modelresolved"] = JsonNode.Parse(model.ResolvedSource.RootElement.GetRawText());
            record["entity"]!["model"] = JsonNode.Parse(model.EffectiveModel.RootElement.GetRawText());
        });

        var budget = new FederationReadBudget(new(maxDepth: depth));
        if (complete)
        {
            await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline", budget);
            await Assert.That(snapshot.ResolvedModelSource.GetProperty("attributes").GetProperty("first")
                .GetProperty("type").GetString()).IsEqualTo("string");
        }
        else
        {
            await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline", budget).AsTask(),
                FederationErrorCode.LimitExceeded);
        }
        await Assert.That(tree.Reads.Count).IsEqualTo(complete ? 5 : 4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VersionReadsDischargeOwningGroupEqualsConstraints(bool agrees)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media != GraphFixture.Config) { return GraphFixture.Encode(record); }
            var xid = record["entity"]!["xid"]!.GetValue<string>();
            if (xid == "/")
            {
                var source = record["modelresolved"]!;
                source["groups"]!["dirs"]!["attributes"] = new JsonObject { ["site"] = new JsonObject { ["type"] = "string" } };
                source["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!["site"] = new JsonObject { ["type"] = "string" };
                source["groups"]!["dirs"]!["constraints"] = new JsonObject { ["files.site"] = new JsonObject { ["equals"] = "site" } };
                record["entity"]!["modelsource"] = source.DeepClone();
                record["entity"]!["model"] = JsonNode.Parse(RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString())).EffectiveModel.RootElement.GetRawText());
            }
            if (xid == "/dirs/main") { record["entity"]!["site"] = "east"; }
            if (record["kind"]!.GetValue<string>() == "version" && xid.StartsWith("/dirs/main/files/", StringComparison.Ordinal))
            {
                record["entity"]!["site"] = xid == OciDocumentTests.Sample + "/versions/v1" && !agrees ? "west" : "east";
            }
            return GraphFixture.Encode(record);
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        if (agrees)
        {
            var result = await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample));
            await Assert.That(result.SelectedXid).IsEqualTo(OciDocumentTests.Sample + "/versions/v1");
        }
        else
        {
            await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample)).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
    }

    [Test]
    public async Task OriginalIncludesRemainProvenanceAndResolvedImportsNeverFetchNetworkModels()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
            record["entity"]!["modelsource"] = new JsonObject { ["$include"] = "https://never-fetch.invalid/model.json#/model" });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var result = await snapshot.ReadAsync(new(FederationOperation.Model, "/"));
        await Assert.That(result.Value.GetProperty("modelsource").GetProperty("$include").GetString())
            .IsEqualTo("https://never-fetch.invalid/model.json#/model");
        await Assert.That(snapshot.ResolvedModelSource.GetProperty("groups").GetProperty("imports").GetProperty("ximportresources")[0].GetString())
            .IsEqualTo("/dirs/files");
        await Assert.That(tree.Reads.Count).IsEqualTo(5);
    }

    [Test]
    public async Task StructurallyIdenticalResourceTypesDoNotAuthorizeLocalAliases()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
        {
            foreach (var source in new[] { record["modelresolved"]!, record["entity"]!["modelsource"]! })
            {
                source["groups"]!["imports"]!.AsObject().Remove("ximportresources");
                source["groups"]!["imports"]!["resources"] = new JsonObject
                {
                    ["files"] = source["groups"]!["dirs"]!["resources"]!["files"]!.DeepClone(),
                };
            }
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Check.Error(() => snapshot.ReadAsync(new(FederationOperation.Document, "/imports/shared/files/alias")).AsTask(),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("default-missing")]
    [Arguments("default-flag")]
    [Arguments("ancestor-missing")]
    [Arguments("ancestor-cycle")]
    [Arguments("embedded-with-url")]
    [Arguments("metadata-document")]
    [Arguments("external-relative")]
    [Arguments("alias-remote")]
    [Arguments("computed")]
    [Arguments("bad-timestamp")]
    [Arguments("group-deprecation")]
    [Arguments("meta-deprecation")]
    public async Task FullClosureRejectsContradictoryCoreRecordSemantics(string mutation)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media != GraphFixture.Config) { return GraphFixture.Encode(record); }
            var xid = record["entity"]!["xid"]!.GetValue<string>();
            if (xid == "/dirs/main" && mutation == "group-deprecation" ||
                xid == OciDocumentTests.Sample + "/meta" && mutation == "meta-deprecation")
            {
                record["entity"]!["deprecated"] = JsonNode.Parse(
                    """{"effective":"2030-01-01T00:00:00Z","removal":"2029-12-31T23:59:59Z"}""");
            }
            if (xid == OciDocumentTests.Sample + "/meta" && mutation == "default-missing") { record["entity"]!["defaultversionid"] = "v99"; }
            if (xid == "/dirs/main/files/alias/meta" && mutation == "alias-remote") { record["entity"]!["xref"] = "https://remote.example.org/files/target"; }
            if (xid == OciDocumentTests.Sample + "/versions/v1")
            {
                if (mutation == "default-flag") { record["entity"]!["isdefault"] = false; }
                if (mutation == "ancestor-missing") { record["entity"]!["ancestorid"] = "absent"; }
                if (mutation == "ancestor-cycle") { record["entity"]!["ancestorid"] = "v2"; }
                if (mutation == "embedded-with-url") { record["entity"]!["fileurl"] = "https://external.example.org/doc"; }
                if (mutation == "external-relative")
                {
                    record["document"]!["mode"] = "external";
                    record["entity"]!["fileurl"] = "../unresolved";
                }
                if (mutation == "computed") { record["entity"]!["self"] = "oci://invented/view"; }
                if (mutation == "bad-timestamp") { record["entity"]!["createdat"] = "2026-02-30T00:00:00Z"; }
            }
            if (xid == "/dirs/main/notes/info/versions/v1" && mutation == "metadata-document") { record["document"]!["mode"] = "embedded"; }
            return GraphFixture.Encode(record);
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Check.Error(() => snapshot.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("unresolved")]
    [Arguments("full-not-full")]
    [Arguments("hasdocument")]
    [Arguments("writable")]
    [Arguments("flags")]
    [Arguments("include-shape")]
    [Arguments("missing-mutable")]
    [Arguments("missing-entities")]
    [Arguments("shortself-type")]
    [Arguments("xref-type")]
    public async Task CapturedModelAndCapabilitiesMustActuallyDescribeTheReadOnlySnapshot(string mutation)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
        {
            switch (mutation)
            {
                case "unresolved": record["modelresolved"]!["$include"] = "https://never-fetch.invalid/"; break;
                case "full-not-full": record["entity"]!["model"] = record["modelresolved"]!.DeepClone(); break;
                case "hasdocument": record["entity"]!["model"]!["groups"]!["dirs"]!["resources"]!["files"]!["hasdocument"] = false; break;
                case "writable": record["entity"]!["capabilities"]!["available"]!["entities"]!["mutable"] = true; break;
                case "flags": record["entity"]!["capabilities"]!["flags"] = new JsonArray("doc"); break;
                case "include-shape": record["entity"]!["modelsource"] = new JsonObject { ["$include"] = 7 }; break;
                case "missing-mutable": record["entity"]!["capabilities"]!["available"]!["entities"]!.AsObject().Remove("mutable"); break;
                case "missing-entities": record["entity"]!["capabilities"]!["available"]!.AsObject().Remove("entities"); break;
                case "shortself-type": record["entity"]!["capabilities"]!["shortself"] = "false"; break;
                case "xref-type": record["entity"]!["model"]!["groups"]!["dirs"]!["resources"]!["files"]!["metaattributes"]!["xref"]!["type"] = 7; break;
            }
        });
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("", "true")]
    [Arguments("formats", "true")]
    [Arguments("formats", """[""]""")]
    [Arguments("ignores", """[false]""")]
    [Arguments("specversions", """[1]""")]
    [Arguments("specversions", """["2.0"]""")]
    [Arguments("versionmodes", "1")]
    [Arguments("versionmodes", """["semver"]""")]
    [Arguments("compatibilities", "[]")]
    [Arguments("compatibilities", """{"avro/*":true}""")]
    [Arguments("compatibilities", """{"avro/*":[1]}""")]
    [Arguments("compatibilities", """{"avro/*":[],"AVRO/*":[]}""")]
    [Arguments("compatibilities", """{"json/*":["backward"]}""")]
    [Arguments("custom", """["*"]""")]
    public async Task SnapshotRejectsInvalidCapturedCoreCapabilityShapes(string name, string json)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
        {
            var capabilities = record["entity"]!["capabilities"]!.AsObject();
            capabilities["formats"] = new JsonArray("avro/1.11");
            capabilities[name] = JsonNode.Parse(json);
        });

        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Count).IsEqualTo(5);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    public async Task SnapshotPreservesValidCapabilitiesAndNestedExtensions()
    {
        var tree = MemoryLayout.Load();
        JsonNode? expected = null;
        GraphFixture.Record(tree, "/", record =>
        {
            var capabilities = record["entity"]!["capabilities"]!.AsObject();
            capabilities["available"]!["entities"]!["detail"] = new JsonObject { ["source"] = "capture" };
            capabilities["custom"] = new JsonObject { ["enabled"] = true };
            capabilities["custommixed"] = new JsonArray("*", 1);
            capabilities["formats"] = new JsonArray("avro/1.11");
            capabilities["ignores"] = new JsonArray("epoch");
            capabilities["specversions"] = new JsonArray("1.0-RC4", "2.0");
            capabilities["versionmodes"] = new JsonArray("MANUAL", "semver");
            capabilities["compatibilities"] = new JsonObject { ["AVRO/*"] = new JsonArray("backward") };
            expected = capabilities.DeepClone();
        });

        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var native = await snapshot.ReadAsync(new(FederationOperation.Capabilities, "/"));
        var federation = await ((IFederationReadSource)snapshot).ReadAsync(new(FederationOperation.Capabilities, "/"));
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(native.Value.GetRawText()), expected)).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(federation.Metadata.GetRawText()), expected)).IsTrue();
    }

    [Test]
    public async Task SnapshotRejectsCompatibilityFormatsWithoutEnabledFormats()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
        {
            var capabilities = record["entity"]!["capabilities"]!.AsObject();
            capabilities.Remove("formats");
            capabilities["compatibilities"] = new JsonObject { ["avro"] = new JsonArray("backward") };
        });
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Count).IsEqualTo(5);
    }

    [Test]
    public async Task SnapshotAcceptsAnEmptyCompatibilityMapWithoutEnabledFormats()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record =>
        {
            var capabilities = record["entity"]!["capabilities"]!.AsObject();
            capabilities.Remove("formats");
            capabilities["compatibilities"] = new JsonObject();
        });
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var result = await snapshot.ReadAsync(new(FederationOperation.Capabilities, "/"));
        await Assert.That(result.Value.GetProperty("compatibilities").EnumerateObject().Any()).IsFalse();
    }

    [Test]
    public async Task SnapshotCapabilityPatternsUseTheSharedWorkBudgetAndCancellation()
    {
        static MemoryLayout Tree(string pattern)
        {
            var tree = MemoryLayout.Load();
            GraphFixture.Record(tree, "/", record =>
            {
                var capabilities = record["entity"]!["capabilities"]!.AsObject();
                capabilities["formats"] = new JsonArray(new string('x', 96) + "target");
                capabilities["compatibilities"] = new JsonObject { [pattern] = new JsonArray("backward") };
            });
            return tree;
        }

        var simpleBudget = new FederationReadBudget();
        await using var simple = await OciSnapshot.OpenLayoutAsync(Tree("*target"), "offline", simpleBudget);
        var pattern = "*" + new string('x', 24) + "*target";
        var measured = new FederationReadBudget();
        await using var baseline = await OciSnapshot.OpenLayoutAsync(Tree(pattern), "offline", measured);
        await Assert.That(measured.Work).IsGreaterThan(simpleBudget.Work + 2000);

        var exactBudget = new FederationReadBudget(new(maxWork: measured.Work));
        await using var exact = await OciSnapshot.OpenLayoutAsync(Tree(pattern), "offline", exactBudget);
        await Assert.That(exactBudget.Work).IsEqualTo(measured.Work);
        var limitedTree = Tree(pattern);
        await Check.Error(() => OciSnapshot.OpenLayoutAsync(limitedTree, "offline",
            new(new(maxWork: measured.Work - 1))).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(limitedTree.Reads.Count).IsEqualTo(5);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceledTree = Tree(pattern);
        var canceledBudget = new FederationReadBudget();
        await Assert.That(async () => await OciSnapshot.OpenLayoutAsync(canceledTree, "offline", canceledBudget, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(canceledTree.Reads.Count).IsEqualTo(0);
        await Assert.That(canceledBudget.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentViewSuppressesShortselfRegardlessOfItsCapability(bool enabled)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record => record["entity"]!["capabilities"]!["shortself"] = enabled);
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var capabilities = await snapshot.ReadAsync(new(FederationOperation.Capabilities, "/"));
        var version = await snapshot.ReadAsync(new(FederationOperation.Entity, OciDocumentTests.Sample + "/versions/v1"));

        await Assert.That(capabilities.Value.GetProperty("shortself").GetBoolean()).IsEqualTo(enabled);
        await Assert.That(version.Value.TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    public async Task AnOfflineCompleteClaimCannotHideAnExternalVersionInAnUnvisitedBranch()
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (record, media) =>
        {
            if (media == GraphFixture.Config && record["kind"]!.GetValue<string>() == "registry")
            {
                record["snapshot"] = "offline-complete";
            }
            return GraphFixture.Encode(record);
        }, "linked");
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");
        var selected = await snapshot.ReadAsync(new(FederationOperation.Document, OciDocumentTests.Sample));
        await Assert.That(selected.Document!.Length).IsEqualTo(18L);
        await Check.Error(() => snapshot.ValidateAsync().AsTask(), FederationErrorCode.InvalidPackage);
    }
}
