// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingCapabilityTests
{
    [Test]
    [Arguments("capabilities")]
    [Arguments("entities")]
    [Arguments("model")]
    public async Task SnapshotCapabilitiesCannotOmitCoreRequiredAccess(string name)
    {
        var tree = Capabilities(capabilities => capabilities["available"]!.AsObject().Remove(name));
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments("capabilities")]
    [Arguments("entities")]
    [Arguments("model")]
    public async Task EveryAvailableAccessEntryRequiresAnExplicitMutableBoolean(string name)
    {
        var tree = Capabilities(capabilities => capabilities["available"]![name]!.AsObject().Remove("mutable"));
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    [Arguments("entities", "ENTITIES")]
    [Arguments("model", "Model")]
    [Arguments("custom", "CUSTOM")]
    public async Task AvailableNamesCannotDifferOnlyByCase(string name, string duplicate)
    {
        var tree = Capabilities(capabilities =>
        {
            var available = capabilities["available"]!.AsObject();
            if (!available.ContainsKey(name))
            {
                available[name] = new JsonObject { ["mutable"] = false };
            }
            available[duplicate] = available[name]!.DeepClone();
        });

        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    [Arguments("\"FILTER\"")]
    [Arguments("\"sort\"")]
    [Arguments("7")]
    public async Task MappingCannotAdvertiseUnimplementedOrMalformedFlags(string flag)
    {
        var tree = Capabilities(capabilities => capabilities["flags"] = JsonNode.Parse("[" + flag + "]"));
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("mutable-list")]
    [Arguments("mutable-object")]
    [Arguments("shortself-type")]
    public async Task MappingRejectsMutableClaimsAndMalformedShortselfCapabilities(string change)
    {
        var tree = Capabilities(capabilities =>
        {
            switch (change)
            {
                case "mutable-list": capabilities["mutable"] = new JsonArray("entities"); break;
                case "mutable-object": capabilities["mutable"] = new JsonObject(); break;
                case "shortself-type": capabilities["shortself"] = "false"; break;
            }
        });

        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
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
    public async Task MappingRejectsInvalidCapturedCoreCapabilityShapes(string name, string json)
    {
        var tree = Capabilities(capabilities =>
        {
            capabilities["formats"] = new JsonArray("avro/1.11");
            capabilities[name] = JsonNode.Parse(json);
        });

        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    public async Task MappingPreservesValidCapabilitiesAndNestedExtensions()
    {
        var tree = Capabilities(capabilities =>
        {
            capabilities["available"]!["entities"]!["detail"] = new JsonObject { ["source"] = "capture" };
            capabilities["custom"] = new JsonObject { ["enabled"] = true };
            capabilities["custommixed"] = new JsonArray("*", 1);
            capabilities["flags"] = new JsonArray("DOC", "inline");
            capabilities["formats"] = new JsonArray("avro/1.11");
            capabilities["ignores"] = new JsonArray("epoch");
            capabilities["specversions"] = new JsonArray("1.0-RC4", "2.0");
            capabilities["versionmodes"] = new JsonArray("MANUAL", "semver");
            capabilities["compatibilities"] = new JsonObject { ["AVRO/*"] = new JsonArray("backward") };
        });
        var expected = JsonNode.Parse(tree.Files["registry.json"])!["entity"]!["capabilities"];

        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Capabilities, "/"));
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetRawText()), expected)).IsTrue();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    public async Task MappingRejectsCompatibilityFormatsWithoutEnabledFormats()
    {
        var tree = Capabilities(capabilities =>
        {
            capabilities.AsObject().Remove("formats");
            capabilities["compatibilities"] = new JsonObject { ["avro"] = new JsonArray("backward") };
        });
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    public async Task MappingAcceptsAnEmptyCompatibilityMapWithoutEnabledFormats()
    {
        var tree = Capabilities(capabilities =>
        {
            capabilities.Remove("formats");
            capabilities["compatibilities"] = new JsonObject();
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Capabilities, "/"));
        await Assert.That(result.Metadata.GetProperty("compatibilities").EnumerateObject().Any()).IsFalse();
    }

    [Test]
    public async Task MappingCapabilityPatternsUseTheSharedWorkBudgetAndCancellation()
    {
        static MemoryTreeReader Tree(string pattern) => Capabilities(capabilities =>
        {
            capabilities["formats"] = new JsonArray(new string('x', 96) + "target");
            capabilities["compatibilities"] = new JsonObject { [pattern] = new JsonArray("backward") };
        });
        var simpleBudget = new FederationReadBudget();
        await using var simple = await DirectoryMapping.OpenAsync(Tree("*target"), simpleBudget);
        var pattern = "*" + new string('x', 24) + "*target";
        var measured = new FederationReadBudget();
        await using var baseline = await DirectoryMapping.OpenAsync(Tree(pattern), measured);
        await Assert.That(measured.Work).IsGreaterThan(simpleBudget.Work + 2000);

        var exactBudget = new FederationReadBudget(new(maxWork: measured.Work));
        await using var exact = await DirectoryMapping.OpenAsync(Tree(pattern), exactBudget);
        await Assert.That(exactBudget.Work).IsEqualTo(measured.Work);
        var limitedTree = Tree(pattern);
        await Check.Error(() => DirectoryMapping.OpenAsync(limitedTree,
            new(new(maxWork: measured.Work - 1))).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(string.Join(",", limitedTree.Reads)).IsEqualTo("registry.json");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var canceledTree = Tree(pattern);
        var canceledBudget = new FederationReadBudget();
        await Assert.That(async () => await DirectoryMapping.OpenAsync(canceledTree, canceledBudget, cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(canceledTree.Reads.Count).IsEqualTo(0);
        await Assert.That(canceledBudget.Work).IsEqualTo(0L);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentViewSuppressesShortselfRegardlessOfItsCapability(bool enabled)
    {
        var tree = Capabilities(capabilities => capabilities["shortself"] = enabled);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var capabilities = await mapping.ReadAsync(new(FederationOperation.Capabilities, "/"));
        var version = await mapping.ReadAsync(new(FederationOperation.Entity, "/documents/main/assets/item/versions/v1"));

        await Assert.That(capabilities.Metadata.GetProperty("shortself").GetBoolean()).IsEqualTo(enabled);
        await Assert.That(version.Metadata.GetProperty("entity").TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task DefinedCapabilityNamesAreCaseInsensitiveAndDocumentViewFlagsAreRetained()
    {
        var tree = Capabilities(capabilities =>
        {
            var available = capabilities["available"]!.AsObject();
            var entities = available["entities"]!.DeepClone();
            available.Remove("entities");
            available["ENTITIES"] = entities;
            capabilities["flags"] = JsonNode.Parse("""["DOC","inline"]""");
            capabilities["mutable"] = new JsonArray();
            capabilities["shortself"] = false;
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Capabilities, "/"));

        await Assert.That(result.Metadata.GetProperty("available").GetProperty("ENTITIES").GetProperty("mutable").GetBoolean()).IsFalse();
        await Assert.That(result.Metadata.GetProperty("flags")[0].GetString()).IsEqualTo("DOC");
        await Assert.That(result.Metadata.GetProperty("mutable").GetArrayLength()).IsEqualTo(0);
        await Assert.That(result.Metadata.GetProperty("shortself").GetBoolean()).IsFalse();
        await Assert.That(tree.Reads.Count).IsEqualTo(1);
    }

    private static MemoryTreeReader Capabilities(Action<JsonObject> change)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        change(root["entity"]!["capabilities"]!.AsObject());
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        return tree;
    }
}
