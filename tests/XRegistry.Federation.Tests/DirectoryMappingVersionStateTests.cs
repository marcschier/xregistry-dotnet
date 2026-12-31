// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingVersionStateTests
{
    private const string Item = "/documents/main/assets/item";
    private const string Version = Item + "/versions/v1";
    private static readonly string[] CollectionReferenceFields = ["collections", "entries"];
    private static readonly string[] VersionIdentityFields = ["versionid", "ancestorid", "defaultversionid"];

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ReferenceOrderUsesStoredXidBytesBeforeDecoding(bool collections, bool inline)
    {
        foreach (var storedOrder in new[] { true, false })
        {
            var files = MappingUriFixture.Inline(MemoryTreeReader.Load().Files,
                path => inline && path == (collections ? "indexes/n3.json" : "records/nb.json"), record =>
                {
                    if (collections ? record["entity"]?["xid"]?.GetValue<string>() != "/" :
                        record["xid"]?.GetValue<string>() != Item + "/versions") { return; }
                    var references = record[collections ? "collections" : "entries"]!.AsArray();
                    var second = references[1]!;
                    second["xid"] = collections ? "/%64ocuments" : Item + "/versions/%762";
                    if (storedOrder)
                    {
                        references.RemoveAt(1);
                        references.Insert(0, second);
                    }
                });
            var tree = Tree(files);
            async Task Read()
            {
                await using var mapping = await DirectoryMapping.OpenAsync(tree);
                var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
                await Assert.That(result.SelectedXid).IsEqualTo(Version);
                await Assert.That(result.Metadata.GetProperty("entity").GetProperty("versionid").GetString()).IsEqualTo("v1");
            }
            if (storedOrder) { await Read(); }
            else { await Check.Error(Read, FederationErrorCode.InvalidPackage); }
            await NoDocuments(tree);
            if (storedOrder)
            {
                var prepared = await DirectoryMapping.PreparePublicationAsync(tree);
                await using var reopened = await DirectoryMapping.OpenAsync(prepared);
                await Assert.That(await reopened.ValidateAsync()).IsEqualTo(prepared.Validation);
            }
            else
            {
                await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
            }
        }
    }

    [Test]
    [Arguments("v1")]
    [Arguments("V1")]
    public async Task StoredOrderDoesNotExcuseDuplicateOrCaseCollidingIdentities(string id)
    {
        var files = MappingUriFixture.Inline(MemoryTreeReader.Load().Files, path => path == "records/nb.json", record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Item + "/versions/v2")
            {
                record["entity"]!["xid"] = Item + "/versions/" + id;
                record["entity"]!["versionid"] = id;
            }
            if (record["xid"]?.GetValue<string>() != Item + "/versions") { return; }
            var entries = record["entries"]!.AsArray();
            var second = entries[1]!;
            second["xid"] = Item + "/versions/" + (id == "V1" ? "%561" : "%761");
            entries.RemoveAt(1);
            entries.Insert(0, second);
        });
        var tree = Tree(files);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Contains("records/na.json")).IsFalse();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("same")]
    [Arguments("size")]
    [Arguments("digest")]
    [Arguments("role")]
    public async Task SharedDocumentPathsRequireMatchingDescriptorsAndOneRole(string change)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != Item + "/versions/v2") { return; }
            var document = record["document"]!;
            document["href"] = change == "role" ? "indexes/n6.json" : "documents/n1.bin";
            document["size"] = change == "size" ? 17 : 18;
            document["sha256"] = change == "digest" ? new string('0', 64) :
                "6a47c31b7b7c3b9a1dbc960669f4674ce088c8fc9d9a4f7e9fcc3f6a81f7b86c";
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var first = await mapping.ReadAsync(new(FederationOperation.Document, Version));
        ValueTask<FederationReadResult> Second() => mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v2"));
        if (change == "same")
        {
            var second = await Second();
            await Assert.That(second.SelectedXid).IsEqualTo(Item + "/versions/v2");
            await Assert.That(await DirectoryMappingTests.ReadHex(second.Document!)).IsEqualTo(await DirectoryMappingTests.ReadHex(first.Document!));
        }
        else { await Check.Error(() => Second().AsTask(), FederationErrorCode.InvalidPackage); }
        await Assert.That(tree.Reads.Count(path => path == "documents/n1.bin")).IsEqualTo(1);
    }

    [Test]
    public async Task MetadataOnlyDanglingAliasRejectsDocumentsBeforeOpeningItsIndex()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!["hasdocument"] = false;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        foreach (var suffix in new[] { "", "/versions/v1" })
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document,
                "/mirrors/local/assets/dangling" + suffix)).AsTask(), FederationErrorCode.UnsupportedOperation);
        }
        await Assert.That(tree.Reads.Single()).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments("v2", "v1", false, true)]
    [Arguments("missing", "v1", false, false)]
    [Arguments("v4", "v1", false, false)]
    [Arguments("v2", "v1", true, false)]
    [Arguments("v2", "v3", false, false)]
    [Arguments("v2", "v3", true, true)]
    public async Task SelectiveReadChecksInlineSiblingInExternalVersionIndex(
        string ancestorId, string defaultId, bool siblingIsDefault, bool accepted)
    {
        // Select self-rooted v1. Inline v4 points to v3; v3 can reach external v2 or close a cycle.
        var tree = Tree(MappingUriFixture.Inline(Chain(4).Files,
            path => path is "records/chain-v3.json" or "records/chain-v4.json", record =>
        {
            if (record["entity"] is not JsonObject entity) { return; }
            switch (entity["xid"]?.GetValue<string>())
            {
                case Item + "/meta":
                    entity["defaultversionid"] = defaultId;
                    break;
                case Version:
                    entity["isdefault"] = defaultId == "v1";
                    break;
                case Item + "/versions/v3":
                    entity["ancestorid"] = ancestorId;
                    entity["isdefault"] = siblingIsDefault;
                    break;
            }
        }));
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("isdefault").GetBoolean())
                .IsEqualTo(defaultId == "v1");
        }
        else
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        await Assert.That(tree.Reads.Contains("indexes/n6.json")).IsTrue();
        await Assert.That(tree.Reads.Contains("records/nb.json")).IsFalse();
        await Assert.That(tree.Reads.Contains("records/chain-v3.json")).IsFalse();
        await Assert.That(tree.Reads.Contains("records/chain-v4.json")).IsFalse();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompleteVersionCollectionsRejectMissingAndDuplicateDefaultFlags(bool duplicate)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == (duplicate ? Item + "/versions/v2" : Version)) { record["entity"]!["isdefault"] = duplicate; }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
            FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(FederationOperation.Entity, Version, false)]
    [Arguments(FederationOperation.Entity, Item, true)]
    [Arguments(FederationOperation.Collection, Item + "/versions", false)]
    [Arguments(FederationOperation.Collection, Item + "/versions", true)]
    [Arguments(FederationOperation.Document, Item, true)]
    public async Task SelectedAncestryCannotBeMissingOrCyclic(FederationOperation operation, string xid, bool cycle)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Version)
            {
                record["entity"]!["ancestorid"] = cycle ? "v2" : "missing";
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(operation, xid)).AsTask(), FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(1, false)]
    [Arguments(2, true)]
    [Arguments(3, true)]
    public async Task TheCompleteIndexEnforcesRetentionBeforeReturningASelectedVersion(int maximum, bool accepted)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!["maxversions"] = maximum;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("isdefault").GetBoolean()).IsTrue();
        }
        else
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SingleVersionRootIsCheckedAcrossTheResourcesVersionMetadata(bool separateRoot)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!["singleversionroot"] = true;
            }
            if (xid == Item + "/versions/v2" && separateRoot) { record["entity"]!["ancestorid"] = "v2"; }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (separateRoot)
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        else
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("ancestorid").GetString()).IsEqualTo("v1");
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("createdat", FederationOperation.Collection, Item + "/versions")]
    [Arguments("createdat", FederationOperation.Entity, Version)]
    [Arguments("modifiedat", FederationOperation.Collection, Item + "/versions")]
    [Arguments("modifiedat", FederationOperation.Document, Item)]
    public async Task CompleteVersionReadsRejectAutomaticAncestryOutOfTimestampOrder(
        string mode, FederationOperation operation, string xid)
    {
        var tree = Changed(record =>
        {
            var entity = record["entity"];
            var entityXid = entity?["xid"]?.GetValue<string>();
            if (entityXid == "/")
            {
                var definition = entity!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!;
                definition["versionmode"] = mode;
                definition["singleversionroot"] = true;
            }
            if (entityXid is Version or Item + "/versions/v2")
            {
                entity!["modifiedat"] = "2026-09-05T00:00:00Z";
                entity[mode] = entityXid == Version ? "2026-09-04T00:00:02Z" : "2026-09-04T00:00:01Z";
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(operation, xid)).AsTask(), FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    public async Task CompleteVersionReadsRejectNonSemverIdsInSemverMode()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != "/") { return; }
            var definition = record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!;
            definition["versionmode"] = "semver";
            definition["singleversionroot"] = true;
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var failure = await Check.Error(
            () => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message.Contains("Semantic Version 2.0.0", StringComparison.Ordinal)).IsTrue();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("1.0.0", "2.0.0", true)]
    [Arguments("2.0.0", "1.0.0", false)]
    public async Task CompleteVersionReadsCheckSemverPrecedence(string rootId, string childId, bool accepted)
    {
        string MapId(string value) => value switch { "v1" => rootId, "v2" => childId, _ => value };
        string MapXid(string value) => value.Replace("/versions/v1", "/versions/" + rootId, StringComparison.Ordinal)
            .Replace("/versions/v2", "/versions/" + childId, StringComparison.Ordinal);
        var tree = Changed(record =>
        {
            if (record["entity"] is JsonObject entity)
            {
                var xid = entity["xid"]!.GetValue<string>();
                if (xid == "/")
                {
                    var definition = entity["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!;
                    definition["versionmode"] = "semver";
                    definition["singleversionroot"] = true;
                }
                entity["xid"] = MapXid(xid);
                if (entity["xref"] is JsonNode xref)
                {
                    entity["xref"] = MapXid(xref.GetValue<string>());
                }
                foreach (var name in VersionIdentityFields)
                {
                    if (entity[name] is JsonNode value) { entity[name] = MapId(value.GetValue<string>()); }
                }
            }
            else if (record["xid"] is JsonNode xid)
            {
                record["xid"] = MapXid(xid.GetValue<string>());
            }
            foreach (var name in CollectionReferenceFields)
            {
                if (record[name] is not JsonArray references) { continue; }
                foreach (var reference in references)
                {
                    reference!["xid"] = MapXid(reference["xid"]!.GetValue<string>());
                }
                record[name] = new JsonArray(references.OrderBy(reference => reference!["xid"]!.GetValue<string>(),
                    StringComparer.Ordinal).Select(reference => reference!.DeepClone()).ToArray());
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (!accepted)
        {
            var failure = await Check.Error(
                () => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
                FederationErrorCode.InvalidPackage);
            await Assert.That(failure.Message.Contains("versionmode", StringComparison.Ordinal)).IsTrue();
        }
        else
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(2);
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task CompleteVersionReadsCheckStickyDefaultSelection(bool sticky, bool accepted)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Item + "/meta")
            {
                record["entity"]!["defaultversionsticky"] = sticky;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (!accepted)
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        else
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(2);
        }
        await NoDocuments(tree);
    }

    [Test]
    public async Task CompleteVersionReadsRejectNonBooleanStickyDefault()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Item + "/meta")
            {
                record["entity"]!["defaultversionsticky"] = "false";
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
            FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(FederationOperation.Collection, Item + "/versions")]
    [Arguments(FederationOperation.Entity, Version)]
    [Arguments(FederationOperation.Document, Item)]
    public async Task SingleVersionLimitRejectsStickyDefaultOnCompleteAndSelectedReads(
        FederationOperation operation, string xid)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!["maxversions"] = 1;
            }
            if (record["xid"]?.GetValue<string>() == Item + "/versions")
            {
                record["entries"]!.AsArray().RemoveAt(1);
                record["count"] = 1;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var failure = await Check.Error(() => mapping.ReadAsync(new(operation, xid)).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message.Contains("one-Version Resource", StringComparison.Ordinal)).IsTrue();
        await NoDocuments(tree);
    }

    [Test]
    public async Task CompleteVersionReadsAcceptTheNewestNonStickyDefault()
    {
        var tree = Changed(record =>
        {
            var entity = record["entity"];
            var xid = entity?["xid"]?.GetValue<string>();
            if (xid == Item + "/meta")
            {
                entity!["defaultversionid"] = "v2";
                entity["defaultversionsticky"] = false;
            }
            else if (xid is Version or Item + "/versions/v2")
            {
                entity!["isdefault"] = xid != Version;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
        await Assert.That(result.Metadata.GetProperty("entities").GetProperty("v2").GetProperty("isdefault").GetBoolean())
            .IsTrue();
        await NoDocuments(tree);
    }

    [Test]
    public async Task SelectedManualVersionReadRemainsLimitedToItsAncestorChain()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Item + "/meta")
            {
                record["entity"]!["defaultversionsticky"] = false;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
        await Assert.That(result.SelectedXid).IsEqualTo(Version);
        await Assert.That(tree.Reads.Contains("records/nb.json")).IsFalse();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(FederationOperation.Entity, Version)]
    [Arguments(FederationOperation.Entity, Item)]
    [Arguments(FederationOperation.Collection, Item + "/versions")]
    [Arguments(FederationOperation.Document, Item)]
    public async Task MatchVersionsCannotBeIgnoredByAnExactOrCompleteRead(FederationOperation operation, string xid)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/")
            {
                record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!["attributes"]!["purpose"]!["matchversions"] = true;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(operation, xid)).AsTask(), FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("9007199254740992", "9007199254740992.0", true)]
    [Arguments("9007199254740992", "9007199254740993", false)]
    public async Task NestedMatchingScalarsUseExactNumbers(string first, string second, bool accepted)
    {
        var tree = MatchingScalar("integer", first, second);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
            await Assert.That(result.Metadata.GetProperty("entities").GetProperty("v1").GetProperty("settings").GetProperty("value").GetRawText())
                .IsEqualTo(first);
            await Assert.That(result.Metadata.GetProperty("entities").GetProperty("v2").GetProperty("settings").GetProperty("value").GetRawText())
                .IsEqualTo(second);
        }
        else
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("\"2026-01-01T01:00:00.0000000010+01:00\"", "\"2026-01-01T00:00:00.000000001Z\"", true)]
    [Arguments("\"2026-01-01T00:00:00.000000001Z\"", "\"2026-01-01T00:00:00.000000002Z\"", false)]
    public async Task MatchingTimestampsCompareInstantsWithoutDiscardingSubTickPrecision(string first, string second, bool accepted)
    {
        var tree = MatchingScalar("timestamp", first, second);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("settings").GetProperty("value").GetString())
                .IsEqualTo("2026-01-01T01:00:00.0000000010+01:00");
        }
        else
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(8, true)]
    [Arguments(9, false)]
    public async Task SelectedAncestryHasAnInclusiveTraversalDepthBudget(int count, bool accepted)
    {
        var tree = Chain(count);
        var budget = new FederationReadBudget(new(maxDepth: 8));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);
        var xid = Item + "/versions/v" + count;

        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, xid));
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("ancestorid").GetString()).IsEqualTo("v7");
        }
        else
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, xid)).AsTask(),
                FederationErrorCode.LimitExceeded);
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(8, true)]
    [Arguments(9, false)]
    public async Task CompleteVersionSetHasAnInclusiveTraversalDepthBudget(int count, bool accepted)
    {
        var tree = Chain(count);
        var budget = new FederationReadBudget(new(maxDepth: 8));
        await using var mapping = await DirectoryMapping.OpenAsync(tree, budget);

        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(count);
        }
        else
        {
            await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions")).AsTask(),
                FederationErrorCode.LimitExceeded);
        }
        await NoDocuments(tree);
    }

    private static MemoryTreeReader MatchingScalar(string type, string first, string second) => Changed(record =>
    {
        var xid = record["entity"]?["xid"]?.GetValue<string>();
        if (xid == "/")
        {
            record["entity"]!["modelsource"]!["groups"]!["documents"]!["resources"]!["assets"]!["attributes"]!["settings"] =
                JsonNode.Parse("{\"type\":\"object\",\"attributes\":{\"value\":{\"type\":\"" + type + "\",\"matchversions\":true}}}");
        }
        if (xid is Version or Item + "/versions/v2")
        {
            record["entity"]!["settings"] = JsonNode.Parse("{\"value\":" + (xid == Version ? first : second) + "}");
        }
    });

    private static MemoryTreeReader Chain(int count)
    {
        var original = MemoryTreeReader.Load().Files;
        var additions = new JsonArray();
        for (var index = 3; index <= count; index++)
        {
            var record = JsonNode.Parse(original["records/na.json"])!;
            var xid = Item + "/versions/v" + index;
            record["entity"]!["xid"] = xid;
            record["entity"]!["versionid"] = "v" + index;
            record["entity"]!["ancestorid"] = "v" + (index - 1);
            record["entity"]!["isdefault"] = false;
            var path = "records/chain-v" + index + ".json";
            var bytes = Encoding.UTF8.GetBytes(record.ToJsonString());
            original.Add(path, bytes);
            JsonNode reference = new JsonObject
            {
                ["kind"] = "version",
                ["xid"] = xid,
                ["href"] = path,
                ["size"] = bytes.Length,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            };
            additions.Add(reference);
        }
        return Tree(MappingUriFixture.Rewrite(original, record =>
        {
            if (record["xid"]?.GetValue<string>() != Item + "/versions") { return; }
            var entries = record["entries"]!.AsArray();
            foreach (var addition in additions) { entries.Add(addition!.DeepClone()); }
            record["count"] = entries.Count;
            record["entries"] = new JsonArray(entries.OrderBy(entry => entry!["xid"]!.GetValue<string>(), StringComparer.Ordinal)
                .Select(entry => entry!.DeepClone()).ToArray());
        }));
    }

    private static MemoryTreeReader Changed(Action<JsonObject> change) =>
        Tree(MappingUriFixture.Rewrite(MemoryTreeReader.Load().Files, change));

    private static MemoryTreeReader Tree(IReadOnlyDictionary<string, byte[]> files)
    {
        var tree = new MemoryTreeReader();
        foreach (var pair in files) { tree.Files.Add(pair.Key, pair.Value); }
        return tree;
    }

    private static async Task NoDocuments(MemoryTreeReader tree)
    {
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments("OpenAPI/3.1", "openapi/3.1")]
    [Arguments("OpenAPI/3.1", "OpenAPI/3.1")]
    public async Task ApiVersionFormatsCaseOnlyDifferencesAreAcceptedAcrossCompleteVersionSet(
        string firstFormat, string secondFormat)
    {
        var tree = ApiVersions(firstFormat, secondFormat);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var result = await mapping.ReadAsync(new(FederationOperation.Collection, ApiItem + "/versions"));
        var versions = result.Metadata.GetProperty("entities");

        await Assert.That(mapping.Model.Groups["documents"].Singular).IsEqualTo("apigroup");
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo("api");
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(versions.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(ApiItem + "/versions/v1");
        await Assert.That(versions.GetProperty("v2").GetProperty("xid").GetString()).IsEqualTo(ApiItem + "/versions/v2");
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo(firstFormat);
        await Assert.That(versions.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo(secondFormat);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("OpenAPI/3.1", "OpenAPI/3.0")]
    [Arguments("OpenAPI/3.1", "AsyncAPI/3.1")]
    public async Task DistinctApiVersionFormatsAreRejectedAcrossCompleteVersionSet(
        string firstFormat, string secondFormat)
    {
        var tree = ApiVersions(firstFormat, secondFormat);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var error = await Check.Error(
            () => mapping.ReadAsync(new(FederationOperation.Collection, ApiItem + "/versions")).AsTask(),
            FederationErrorCode.InvalidPackage);

        await Assert.That(error.Message).IsEqualTo(
            "Captured API Versions do not use one case-insensitively equal format identifier.");
        await NoDocuments(tree);
    }

    [Test]
    public async Task SingleApiVersionFormatIsAcceptedInCompleteVersionSet()
    {
        var tree = ApiVersions("OpenAPI/3.1", "OpenAPI/3.1", singleton: true);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        var result = await mapping.ReadAsync(new(FederationOperation.Collection, ApiItem + "/versions"));
        var versions = result.Metadata.GetProperty("entities");

        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(1);
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await NoDocuments(tree);
    }

    private const string ApiItem = "/documents/main/assets/item";

    private static MemoryTreeReader ApiVersions(string firstFormat, string secondFormat, bool singleton = false) =>
        Tree(MappingUriFixture.Rewrite(MemoryTreeReader.Load().Files, record =>
        {
            if (record["entity"] is JsonObject entity)
            {
                var originalXid = entity["xid"]?.GetValue<string>();
                if (originalXid is not null) { entity["xid"] = ToApiXid(originalXid); }
                if (entity["assetid"] is JsonNode assetId)
                {
                    entity["apiid"] = assetId.DeepClone();
                    entity.Remove("assetid");
                }

                if (originalXid == "/")
                {
                    entity["modelsource"]!["groups"]!["documents"]!["singular"] = "apigroup";
                    var resources = entity["modelsource"]!["groups"]!["documents"]!["resources"]!.AsObject();
                    var api = resources["assets"]!.AsObject();
                    api["singular"] = "api";
                    api["attributes"]!["format"] = new JsonObject { ["type"] = "string", ["required"] = true };
                }
                else if (originalXid == "/documents/main")
                {
                    entity["apigroupid"] = entity["documentid"]!.DeepClone();
                    entity.Remove("documentid");
                }
                else if (originalXid is not null && ToApiXid(originalXid) == ApiItem + "/versions/v1")
                {
                    entity["format"] = firstFormat;
                }
                else if (originalXid is not null && ToApiXid(originalXid) == ApiItem + "/versions/v2")
                {
                    entity["format"] = secondFormat;
                }
                if (originalXid is not null && originalXid.StartsWith("/independent/", StringComparison.Ordinal) &&
                    entity["apiid"] is JsonNode unrelatedAssetId)
                {
                    entity["assetid"] = unrelatedAssetId.DeepClone();
                    entity.Remove("apiid");
                }
            }

            if (record["xid"] is JsonValue xid) { record["xid"] = ToApiXid(xid.GetValue<string>()); }
            if (record["meta"] is JsonObject meta && meta["xid"] is JsonValue metaXid)
            {
                meta["xid"] = ToApiXid(metaXid.GetValue<string>());
            }
            foreach (var field in CollectionReferenceFields)
            {
                if (record[field] is not JsonArray references) { continue; }
                foreach (var reference in references)
                {
                    var referenceXid = reference?["xid"]?.GetValue<string>();
                    if (referenceXid is not null) { reference!["xid"] = ToApiXid(referenceXid); }
                }
                record[field] = new JsonArray(references.OrderBy(reference => reference!["xid"]!.GetValue<string>(),
                    StringComparer.Ordinal).Select(reference => reference!.DeepClone()).ToArray());
            }
            if (singleton && record["xid"]?.GetValue<string>() == ApiItem + "/versions" &&
                record["entries"] is JsonArray entries)
            {
                record["entries"] = new JsonArray(entries[0]!.DeepClone());
                record["count"] = 1;
            }
        }));

    private static string ToApiXid(string xid) => xid;

    [Test]
    [Arguments("document", "api", null, null, false)]
    [Arguments("document", "api", "OpenAPI/3.1", null, false)]
    [Arguments("document", "api", "OpenAPI/3.1", null, true)]
    [Arguments("document", "api", "OpenAPI/3.1", "AsyncAPI/3.1", true)]
    [Arguments("apigroup", "artifact", "OpenAPI/3.1", "AsyncAPI/3.1", true)]
    public async Task DirectoryNonApiFormatsDoNotImposeApiRule(
        string groupKind, string resourceKind, string? first, string? second, bool secondPresent)
    {
        var tree = DirectoryFormatTree(groupKind, resourceKind, first, second, secondPresent);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
        var versions = result.Metadata.GetProperty("entities");
        await Assert.That(mapping.Model.Groups["documents"].Singular).IsEqualTo(groupKind);
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo(resourceKind);
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        var v1 = versions.GetProperty("v1");
        var v2 = versions.GetProperty("v2");
        var rawGroup = JsonNode.Parse(tree.Files["records/n4.json"])!["entity"]!;
        await Assert.That(rawGroup[groupKind + "id"]!.GetValue<string>()).IsEqualTo("main");
        await Assert.That(v1.GetProperty(resourceKind + "id").GetString()).IsEqualTo("item");
        await Assert.That(v1.GetProperty("xid").GetString()).IsEqualTo(Item + "/versions/v1");
        await Assert.That(v2.GetProperty("xid").GetString()).IsEqualTo(Item + "/versions/v2");
        await Assert.That(v1.TryGetProperty("format", out var left)).IsEqualTo(first is not null);
        if (first is not null) { await Assert.That(left.GetString()).IsEqualTo(first); }
        await Assert.That(v2.TryGetProperty("format", out var right)).IsEqualTo(secondPresent);
        if (secondPresent && second is null) { await Assert.That(right.ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null); }
        if (second is not null) { await Assert.That(right.GetString()).IsEqualTo(second); }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectoryApiVersionsRejectMissingAndNullFormats(bool explicitNull)
    {
        var tree = DirectoryFormatTree("apigroup", "api", "OpenAPI/3.1", null, explicitNull);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Assert.That(mapping.Model.Groups["documents"].Singular).IsEqualTo("apigroup");
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo("api");
        var raw = JsonNode.Parse(tree.Files["records/nb.json"])!["entity"]!.AsObject();
        await Assert.That(raw["xid"]!.GetValue<string>()).IsEqualTo(Item + "/versions/v2");
        await Assert.That(raw.ContainsKey("format")).IsEqualTo(explicitNull);
        if (explicitNull) { await Assert.That(raw["format"] is null).IsTrue(); }
        var error = await Check.Error(() => mapping.ReadAsync(
            new(FederationOperation.Collection, Item + "/versions")).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(error.Message.Contains("must declare a format identifier", StringComparison.Ordinal)).IsTrue();
        await Assert.That(error.Diagnostic).IsEqualTo("invalid_attribute");
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected an API domain diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/format");
        await Assert.That(tree.Reads.Contains("records/nb.json")).IsTrue();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("OpenAPI/3.1", true)]
    [Arguments("openapi/3.1", true)]
    [Arguments("OpenAPI/3.0", false)]
    public async Task DirectoryNonApiFormatMatchVersionsIgnoresCase(string second, bool accepted)
    {
        var tree = DirectoryFormatTree("document", "api", "OpenAPI/3.1", second, true, matchFormat: true);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        if (!accepted)
        {
            var error = await Check.Error(() => mapping.ReadAsync(
                new(FederationOperation.Collection, Item + "/versions")).AsTask(), FederationErrorCode.InvalidPackage);
            await Assert.That(error.Message).IsEqualTo("Captured Versions violate a model matchversions constraint.");
        }
        else
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Collection, Item + "/versions"));
            var versions = result.Metadata.GetProperty("entities");
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
            await Assert.That(versions.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo(second);
            await Assert.That(versions.GetProperty("v1").GetProperty("apiid").GetString()).IsEqualTo("item");
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("openapi/3.1", true)]
    [Arguments("AsyncAPI/3.1", false)]
    public async Task DirectorySelectedVersionChecksOwningGroupApiFormats(string second, bool accepted)
    {
        var tree = DirectoryFormatTree("apigroup", "api", "OpenAPI/3.1", second, true);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var before = tree.Reads.Count;
        if (accepted)
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("apiid").GetString()).IsEqualTo("item");
        }
        else
        {
            var error = await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
            await Assert.That(error.Message).IsEqualTo(
                "Captured API Versions do not use one case-insensitively equal format identifier.");
        }
        await Assert.That(tree.Reads.Skip(before).Contains("records/nb.json")).IsTrue();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("apigroup", "OpenAPI/3.1", true)]
    [Arguments("apigroup", "OpenAPI//3", false)]
    [Arguments("document", "OpenAPI//3", true)]
    public async Task DirectorySingleApiVersionValidatesFormatSyntax(string groupKind, string format, bool accepted)
    {
        var tree = DirectoryFormatTree(groupKind, "api", format, null, false, singleton: true);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Assert.That(mapping.Model.Groups["documents"].Singular).IsEqualTo(groupKind);
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo("api");
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Attributes["format"].Required).IsFalse();
        var index = JsonNode.Parse(tree.Files["indexes/n6.json"])!;
        await Assert.That(index["count"]!.GetValue<int>()).IsEqualTo(1);
        await Assert.That(index["entries"]![0]!["xid"]!.GetValue<string>()).IsEqualTo(Version);
        var rawGroup = JsonNode.Parse(tree.Files["records/n4.json"])!["entity"]!.AsObject();
        await Assert.That(rawGroup.ContainsKey("format")).IsFalse();
        if (!accepted)
        {
            var error = await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Version)).AsTask(),
                FederationErrorCode.InvalidPackage);
            await CheckDirectoryApiFormatError(error, "API format must be a non-empty identifier");
        }
        else
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, Version));
            await Assert.That(result.SelectedXid).IsEqualTo(Version);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("versionid").GetString()).IsEqualTo("v1");
        }
        await Assert.That(tree.Reads.Contains("records/nb.json")).IsFalse();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("apigroup", "OpenAPI/3.1", true)]
    [Arguments("apigroup", "Open API/3", false)]
    [Arguments("document", "Open API/3", true)]
    public async Task DirectoryApiGroupValidatesFormatSyntax(string groupKind, string format, bool accepted)
    {
        var tree = DirectoryFormatTree(groupKind, "api", null, null, false, groupFormat: format, emptyGroup: true);
        foreach (var path in new[] { "indexes/n4.json", "indexes/n7.json" })
        {
            var index = JsonNode.Parse(tree.Files[path])!;
            await Assert.That(index["count"]!.GetValue<int>()).IsEqualTo(0);
            await Assert.That(index["entries"]!.AsArray().Count).IsEqualTo(0);
        }
        var rawGroup = JsonNode.Parse(tree.Files["records/n4.json"])!["entity"]!;
        await Assert.That(rawGroup["format"]!.GetValue<string>()).IsEqualTo(format);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        if (!accepted)
        {
            var error = await Check.Error(() => mapping.ReadAsync(
                new(FederationOperation.Entity, "/documents/main")).AsTask(), FederationErrorCode.InvalidPackage);
            await CheckDirectoryApiFormatError(error, "API format must be a non-empty identifier");
        }
        else
        {
            var result = await mapping.ReadAsync(new(FederationOperation.Entity, "/documents/main"));
            var group = result.Metadata.GetProperty("entity");
            await Assert.That(result.SelectedXid).IsEqualTo("/documents/main");
            await Assert.That(group.GetProperty(groupKind + "id").GetString()).IsEqualTo("main");
            await Assert.That(group.GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(group.GetProperty("assetscount").GetInt32()).IsEqualTo(0);
            await Assert.That(group.GetProperty("notescount").GetInt32()).IsEqualTo(0);
        }
        await Assert.That(tree.Reads.Contains("records/na.json")).IsFalse();
        await Assert.That(tree.Reads.Contains("records/nb.json")).IsFalse();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(false, "case")]
    [Arguments(true, "case")]
    [Arguments(false, "restriction-case")]
    [Arguments(true, "restriction-case")]
    [Arguments(false, "different")]
    [Arguments(true, "different")]
    [Arguments(false, "syntax")]
    [Arguments(true, "syntax")]
    [Arguments(false, "missing")]
    [Arguments(true, "missing")]
    [Arguments(false, "null")]
    [Arguments(true, "null")]
    [Arguments(false, "restriction")]
    [Arguments(true, "restriction")]
    [Arguments(false, "sibling-restriction")]
    [Arguments(true, "sibling-restriction")]
    public async Task DirectoryApiAliasDocumentAndLabelSelectionCheckTargetVersions(bool label, string scenario)
    {
        var tree = DirectoryApiAliasTree(scenario);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Assert.That(mapping.Model.Groups["documents"].Singular).IsEqualTo("document");
        await Assert.That(mapping.Model.Groups["mirrors"].Singular).IsEqualTo("apigroup");
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo("api");
        await Assert.That(ReferenceEquals(mapping.Model.Groups["documents"].Resources["assets"],
            mapping.Model.Groups["mirrors"].Resources["assets"])).IsTrue();
        var request = label
            ? new FederationReadRequest(FederationOperation.Collection, "/mirrors/local/assets", new("stage", "production"))
            : new FederationReadRequest(FederationOperation.Document, "/mirrors/local/assets/copy");
        var rawTargetV2 = JsonNode.Parse(tree.Files["records/nb.json"])!["entity"]!.AsObject();
        await Assert.That(rawTargetV2["xid"]!.GetValue<string>()).IsEqualTo(Item + "/versions/v2");
        if (scenario is "case" or "restriction-case")
        {
            await Assert.That(rawTargetV2["format"]!.GetValue<string>()).IsEqualTo("openapi/3.1");
        }
        if (scenario is "missing" or "null")
        {
            await Assert.That(rawTargetV2.ContainsKey("format")).IsEqualTo(scenario == "null");
            if (scenario == "null") { await Assert.That(rawTargetV2["format"] is null).IsTrue(); }
        }
        var before = tree.Reads.Count;
        if (scenario is "case" or "restriction-case")
        {
            var result = await mapping.ReadAsync(request);
            if (label)
            {
                await Assert.That(result.SelectedXid).IsEqualTo("/mirrors/local/assets/copy");
                await Assert.That(result.Metadata.GetProperty("entity").GetProperty("meta").GetProperty("xref").GetString())
                    .IsEqualTo(Item);
                await NoDocuments(tree);
            }
            else
            {
                await Assert.That(result.SelectedXid).IsEqualTo(Version);
                await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!))
                    .IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
                await Assert.That(tree.Reads.Contains("documents/n1.bin")).IsTrue();
            }
        }
        else
        {
            var error = await Check.Error(() => mapping.ReadAsync(request).AsTask(), FederationErrorCode.InvalidPackage);
            if (scenario == "different")
            {
                await Assert.That(error.Message).IsEqualTo(
                    "Captured API alias Versions do not use one case-insensitively equal format identifier.");
            }
            else
            {
                var message = scenario switch
                {
                    "syntax" => "API format must be a non-empty identifier",
                    "restriction" or "sibling-restriction" => "differs from its owning Group's format",
                    _ => "must declare a format identifier",
                };
                await CheckDirectoryApiFormatError(error, message);
            }
            await NoDocuments(tree);
        }
        await Assert.That(tree.Reads.Skip(before).Contains("records/nb.json")).IsTrue();
    }

    [Test]
    [Arguments("chain")]
    [Arguments("dangling")]
    public async Task DirectoryApiAliasDoesNotFollowASecondHopOrDanglingTarget(string alias)
    {
        var tree = DirectoryApiAliasTree("case");
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Assert.That(mapping.Model.Groups["documents"].Singular).IsEqualTo("document");
        await Assert.That(mapping.Model.Groups["mirrors"].Singular).IsEqualTo("apigroup");
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo("api");
        await Assert.That(ReferenceEquals(mapping.Model.Groups["documents"].Resources["assets"],
            mapping.Model.Groups["mirrors"].Resources["assets"])).IsTrue();
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document,
            "/mirrors/local/assets/" + alias)).AsTask(), FederationErrorCode.NotFound);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, true, false, false)]
    [Arguments(false, true, false, true)]
    [Arguments(true, false, false, false)]
    [Arguments(true, false, false, true)]
    [Arguments(true, true, false, false)]
    [Arguments(true, true, false, true)]
    [Arguments(false, false, true, false)]
    [Arguments(false, false, true, true)]
    [Arguments(false, true, true, false)]
    [Arguments(false, true, true, true)]
    [Arguments(true, false, true, false)]
    [Arguments(true, false, true, true)]
    [Arguments(true, true, true, false)]
    [Arguments(true, true, true, true)]
    public async Task DirectoryImportedResourceUsesOwningGroupInBothAccessOrders(
        bool apiInDocuments, bool apiFirst, bool invalidApi, bool reverseModel)
    {
        var tree = DirectoryTwoOwners(apiInDocuments, invalidApi, reverseModel);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Assert.That(ReferenceEquals(mapping.Model.Groups["documents"].Resources["assets"],
            mapping.Model.Groups["mirrors"].Resources["assets"])).IsTrue();
        await Assert.That(mapping.Model.Groups[apiInDocuments ? "documents" : "mirrors"].Singular).IsEqualTo("apigroup");
        await Assert.That(mapping.Model.Groups["documents"].Resources["assets"].Singular).IsEqualTo("api");
        var declaredOrder = mapping.Model.Source.RootElement.GetProperty("groups").EnumerateObject()
            .Select(property => property.Name).Where(name => name is "documents" or "mirrors").ToArray();
        await Assert.That(declaredOrder.SequenceEqual(reverseModel
            ? new[] { "mirrors", "documents" } : new[] { "documents", "mirrors" })).IsTrue();
        const string imported = "/mirrors/local/assets/copy";
        var api = (apiInDocuments ? Item : imported) + "/versions";
        var generic = (apiInDocuments ? imported : Item) + "/versions";
        foreach (var path in apiFirst ? new[] { api, generic } : new[] { generic, api })
        {
            if (path == api && invalidApi)
            {
                var error = await Check.Error(() => mapping.ReadAsync(
                    new(FederationOperation.Collection, path)).AsTask(), FederationErrorCode.InvalidPackage);
                await Assert.That(error.Message).IsEqualTo(
                    "Captured API Versions do not use one case-insensitively equal format identifier.");
                break;
            }
            var result = await mapping.ReadAsync(new(FederationOperation.Collection, path));
            var versions = result.Metadata.GetProperty("entities");
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
            await Assert.That(versions.GetProperty("v1").GetProperty("xid").GetString()).IsEqualTo(path + "/v1");
            await Assert.That(versions.GetProperty("v2").GetProperty("format").GetString())
                .IsEqualTo(path == api ? "openapi/3.1" : "AsyncAPI/3.1");
        }
        await NoDocuments(tree);
    }

    private static MemoryTreeReader DirectoryFormatTree(string groupKind, string resourceKind, string? first,
        string? second, bool secondPresent, bool matchFormat = false, bool singleton = false,
        string? groupFormat = null, bool emptyGroup = false) => Changed(record =>
    {
        var entity = record["entity"] as JsonObject;
        var xid = entity?["xid"]?.GetValue<string>();
        if (xid == "/")
        {
            var group = entity!["modelsource"]!["groups"]!["documents"]!;
            group["singular"] = groupKind;
            group["attributes"] = new JsonObject { ["format"] = "string" };
            var resource = group["resources"]!["assets"]!;
            resource["singular"] = resourceKind;
            resource["versionmode"] = "manual";
            resource["singleversionroot"] = false;
            var formatDefinition = new JsonObject { ["type"] = "string" };
            if (matchFormat) { formatDefinition["matchversions"] = true; }
            resource["attributes"]!["format"] = formatDefinition;
        }
        else if (xid == "/documents/main")
        {
            if (groupKind != "document")
            {
                entity![groupKind + "id"] = entity!["documentid"]!.DeepClone();
                entity!.Remove("documentid");
            }
            if (groupFormat is not null) { entity!["format"] = groupFormat; }
        }
        if (xid is not null && (xid.StartsWith("/documents/main/assets/", StringComparison.Ordinal) ||
            xid.StartsWith("/mirrors/local/assets/", StringComparison.Ordinal)) && entity!["assetid"] is JsonNode id)
        {
            entity![resourceKind + "id"] = id.DeepClone();
            if (resourceKind != "asset") { entity!.Remove("assetid"); }
        }
        if (xid == Version && first is not null) { entity!["format"] = first; }
        if (xid == Item + "/versions/v2" && secondPresent) { entity!["format"] = second; }
        if (singleton && record["xid"]?.GetValue<string>() == Item + "/versions")
        {
            record["entries"] = new JsonArray(record["entries"]![0]!.DeepClone());
            record["count"] = 1;
        }
        if (emptyGroup && record["xid"]?.GetValue<string>() is "/documents/main/assets" or "/documents/main/notes")
        {
            record["entries"] = new JsonArray();
            record["count"] = 0;
        }
    });

    private static MemoryTreeReader DirectoryApiAliasTree(string scenario) => Changed(record =>
    {
        var entity = record["entity"] as JsonObject;
        var xid = entity?["xid"]?.GetValue<string>();
        if (xid == "/")
        {
            var groups = entity!["modelsource"]!["groups"]!;
            var resource = groups["documents"]!["resources"]!["assets"]!;
            resource["singular"] = "api";
            resource["versionmode"] = "manual";
            resource["singleversionroot"] = false;
            resource["attributes"]!["format"] = new JsonObject { ["type"] = "string" };
            groups["mirrors"]!["singular"] = "apigroup";
            groups["mirrors"]!["attributes"] = new JsonObject { ["format"] = "string" };
        }
        if (xid == "/mirrors/local")
        {
            entity!["apigroupid"] = entity!["mirrorid"]!.DeepClone();
            entity!.Remove("mirrorid");
            if (scenario is "restriction" or "restriction-case" or "sibling-restriction")
            {
                entity!["format"] = scenario switch
                {
                    "restriction" => "AsyncAPI/3.1",
                    "sibling-restriction" => "OpenAPI/3.1",
                    _ => "openapi/3.1",
                };
            }
        }
        if (xid is not null && (xid.StartsWith("/documents/main/assets/", StringComparison.Ordinal) ||
            xid.StartsWith("/mirrors/local/assets/", StringComparison.Ordinal)) && entity!["assetid"] is JsonNode id)
        {
            entity!["apiid"] = id.DeepClone();
            entity!.Remove("assetid");
        }
        if (xid == Version) { entity!["format"] = "OpenAPI/3.1"; }
        if (xid == Item + "/versions/v2" && scenario != "missing")
        {
            entity!["format"] = scenario switch
            {
                "different" or "sibling-restriction" => "AsyncAPI/3.1",
                "syntax" => "OpenAPI//3",
                "null" => null,
                _ => "openapi/3.1",
            };
        }
    });

    private static MemoryTreeReader DirectoryTwoOwners(bool apiInDocuments, bool invalidApi, bool reverseModel)
    {
        const string imported = "/mirrors/local/assets/copy";
        var files = MemoryTreeReader.Load().Files;
        var resource = Clone("records/n8.json");
        var meta = Clone("records/n9.json");
        var first = Clone("records/na.json");
        var second = Clone("records/nb.json");
        var index = Clone("indexes/n6.json");
        meta["entity"]!["assetid"] = "copy";
        first["entity"]!["assetid"] = "copy";
        second["entity"]!["assetid"] = "copy";
        resource["entity"]!["assetid"] = "copy";
        resource["meta"]!["href"] = "records/shared-meta.json";
        resource["collections"]![0]!["href"] = "indexes/shared-versions.json";
        index["entries"]![0]!["href"] = "records/shared-v1.json";
        index["entries"]![1]!["href"] = "records/shared-v2.json";
        Store("records/n13.json", resource);
        Store("records/shared-meta.json", meta);
        Store("records/shared-v1.json", first);
        Store("records/shared-v2.json", second);
        Store("indexes/shared-versions.json", index);

        return Tree(MappingUriFixture.Rewrite(files, record =>
        {
            var entity = record["entity"] as JsonObject;
            var xid = entity?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                var groups = entity!["modelsource"]!["groups"]!;
                groups["documents"]!["singular"] = apiInDocuments ? "apigroup" : "document";
                groups["mirrors"]!["singular"] = apiInDocuments ? "mirror" : "apigroup";
                var definition = groups["documents"]!["resources"]!["assets"]!;
                definition["singular"] = "api";
                definition["versionmode"] = "manual";
                definition["singleversionroot"] = false;
                definition["attributes"]!["format"] = new JsonObject { ["type"] = "string" };
                var groupMap = groups.AsObject();
                var documents = groupMap["documents"]!.DeepClone();
                var mirrors = groupMap["mirrors"]!.DeepClone();
                groupMap.Remove("documents");
                groupMap.Remove("mirrors");
                if (reverseModel)
                {
                    groupMap["mirrors"] = mirrors;
                    groupMap["documents"] = documents;
                }
                else
                {
                    groupMap["documents"] = documents;
                    groupMap["mirrors"] = mirrors;
                }
            }
            if (xid == "/documents/main" && apiInDocuments)
            {
                entity!["apigroupid"] = entity!["documentid"]!.DeepClone();
                entity!.Remove("documentid");
            }
            if (xid == "/mirrors/local" && !apiInDocuments)
            {
                entity!["apigroupid"] = entity!["mirrorid"]!.DeepClone();
                entity!.Remove("mirrorid");
            }
            if (xid is not null && (xid.StartsWith("/documents/main/assets/", StringComparison.Ordinal) ||
                xid.StartsWith("/mirrors/local/assets/", StringComparison.Ordinal)) && entity!["assetid"] is JsonNode id)
            {
                entity!["apiid"] = id.DeepClone();
                entity!.Remove("assetid");
            }
            if (xid == Version || xid == imported + "/versions/v1") { entity!["format"] = "OpenAPI/3.1"; }
            if (xid == Item + "/versions/v2" || xid == imported + "/versions/v2")
            {
                var apiOwner = (xid == Item + "/versions/v2") == apiInDocuments;
                entity!["format"] = apiOwner && !invalidApi ? "openapi/3.1" : "AsyncAPI/3.1";
            }
        }));

        JsonNode Clone(string path) => JsonNode.Parse(Encoding.UTF8.GetString(files[path])
            .Replace(Item, imported, StringComparison.Ordinal))!;
        void Store(string path, JsonNode value) => files[path] = Encoding.UTF8.GetBytes(value.ToJsonString());
    }

    private static async Task CheckDirectoryApiFormatError(FederationException error, string message)
    {
        await Assert.That(error.Diagnostic).IsEqualTo("invalid_attribute");
        await Assert.That(error.Message.Contains(message, StringComparison.Ordinal)).IsTrue();
        var cause = error.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected an API domain diagnostic.");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo("/format");
    }
}
