// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;
using static XRegistry.Server.Tests.RegistryCapabilityTests;

namespace XRegistry.Server.Tests;

public class RegistryReadonlyIgnoreTests
{
    [Test]
    [Arguments("true")]
    [Arguments("\"TRUE\"")]
    [Arguments("{}")]
    public async Task OrdinaryWritesCannotOverrideTheDefaultMetaReadonlyValue(string value)
    {
        const string resource = "/teams/g/notes/open";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, resource, "{}");
        var original = (await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
        await Assert.That(original.GetProperty("readonly").GetBoolean()).IsFalse();

        await Send(engine, RegistryAction.Patch, resource,
            $$$"""{"name":"updated","meta":{"readonly":{{{value}}}}}""");

        var updated = (await Send(engine, RegistryAction.Read, resource)).Metadata!.RootElement;
        await Assert.That(updated.GetProperty("name").GetString()).IsEqualTo("updated");

        await Send(engine, RegistryAction.Patch, resource + "/meta",
            $$$"""{"labels":{"source":"meta-patch"},"readonly":{{{value}}}}""");
        var meta = (await Send(engine, RegistryAction.Read, resource + "/meta", null,
            new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("labels").GetProperty("source").GetString()).IsEqualTo("meta-patch");
        await Assert.That(meta.GetProperty("readonly").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task ReadonlyIgnoreOmitsOnlyLockedResourcesAndPreservesOtherEpochGuards()
    {
        var engine = await SeedReadonly();
        const string collection = "/teams/g/notes";
        const string locked = collection + "/locked";
        var before = (await Send(engine, RegistryAction.Read, locked)).Metadata!.RootElement.GetRawText();
        var beforeMeta = (await Send(engine, RegistryAction.Read, locked + "/meta")).Metadata!.RootElement;
        await Assert.That(beforeMeta.GetProperty("readonly").GetBoolean()).IsTrue();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, collection, """
            {"open":{"name":"rolled back"},"locked":{"name":"rejected"}}
            """), "readonly");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That((await Send(engine, RegistryAction.Read, collection + "/open")).Metadata!.RootElement
            .GetProperty("epoch").GetInt32()).IsEqualTo(0);

        var result = await Send(engine, RegistryAction.Patch, collection, """
            {"locked":{"name":"not applied","epoch":999,"meta":{"readonly":false}},"open":{"epoch":0,"name":"updated"}}
            """, new KeyValuePair<string, string?>("ignore", "readonly"));
        await Assert.That(result.Metadata!.RootElement.EnumerateObject().Single().Name).IsEqualTo("open");
        await Assert.That((await Send(engine, RegistryAction.Read, locked)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await Send(engine, RegistryAction.Read, locked + "/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(beforeMeta.GetRawText());
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes", """
            {"locked":{"name":"ignored"},"open":{"epoch":0,"name":"stale"}}
            """, new KeyValuePair<string, string?>("ignore", "readonly")), "mismatched_epoch");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/open")).Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("updated");
    }

    [Test]
    [Arguments("/teams/g/notes/locked")]
    [Arguments("/teams/g/notes/locked/meta")]
    [Arguments("/teams/g/notes/locked/versions")]
    [Arguments("/teams/g/notes/locked/versions/1")]
    public async Task IgnoringTheOnlyTargetedReadonlyResourceIsBadFlag(string path)
    {
        var engine = await SeedReadonly();
        var action = path.EndsWith("/versions", StringComparison.Ordinal) ? RegistryAction.Post : RegistryAction.Patch;
        await ExpectCode(() => Send(engine, action, path, "{}", new KeyValuePair<string, string?>("ignore", "readonly")), "bad_flag");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("*")]
    [Arguments("readonly,epoch")]
    public async Task AllIgnoreSpellingsSkipReadonlyButDoNotEraseNestedIdentityChecks(string? ignore)
    {
        var engine = await SeedReadonly();
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/notes", """
            {"locked":{"notdefined":{}},"open":{"epoch":999,"name":"changed"}}
            """, new KeyValuePair<string, string?>("ignore", ignore));
        await Assert.That(result.Metadata!.RootElement.EnumerateObject().Single().Name).IsEqualTo("open");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes", """
            {"locked":{},"open":{"noteid":"wrong"}}
            """, new KeyValuePair<string, string?>("ignore", ignore)), "mismatched_id");
    }

    [Test]
    public async Task NestedAndRepeatedReadonlyIgnorePreserveTheLockedSubtree()
    {
        var engine = await SeedReadonly();
        var response = await Send(engine, RegistryAction.Post, "/teams/g", """
            {"notes":{"locked":{"name":"ignored"},"open":{"epoch":999,"name":"updated"}}}
            """, new("ignore", "readonly"), new("ignore", "epoch"));
        await Assert.That(response.Metadata!.RootElement.GetProperty("notes").EnumerateObject().Single().Name).IsEqualTo("open");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes", null, new KeyValuePair<string, string?>("ignore", "readonly"));
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes")).Metadata!.RootElement.EnumerateObject().Single().Name).IsEqualTo("locked");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/teams/g", null,
            new KeyValuePair<string, string?>("ignore", "readonly")), "bad_flag");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/locked")).Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("locked");
    }

    [Test]
    public async Task IgnoreDefaultVersionFieldsPreservesSelectionAndStickiness()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1","name":"first"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2","name":"second"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"v1","defaultversionsticky":true}""");

        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"v2"}""",
            new KeyValuePair<string, string?>("ignore", "defaultversionid"));
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionsticky":false}""",
            new KeyValuePair<string, string?>("ignore", "defaultversionsticky"));

        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        await Assert.That(meta.GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://registry.example/catalog/teams/g/notes/n/versions/v1");
    }

    [Test]
    public async Task IgnoreIdOnTargetedVersionStripsResourceAndVersionIdentifiers()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1","name":"before"}""");

        var result = await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/v1",
            """{"noteid":"different","versionid":"different","name":"updated"}""",
            new KeyValuePair<string, string?>("ignore", "id"));

        await Assert.That(result.Metadata!.RootElement.GetProperty("noteid").GetString()).IsEqualTo("n");
        await Assert.That(result.Metadata.RootElement.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(result.Metadata.RootElement.GetProperty("name").GetString()).IsEqualTo("updated");
    }

    [Test]
    public async Task IgnoreIdDoesNotStripIdentifiersInDirectCollectionRequests()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"before"}""");
        var ignore = new KeyValuePair<string, string?>("ignore", "id");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes",
            """{"n":{"noteid":"other","name":"must not persist"}}""", ignore), "mismatched_id");
        var retained = await Send(engine, RegistryAction.Read, "/teams/g/notes/n");
        await Assert.That(retained.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("before");

        await Send(engine, RegistryAction.Patch, "/teams/g/notes",
            """{"n":{"noteid":"n","name":"updated"}}""", ignore);
        var updated = await Send(engine, RegistryAction.Read, "/teams/g/notes/n");
        await Assert.That(updated.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("updated");
    }

    [Test]
    public async Task UnsupportedReadonlyIgnoreAndMalformedCollectionEntriesReject()
    {
        var engine = await SeedReadonly();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes",
            """{"locked":null}""", new KeyValuePair<string, string?>("ignore", "readonly")), "bad_request");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"ignores":["epoch"]}""");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes",
            """{"locked":{},"open":{}}""", new KeyValuePair<string, string?>("ignore", "readonly")), "bad_ignore");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes",
            """{"locked":{}}"""), "readonly");
    }
    internal static async Task<RegistryEngine> SeedReadonly()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store);
        await Send(engine, RegistryAction.Post, "/teams/g/notes", """{"locked":{"name":"locked"},"open":{"name":"open"}}""");
        using var snapshot = await store.ReadSnapshotAsync();
        var record = snapshot.Find("/teams/g/notes/locked")!;
        var metadata = JsonNode.Parse(record.Metadata.RootElement.GetRawText())!.AsObject();
        metadata["attributes"]!["readonly"] = true;
        using var candidate = await store.PrepareAsync(snapshot.Generation,
            [RegistryMutation.Put(record.Key, RegistryJson.Parse(metadata.ToJsonString()))]);
        await candidate.CommitAsync();
        return engine;
    }
}
