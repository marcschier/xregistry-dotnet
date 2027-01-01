// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingInlineTests
{
    private const string Version = "/documents/main/assets/item/versions/v1";

    [Test]
    public async Task SelectedDraftWalkthroughOpensItsExactInlineRegistryAndDocument()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MappingDraft.md"));
        var marker = source.IndexOf("**`registry.json`**", StringComparison.Ordinal);
        var fence = source.IndexOf("```json", marker, StringComparison.Ordinal);
        var start = source.IndexOf('\n', fence) + 1;
        var end = source.IndexOf("\n```", start, StringComparison.Ordinal);
        var root = Encoding.UTF8.GetBytes(source[start..end] + "\n");
        var document = "{\"type\":\"string\"}\n"u8.ToArray();
        await Assert.That(root.Length).IsEqualTo(6131);
        await Assert.That(Convert.ToHexString(SHA256.HashData(root)).ToLowerInvariant())
            .IsEqualTo("cf679704edd89c2364b3163c063d9d8f6a5361e0cf54acf2ae0bd90987fa3ccb");
        var tree = new MemoryTreeReader();
        tree.Files.Add("registry.json", root);
        tree.Files.Add("source/specs/widget.json", document);
        var budget = new FederationReadBudget(new(maxObjects: 9, maxDepth: 6));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/widget"));
        await Assert.That(result.SelectedXid).IsEqualTo("/documents/main/assets/widget/versions/v1");
        await Assert.That(result.Document!.ContentType).IsEqualTo("application/schema+json");
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document)).IsEqualTo(Convert.ToHexString(document));
        var validation = await mapping.ValidateAsync();
        await Assert.That(validation.MetadataObjects).IsEqualTo(1);
        await Assert.That(validation.Documents).IsEqualTo(1);
        await Assert.That(budget.ObjectsRead).IsEqualTo(9L);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json,source/specs/widget.json");
    }

    [Test]
    [Arguments("all")]
    [Arguments("indexes")]
    [Arguments("records")]
    public async Task InlineAndSplitTreesProduceTheSameCapturedGraph(string placement)
    {
        var splitTree = MemoryTreeReader.Load();
        await using var split = await DirectoryMapping.OpenAsync(splitTree);
        var expected = await split.ReadAsync(new(FederationOperation.Entity, "/"));
        var tree = Rewrite(path => placement switch
        {
            "all" => true,
            "indexes" => path.StartsWith("indexes/", StringComparison.Ordinal),
            _ => path.StartsWith("records/", StringComparison.Ordinal)
        });
        var expectedMetadataFiles = tree.Files.Keys.Count(path =>
            path == "registry.json" || path.StartsWith("indexes/", StringComparison.Ordinal) ||
            path.StartsWith("records/", StringComparison.Ordinal));
        var budget = new FederationReadBudget(new(maxObjects: 40));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        var actual = await mapping.ReadAsync(new(FederationOperation.Entity, "/"));
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(actual.Metadata.GetRawText()),
            JsonNode.Parse(expected.Metadata.GetRawText()))).IsTrue();
        await Assert.That(tree.Reads.Count).IsEqualTo(expectedMetadataFiles);
        await Assert.That(tree.Reads.All(path => path == "registry.json" ||
            path.StartsWith("indexes/", StringComparison.Ordinal) ||
            path.StartsWith("records/", StringComparison.Ordinal))).IsTrue();

        var validation = await mapping.ValidateAsync();
        await Assert.That(validation.MetadataObjects).IsEqualTo(expectedMetadataFiles);
        await Assert.That(validation.Documents).IsEqualTo(3);
        await Assert.That(budget.ObjectsRead).IsEqualTo(40L);
        await Assert.That(tree.Reads.Count(path => path == "registry.json")).IsEqualTo(1);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    public async Task InlineTargetsRemainPinnedToTheCapturedContainingBytes()
    {
        var tree = Rewrite(_ => true);
        var bytes = (byte[])tree.Files["registry.json"].Clone();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        tree.Files["registry.json"] = [0xff];

        var result = await mapping.ReadAsync(new(FederationOperation.Document, Version));
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
        await Assert.That(mapping.Context.RootSha256).IsEqualTo(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json,documents/n1.bin");
    }

    [Test]
    public async Task TrustedRootIntegrityPrecedesParsingInlineTargets()
    {
        var tree = Rewrite(_ => true);
        var expected = Convert.ToHexString(SHA256.HashData(tree.Files["registry.json"])).ToLowerInvariant();
        tree.Context = new("memory", "urn:test:tree", rootSha256: expected);
        tree.Files["registry.json"] = [0xff];
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.IntegrityError);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    public async Task MixedInlineReferencesVerifyExternalFilesBeforeParsing()
    {
        var tree = Rewrite(path => path != "records/n4.json");
        tree.Files["records/n4.json"] = [0xff];
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
            FederationErrorCode.IntegrityError);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json,records/n4.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(2);
    }

    [Test]
    public async Task InlineReadsRejectChangedContextAndCancellationWithoutOpeningAnotherFile()
    {
        var tree = Rewrite(_ => true);
        var selectedContext = tree.Context;
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        tree.Context = new("memory", "urn:test:changed");
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
            FederationErrorCode.InconsistentSnapshot);

        tree.Context = selectedContext;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(async () => await mapping.ReadAsync(new(FederationOperation.Entity, Version),
            cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("null")]
    [Arguments("array")]
    [Arguments("mixed-href")]
    [Arguments("mixed-size")]
    [Arguments("mixed-sha256")]
    [Arguments("extra")]
    [Arguments("kind")]
    [Arguments("xid")]
    [Arguments("format")]
    [Arguments("version")]
    [Arguments("missing-format")]
    [Arguments("missing-version")]
    [Arguments("count-mismatch")]
    public async Task InvalidInlineReferencesAndTargetsAreRejected(string change)
    {
        var tree = Rewrite(_ => true, root =>
        {
            if (root["entity"]?["xid"]?.GetValue<string>() != "/") { return; }
            var reference = root["collections"]!.AsArray()
                .Single(item => item!["xid"]!.GetValue<string>() == "/documents")!.AsObject();
            switch (change)
            {
                case "missing": reference.Remove("inline"); break;
                case "null": reference["inline"] = null; break;
                case "array": reference["inline"] = new JsonArray(); break;
                case "mixed-href": reference["href"] = "records/other.json"; break;
                case "mixed-size": reference["size"] = 0; break;
                case "mixed-sha256": reference["sha256"] = new string('0', 64); break;
                case "extra": reference["extra"] = true; break;
                case "kind": reference["inline"]!["kind"] = "group"; break;
                case "xid": reference["inline"]!["xid"] = "/other"; break;
                case "format": reference["inline"]!["format"] = "other"; break;
                case "version": reference["inline"]!["formatversion"] = "2"; break;
                case "missing-format": reference["inline"]!.AsObject().Remove("format"); break;
                case "missing-version": reference["inline"]!.AsObject().Remove("formatversion"); break;
                case "count-mismatch":
                    reference["inline"]!["count"] =
                    reference["inline"]!["entries"]!.AsArray().Count + 1; break;
            }
        });
        await Check.Error(async () =>
        {
            await using var mapping = await DirectoryMapping.OpenAsync(tree);
            await mapping.ReadAsync(new(FederationOperation.Entity, Version));
        }, FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task AnUnknownVersionInAnExternalFileRemainsUnsupported()
    {
        var tree = Rewrite(_ => false, node =>
        {
            if (node["kind"]?.GetValue<string>() == "collection" && node["xid"]?.GetValue<string>() == "/documents")
            {
                node["formatversion"] = "2";
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
            FederationErrorCode.UnsupportedVersion);
    }

    [Test]
    public async Task OpeningAMetadataFileValidatesEvenUnrequestedInlineTargets()
    {
        var tree = Rewrite(_ => true, node =>
        {
            if (node["kind"]?.GetValue<string>() == "collection" && node["xid"]?.GetValue<string>() == "/categories")
            {
                node["formatversion"] = "2";
            }
        });
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    public async Task PortablePathCollisionsUseFullCaseFoldingBeforeOpeningEitherFile()
    {
        var tree = Rewrite(_ => false, node =>
        {
            if (node["entity"]?["xid"]?.GetValue<string>() != "/") { return; }
            node["collections"]![0]!["href"] = "Straße.json";
            node["collections"]![1]!["href"] = "STRASSE.json";
        });
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Single()).IsEqualTo("registry.json");
        tree.Reads.Clear();
        await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Single()).IsEqualTo("registry.json");
    }

    [Test]
    public async Task PublicationKeepsCanonicallyEquivalentPathsDistinct()
    {
        var names = new[] { "caf\u00e9.json", "cafe\u0301.json" };
        var originals = new List<string>();
        var tree = Rewrite(_ => false, node =>
        {
            if (node["entity"]?["xid"]?.GetValue<string>() != "/") { return; }
            for (var i = 0; i < names.Length; i++)
            {
                var entry = node["collections"]![i]!;
                originals.Add(entry["href"]!.GetValue<string>());
                entry["href"] = names[i];
            }
        });
        for (var i = 0; i < names.Length; i++)
        {
            tree.Files.Add(names[i], tree.Files[originals[i]]);
            tree.Files.Remove(originals[i]);
        }

        var prepared = await DirectoryMapping.PreparePublicationAsync(tree);
        foreach (var name in names)
        {
            await Assert.That(prepared.Paths.Contains(name)).IsTrue();
            using var stream = await prepared.OpenReadAsync(name);
            using var copy = new MemoryStream();
            await stream!.CopyToAsync(copy);
            await Assert.That(copy.ToArray().SequenceEqual(tree.Files[name])).IsTrue();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PreparedPublicationIncludesOnlyReachableFilesAndSurvivesSourceChanges(bool inline)
    {
        var tree = Rewrite(_ => inline);
        tree.Files.Add("not-in-the-closure.bin", [0xff]);
        var root = tree.Files["registry.json"].ToArray();
        var prepared = await DirectoryMapping.PreparePublicationAsync(tree);
        await Assert.That(prepared.Paths.Count).IsEqualTo(inline ? 4 : 40);
        await Assert.That(prepared.Paths.Contains("not-in-the-closure.bin")).IsFalse();
        await Assert.That(tree.Reads.Count).IsEqualTo(prepared.Paths.Count);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
        tree.Files["registry.json"][0] ^= 0xff;
        tree.Files.Clear();

        using var stored = await prepared.OpenReadAsync("registry.json");
        using var result = new MemoryStream();
        await stored!.CopyToAsync(result);
        await Assert.That(result.ToArray().SequenceEqual(root)).IsTrue();
        await Assert.That(await prepared.OpenReadAsync("REGISTRY.json")).IsNull();
        await using var reopened = await DirectoryMapping.OpenAsync(prepared);
        await Assert.That(await reopened.ValidateAsync()).IsEqualTo(prepared.Validation);
        var read = await reopened.ReadAsync(new(FederationOperation.Document, Version));
        await Assert.That(await DirectoryMappingTests.ReadHex(read.Document!)).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task AliasCannotOwnEvenAnEmptyVersionIndex(bool inlineMeta, bool inlineIndex)
    {
        const string alias = "/mirrors/local/assets/copy";
        var index = JsonNode.Parse("""
            {"format":"xregistry-document-tree","formatversion":"1","kind":"collection",
             "xid":"/mirrors/local/assets/copy/versions","count":0,"entries":[]}
            """)!;
        var bytes = Encoding.UTF8.GetBytes(index.ToJsonString());
        var tree = Rewrite(path => inlineMeta && path == "records/n14.json", record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != alias) { return; }
            var reference = new JsonObject { ["kind"] = "collection", ["xid"] = alias + "/versions" };
            if (inlineIndex) { reference["inline"] = index; }
            else
            {
                reference["href"] = "indexes/forbidden.json";
                reference["size"] = bytes.Length;
                reference["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            }
            record["collections"]!.AsArray().Add(reference);
        });
        if (!inlineIndex) { tree.Files.Add("indexes/forbidden.json", bytes); }
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, alias)).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Contains("indexes/forbidden.json")).IsFalse();
    }

    [Test]
    public async Task PreparedPublicationRejectsAnInvalidOrOverBudgetClosure()
    {
        var tree = MemoryTreeReader.Load();
        var bytes = tree.Files.Where(file => file.Key != ".gitattributes").Sum(file => file.Value.Length);
        var prepared = await DirectoryMapping.PreparePublicationAsync(tree, new(new(maxResultBytes: bytes)));
        await Assert.That(prepared.Paths.Sum(path => tree.Files[path].Length)).IsEqualTo(bytes);
        await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree, new(new(maxResultBytes: bytes - 1))).AsTask(),
            FederationErrorCode.LimitExceeded);
        tree.Files["documents/n0.bin"][0] ^= 1;
        await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree).AsTask(), FederationErrorCode.IntegrityError);
    }

    [Test]
    public async Task InlineObjectsCountAgainstTheCumulativeObjectLimit()
    {
        var rootBudget = new FederationReadBudget(new(maxObjects: 36));
        var root = Rewrite(_ => true);
        await Check.Error(() => DirectoryMapping.OpenAsync(root, rootBudget).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(rootBudget.ObjectsRead).IsEqualTo(36L);
        await Assert.That(string.Join(",", root.Reads)).IsEqualTo("registry.json");

        var budget = new FederationReadBudget(new(maxObjects: 39));
        await using var mapping = await DirectoryMapping.OpenAsync(Rewrite(_ => true), budget);
        await Check.Error(() => mapping.ValidateAsync().AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(budget.ObjectsRead).IsEqualTo(39L);
        await Check.Error(() => mapping.ValidateAsync().AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(budget.ObjectsRead).IsEqualTo(39L);
    }

    [Test]
    public async Task LimitedMixedTreeSelectionCannotReturnOneMatchBeforeReadingTheOther()
    {
        MemoryTreeReader Tree() => Rewrite(path => path.StartsWith("indexes/", StringComparison.Ordinal), node =>
        {
            if (node["entity"]?["xid"]?.GetValue<string>() == "/documents/main/assets/CON/versions/a:b@c.")
            {
                node["entity"]!["labels"] = JsonNode.Parse("""{"stage":"production"}""");
            }
        });
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents/main/assets",
            new("stage", "production"));
        var completeTree = Tree();
        var measured = new FederationReadBudget();
        await using var complete = await DirectoryMapping.OpenAsync(completeTree, measured);
        await Check.Error(() => complete.ReadAsync(request).AsTask(), FederationErrorCode.Ambiguous);

        var limitedTree = Tree();
        var limited = new FederationReadBudget(new(maxObjects: measured.ObjectsRead - 1));
        await using var mapping = await DirectoryMapping.OpenAsync(limitedTree, limited);
        await Check.Error(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(limitedTree.Reads.Contains("records/n7.json")).IsTrue();
        await Assert.That(limitedTree.Reads.Contains("records/na.json")).IsFalse();
        await Assert.That(limitedTree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();

        var collectionTree = Tree();
        await using var collection = await DirectoryMapping.OpenAsync(collectionTree,
            new(new(maxObjects: measured.ObjectsRead - 1)));
        await Check.Error(() => collection.ReadAsync(new(FederationOperation.Collection,
            "/documents/main/assets")).AsTask(), FederationErrorCode.LimitExceeded);
        await Assert.That(collectionTree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task InlineDepthIsBoundedAndResetsAtAnExternalFile()
    {
        var exact = new FederationReadBudget(new(maxDepth: 6));
        await using var allowed = await DirectoryMapping.OpenAsync(Rewrite(_ => true), exact);
        await allowed.ReadAsync(new(FederationOperation.Entity, Version));

        var limited = new FederationReadBudget(new(maxDepth: 5));
        await Check.Error(() => DirectoryMapping.OpenAsync(Rewrite(_ => true), limited).AsTask(),
            FederationErrorCode.LimitExceeded);

        var reset = new FederationReadBudget(new(maxDepth: 5));
        var groupFiles = new HashSet<string>(StringComparer.Ordinal)
            { "records/n0.json", "records/n4.json", "records/nf.json", "records/n10.json" };
        var tree = Rewrite(path => !groupFiles.Contains(path));
        await using var mixed = await DirectoryMapping.OpenAsync(tree, reset);
        await mixed.ReadAsync(new(FederationOperation.Entity, Version));
        await Assert.That(tree.Reads.Contains("records/n4.json")).IsTrue();
    }

    private static MemoryTreeReader Rewrite(Func<string, bool> inline, Action<JsonObject>? change = null)
    {
        var tree = new MemoryTreeReader();
        foreach (var pair in MappingUriFixture.Inline(MemoryTreeReader.Load().Files, inline, change))
        {
            tree.Files.Add(pair.Key, pair.Value);
        }
        return tree;
    }
}
