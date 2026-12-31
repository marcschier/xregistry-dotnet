// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;

namespace XRegistry.Server.Tests;

public class LifecycleTests
{
    [Test]
    [Arguments("/teams", """{"g":{"notes":{"":{}}}}""")]
    [Arguments("/teams/g/notes", """{"n":{"versions":{"":{}}}}""")]
    [Arguments("/teams/g/notes/n/versions", """{"v":{"noteid":false,"versionid":"v"}}""")]
    public async Task CollectionDeleteIgnoresUnrelatedAttributes(string path, string body)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/v", "{}");
        await Send(engine, RegistryAction.Delete, path, body);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/v"), "not_found");
    }

    [Test]
    [Arguments("/teams", "teamid")]
    [Arguments("/teams/g/notes", "noteid")]
    [Arguments("/teams/g/notes/n/versions", "versionid")]
    public async Task CollectionDeleteChecksMemberIdentityEvenWhenTheKeyIsAbsent(string path, string id)
    {
        var engine = Create();
        const string version = "/teams/g/notes/n/versions/v";
        await Send(engine, RegistryAction.Replace, version, "{}");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, path,
            $$$"""{"absent":{"{{{id}}}":"other"}}"""), "mismatched_id");
        await Send(engine, RegistryAction.Delete, path, $$$"""{"absent":{"{{{id}}}":"absent"}}""");
        await Assert.That((await Send(engine, RegistryAction.Read, version)).Metadata!.RootElement.GetProperty("versionid").GetString())
            .IsEqualTo("v");
    }

    [Test]
    [Arguments("/teams/g", "inline", "missing", "bad_inline")]
    [Arguments("/teams/g", "filter", "name!x", "bad_filter")]
    [Arguments("/teams/g", "sort", "name", "sort_noncollection")]
    [Arguments("/teams", "sort", "name=sideways", "bad_sort")]
    public async Task InvalidProjectionFlagsCannotBypassValidationWithoutAResponseBody(
        string path, string name, string value, string code)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        using var before = await store.ReadSnapshotAsync();
        foreach (var action in new[] { RegistryAction.Options, RegistryAction.Delete })
        {
            await ExpectCode(() => Send(engine, action, path, null, new KeyValuePair<string, string?>(name, value)), code);
        }
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(after.Find("/teams/g")).IsNotNull();
    }

    [Test]
    public async Task PostCollectionsReturnsOnlyProcessedChildrenAndDeleteGuardsAreAtomic()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/a", "{}");
        var post = await Send(engine, RegistryAction.Post, "/", """{"teams":{"b":{},"c":{}}}""");
        await Assert.That(post.Metadata!.RootElement.EnumerateObject().Select(static property => property.Name).ToArray()).IsEquivalentTo(["teams"], StringComparer.Ordinal);
        await Assert.That(post.Metadata.RootElement.GetProperty("teams").EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["b", "c"], StringComparer.Ordinal);
        await Send(engine, RegistryAction.Patch, "/teams/b", "{}");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/teams", """{"a":{"epoch":0},"b":{"epoch":0}}"""), "mismatched_epoch");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams")).Metadata!.RootElement.EnumerateObject().Count()).IsEqualTo(3);
        await Send(engine, RegistryAction.Delete, "/teams", "{}");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams")).Metadata!.RootElement.EnumerateObject().Count()).IsEqualTo(3);
        await Send(engine, RegistryAction.Delete, "/teams", """{"a":{"epoch":null},"b":{"epoch":1},"missing":{}}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams")).Metadata!.RootElement.EnumerateObject()
            .Select(static property => property.Name).ToArray()).IsEquivalentTo(["c"], StringComparer.Ordinal);
        await Send(engine, RegistryAction.Delete, "/teams");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams")).Metadata!.RootElement.EnumerateObject().Count()).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OwnerPostResponseBudgetOnlyCountsProcessedCollections(bool group)
    {
        var store = new InMemoryRegistryPersistence();
        var writer = Create(persistence: store);
        var text = new string('x', 3500);
        var target = group ? "/teams/g" : "/";
        await Send(writer, RegistryAction.Patch, target, "{\"name\":\"" + text + "\",\"description\":\"" + text + "\"}");
        var bounded = Create(persistence: store, limits: new() { MaxResponseBytes = 4096 });
        await ExpectCode(() => Send(bounded, RegistryAction.Read, target), "too_large");

        var result = await Send(bounded, RegistryAction.Post, target,
            group ? """{"notes":{"new":{}}}""" : """{"teams":{"new":{}}}""");
        var response = result.Metadata!.RootElement;
        var collection = group ? "notes" : "teams";
        var id = group ? "noteid" : "teamid";
        await Assert.That(response.EnumerateObject().Single().Name).IsEqualTo(collection);
        await Assert.That(response.GetProperty(collection).GetProperty("new").GetProperty(id).GetString()).IsEqualTo("new");
        var stored = await Send(bounded, RegistryAction.Read, group ? "/teams/g/notes/new" : "/teams/new");
        await Assert.That(stored.Metadata!.RootElement.GetProperty(id).GetString()).IsEqualTo("new");
    }

    [Test]
    public async Task ResourceCollectionDeletionUsesOnlyTheNestedEpochAndRollsBackOnFailure()
    {
        var engine = Create();
        const string collection = "/teams/g/notes";
        await Send(engine, RegistryAction.Replace, collection + "/a", "{}");
        await Send(engine, RegistryAction.Replace, collection + "/b", "{}");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var (body, code) in new[]
        {
            ("""{"a":{"meta":{"epoch":0}},"b":{"epoch":0}}""", "misplaced_epoch"),
            ("""{"a":{"meta":{"epoch":0}},"b":{"epoch":0,"meta":{"epoch":99}}}""", "mismatched_epoch"),
            ("""{"a":{"meta":{"epoch":0}},"b":{"noteid":"other"}}""", "mismatched_id")
        })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Delete, collection, body), code);
            await Assert.That((await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }

        await Send(engine, RegistryAction.Delete, collection, """
            {"a":{"noteid":"a","epoch":[],"meta":{"epoch":0},"name":[]},"absent":{}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Read, collection + "/a"), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, collection + "/a"), "not_found");
        var survivor = await Send(engine, RegistryAction.Read, collection + "/b/versions/1");
        await Assert.That(survivor.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
    }

    [Test]
    [Arguments("/teams/g")]
    [Arguments("/teams/g/notes/n")]
    [Arguments("/teams/g/notes/n/versions/v1")]
    public async Task EpochFlagGuardsSingleEntityDeletes(string path)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        if (path != "/teams/g")
        {
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        }

        if (path.EndsWith("/versions/v1", StringComparison.Ordinal))
        {
            await Send(engine, RegistryAction.Replace, path, "{}");
        }

        await ExpectCode(() => Send(engine, RegistryAction.Delete, path, null, new KeyValuePair<string, string?>("epoch", "1")), "mismatched_epoch");
        await Send(engine, RegistryAction.Delete, path, null, new KeyValuePair<string, string?>("epoch", "0"));
        await ExpectCode(() => Send(engine, RegistryAction.Read, path), "not_found");
    }

    [Test]
    [Arguments(RegistryAction.Read, "/teams/g")]
    [Arguments(RegistryAction.Delete, "/teams")]
    [Arguments(RegistryAction.Delete, "/teams/g/notes")]
    [Arguments(RegistryAction.Delete, "/teams/g/notes/n/versions")]
    public async Task EpochFlagRejectsNonDeleteAndCollectionTargets(RegistryAction action, string path)
    {
        await ExpectCode(() => Send(Create(), action, path, null, new KeyValuePair<string, string?>("epoch", "0")), "bad_flag");
    }

    [Test]
    public Task EpochFlagRejectsNullInsteadOfDeletingWithoutAGuard() => RejectInvalidEpoch("null");

    [Test]
    public Task EpochFlagRejectsDeepArraysInsteadOfDeletingWithoutAGuard() =>
        RejectInvalidEpoch(new string('[', 70) + "0" + new string(']', 70));

    private static async Task RejectInvalidEpoch(string invalid)
    {
        var engine = Create(limits: new() { Json = new() { MaxDepth = 96 } });
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");

        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/teams/g", null, new KeyValuePair<string, string?>("epoch", invalid)), "bad_flag");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement
            .GetProperty("epoch").GetUInt64()).IsEqualTo(0UL);
        await Send(engine, RegistryAction.Delete, "/teams/g", null, new KeyValuePair<string, string?>("epoch", "0"));
    }

    [Test]
    public async Task NestedCollectionUpdatesPreserveAbsentAndEmptyMapsAndRejectInvalidEntitiesAtomically()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/a", """{"name":"original"}""");
        await Send(engine, RegistryAction.Replace, "/teams/a/notes/n", """{"name":"original child"}""");

        var patched = await Send(engine, RegistryAction.Patch, "/teams/a", """
            {"name":"patched","notes":{"n":{"description":"nested update"}},
             "notescount":999,"notesurl":"https://ignored.example/notes"}
            """);
        await Assert.That(patched.Metadata!.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(1);
        await Assert.That(patched.Metadata.RootElement.GetProperty("notesurl").GetString())
            .IsEqualTo("https://registry.example/catalog/teams/a/notes");
        var child = await Send(engine, RegistryAction.Read, "/teams/a/notes/n");
        await Assert.That(child.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("original child");
        await Assert.That(child.Metadata.RootElement.GetProperty("description").GetString()).IsEqualTo("nested update");

        await Send(engine, RegistryAction.Patch, "/teams/a", """{"name":"absent preserves"}""");
        await Send(engine, RegistryAction.Patch, "/teams/a", """{"name":"empty preserves","notes":{}}""");
        var beforeFailure = await Send(engine, RegistryAction.Read, "/teams/a");
        await Assert.That(beforeFailure.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("empty preserves");
        await Assert.That(beforeFailure.Metadata.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(1);
        var beforeEpoch = beforeFailure.Metadata.RootElement.GetProperty("epoch").GetInt32();

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/a", """
            {"name":"must roll back","notes":{"invalid":null}}
            """), "bad_request");
        var afterFailure = await Send(engine, RegistryAction.Read, "/teams/a");
        await Assert.That(afterFailure.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("empty preserves");
        await Assert.That(afterFailure.Metadata.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(1);
        await Assert.That(afterFailure.Metadata.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(beforeEpoch);

        await Send(engine, RegistryAction.Replace, "/teams/a", """{"notes":{"other":{"name":"new child"}}}""");
        var merged = (await Send(engine, RegistryAction.Read, "/teams/a/notes")).Metadata!.RootElement;
        await Assert.That(merged.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["n", "other"], StringComparer.Ordinal);
        await Assert.That(merged.GetProperty("n").GetProperty("description").GetString()).IsEqualTo("nested update");
        await Assert.That(merged.GetProperty("other").GetProperty("name").GetString()).IsEqualTo("new child");

        await Send(engine, RegistryAction.Delete, "/teams/a/notes", """{"n":{}}""");
        var afterDelete = (await Send(engine, RegistryAction.Read, "/teams/a/notes")).Metadata!.RootElement;
        await Assert.That(afterDelete.EnumerateObject().Single().Name).IsEqualTo("other");
        await Send(engine, RegistryAction.Delete, "/teams/a/notes");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/a/notes")).Metadata!.RootElement.EnumerateObject())
            .IsEmpty();
    }

    [Test]
    public async Task ChangingDefaultVersionDoesNotTouchEitherVersionAndDeletingLastRemovesResource()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1"}""");
        await AssertOnlyVersionIsDefault("v1");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"v1"}""");
        var after = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        foreach (var version in new[] { "v1", "v2" })
        {
            await Assert.That(after.GetProperty(version).GetProperty("epoch").GetRawText()).IsEqualTo(before.GetProperty(version).GetProperty("epoch").GetRawText());
            await Assert.That(after.GetProperty(version).GetProperty("modifiedat").GetString()).IsEqualTo(before.GetProperty(version).GetProperty("modifiedat").GetString());
        }

        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/v1");
        await AssertOnlyVersionIsDefault("v2");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/notes/n"), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta"), "not_found");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(0);

        async Task AssertOnlyVersionIsDefault(string versionId)
        {
            var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            var versions = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(versionId);
            await Assert.That(versions.EnumerateObject().Single().Name).IsEqualTo(versionId);
            await Assert.That(versions.GetProperty(versionId).GetProperty("isdefault").GetBoolean()).IsTrue();
        }
    }

    [Test]
    public async Task IgnoreFlagsPermitEntityImportWithoutSuppressingNestedIdentityGuards()
    {
        var engine = Create();
        var result = await Send(engine, RegistryAction.Replace, "/", """
            {"registryid":"other","xid":{"forged":true},"epoch":99,"capabilities":"ignored","modelsource":false,
             "$schema":"https://example/schema","teams":{"g":{"teamid":"g","xid":17}}}
            """, new KeyValuePair<string, string?>("ignore", "id,epoch,capabilities,modelsource"));
        await Assert.That(result.Metadata!.RootElement.GetProperty("registryid").GetString()).IsEqualTo("test");
        await Assert.That(result.Metadata.RootElement.GetProperty("xid").GetString()).IsEqualTo("/");
        await Assert.That(result.Metadata.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
        var group = await Send(engine, RegistryAction.Read, "/teams/g");
        await Assert.That(group.Metadata!.RootElement.GetProperty("xid").GetString()).IsEqualTo("/teams/g");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"teams":{"g":{"teamid":"different"}}}""",
            new KeyValuePair<string, string?>("ignore", "id")), "mismatched_id");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", "{}",
            new KeyValuePair<string, string?>("ignore", "unsupported")), "bad_ignore");
    }

    [Test]
    public async Task EpochZeroNullMissingAndHugeGuardsAreExact()
    {
        var engine = Create();
        var first = await Send(engine, RegistryAction.Patch, "/", """{"epoch":0,"name":"first"}""");
        await Assert.That(first.Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(1);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"epoch":0,"name":"stale"}"""), "mismatched_epoch");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"epoch":184467440737095516160000}"""), "mismatched_epoch");
        await Send(engine, RegistryAction.Patch, "/", """{"epoch":null}""");
        var absent = await Send(engine, RegistryAction.Patch, "/", "{}");
        await Assert.That(absent.Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(3);
        await Assert.That(absent.Metadata.RootElement.GetProperty("name").GetString()).IsEqualTo("first");
    }

    [Test]
    public async Task SiblingGroupsWithTheSameNameRemainIndependentlyAddressableById()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/first", """{"name":"shared","description":"first group"}""");
        await Send(engine, RegistryAction.Replace, "/teams/second", """{"name":"shared","description":"second group"}""");

        var siblings = (await Send(engine, RegistryAction.Read, "/teams")).Metadata!.RootElement;
        await Assert.That(siblings.GetProperty("first").GetProperty("name").GetString()).IsEqualTo("shared");
        await Assert.That(siblings.GetProperty("second").GetProperty("name").GetString()).IsEqualTo("shared");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/shared"), "not_found");

        await Send(engine, RegistryAction.Patch, "/teams/second", """{"description":"updated group"}""");
        var unchanged = (await Send(engine, RegistryAction.Read, "/teams/first")).Metadata!.RootElement;
        var changed = (await Send(engine, RegistryAction.Read, "/teams/second")).Metadata!.RootElement;
        await Assert.That(unchanged.GetProperty("description").GetString()).IsEqualTo("first group");
        await Assert.That(changed.GetProperty("description").GetString()).IsEqualTo("updated group");
    }

    [Test]
    public async Task EmptyUpdatesAdvanceEpochForEveryEntityPlane()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1"}""");

        foreach (var path in new[]
        {
            "/",
            "/teams/g",
            "/teams/g/notes/n/meta",
            "/teams/g/notes/n/versions/v1"
        })
        {
            var before = await EpochAt(path);
            await Send(engine, RegistryAction.Patch, path, "{}");
            await Assert.That(await EpochAt(path)).IsGreaterThan(before);
        }

        async Task<int> EpochAt(string path) =>
            (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty("epoch").GetInt32();
    }

    [Test]
    public async Task EpochCreationIgnoresSubmittedValuesAndCollectionChangesTouchOnlyTheirOwner()
    {
        var engine = Create();
        async Task<int> EpochAt(string path) =>
            (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty("epoch").GetInt32();

        var rootBefore = await EpochAt("/");
        var groupCreated = await Send(engine, RegistryAction.Replace, "/teams/g", """{"epoch":{"invalid":true}}""");
        await Assert.That(groupCreated.Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        var rootAfterGroup = await EpochAt("/");
        await Assert.That(rootAfterGroup).IsGreaterThan(rootBefore);

        var groupBeforeResource = await EpochAt("/teams/g");
        var resourceCreated = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"epoch":-1,"name":"first"}""");
        await Assert.That(resourceCreated.Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        var groupAfterResource = await EpochAt("/teams/g");
        await Assert.That(groupAfterResource).IsGreaterThan(groupBeforeResource);
        await Assert.That(await EpochAt("/")).IsEqualTo(rootAfterGroup);

        var resourceEpochBeforeVersion = await EpochAt("/teams/g/notes/n/meta");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2","name":"second","epoch":99}""");
        await Assert.That(await EpochAt("/teams/g/notes/n/versions/v2")).IsEqualTo(0);
        var resourceEpochAfterVersion = await EpochAt("/teams/g/notes/n/meta");
        await Assert.That(resourceEpochAfterVersion).IsGreaterThan(resourceEpochBeforeVersion);
        await Assert.That(await EpochAt("/teams/g")).IsEqualTo(groupAfterResource);

        var versionBeforeUpdate = await EpochAt("/teams/g/notes/n/versions/v2");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/v2", """{"name":"updated"}""");
        await Assert.That(await EpochAt("/teams/g/notes/n/versions/v2")).IsGreaterThan(versionBeforeUpdate);
        await Assert.That(await EpochAt("/teams/g/notes/n/meta")).IsEqualTo(resourceEpochAfterVersion);
        await Assert.That(await EpochAt("/teams/g")).IsEqualTo(groupAfterResource);

        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/1");
        var resourceEpochAfterVersionRemoval = await EpochAt("/teams/g/notes/n/meta");
        await Assert.That(resourceEpochAfterVersionRemoval).IsGreaterThan(resourceEpochAfterVersion);
        await Assert.That(await EpochAt("/teams/g")).IsEqualTo(groupAfterResource);

        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n");
        var groupAfterResourceRemoval = await EpochAt("/teams/g");
        await Assert.That(groupAfterResourceRemoval).IsGreaterThan(groupAfterResource);
        await Assert.That(await EpochAt("/")).IsEqualTo(rootAfterGroup);

        await Send(engine, RegistryAction.Delete, "/teams/g");
        await Assert.That(await EpochAt("/")).IsGreaterThan(rootAfterGroup);
    }

    [Test]
    [Arguments("-1")]
    [Arguments("1.5")]
    [Arguments("\"1\"")]
    [Arguments("true")]
    [Arguments("{}")]
    [Arguments("[]")]
    public async Task EpochGuardsRejectValuesOutsideUnsignedIntegerRange(string value)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g", "{\"epoch\":" + value + "}"), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement
            .GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task IdenticalWritesTouchOnlyTheEntity()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"same"}""");
        var root = await Send(engine, RegistryAction.Read, "/");
        var group = await Send(engine, RegistryAction.Read, "/teams/g");
        var before = await Send(engine, RegistryAction.Read, "/teams/g/notes/n");
        var after = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"same"}""");
        await Assert.That(after.Metadata!.RootElement.GetProperty("epoch").GetInt32())
            .IsEqualTo(before.Metadata!.RootElement.GetProperty("epoch").GetInt32() + 1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("epoch").GetRawText())
            .IsEqualTo(root.Metadata!.RootElement.GetProperty("epoch").GetRawText());
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("epoch").GetRawText())
            .IsEqualTo(group.Metadata!.RootElement.GetProperty("epoch").GetRawText());
    }

    [Test]
    public async Task PatchNullDeletesWhileMissingPreservesAndReadonlyInputIsIgnored()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g", """{"name":"name","description":"keep"}""");
        var result = await Send(engine, RegistryAction.Patch, "/teams/g", """
            {"name":null,"self":{"invalid":"ignored"},"notesurl":"ignored","notescount":"ignored"}
            """);
        await Assert.That(result.Metadata!.RootElement.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("description").GetString()).IsEqualTo("keep");
        await Assert.That(result.Metadata.RootElement.GetProperty("notesurl").GetString())
            .IsEqualTo("https://registry.example/catalog/teams/g/notes");
        await Assert.That(result.Metadata.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task EncodedIdsShareIdentityAndSiblingIdsAreCaseInsensitiveUnique()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/%41", """{"name":"same entity"}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/A")).Metadata!.RootElement.GetProperty("name").GetString())
            .IsEqualTo("same entity");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/a", "{}"), "mismatched_id");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/a"), "not_found");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task NestedVersionsOverrideResourceAttributes()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1","name":"first"}""");
        var result = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """
            {"name":123,"epoch":999,"versions":{"v1":{"name":"nested wins"}}}
            """);
        await Assert.That(result.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("nested wins");
        await Assert.That(result.Metadata.RootElement.GetProperty("versionid").GetString()).IsEqualTo("v1");
    }

    [Test]
    public async Task SameResourceIdInDifferentGroupsKeepsSeparateDocumentsAndVersionHistory()
    {
        var engine = Create();
        const string first = "/teams/first/files/data";
        const string second = "/teams/second/files/data";
        await Send(engine, RegistryAction.Replace, first + "/versions/v1$details", """{"filebase64":"/w=="}""");
        await Send(engine, RegistryAction.Replace, second + "/versions/v1$details", """{"filebase64":"AAE="}""");
        await Send(engine, RegistryAction.Replace, first + "/versions/v2$details", """{"filebase64":"gA=="}""");

        var firstVersions = (await Send(engine, RegistryAction.Read, first + "/versions")).Metadata!.RootElement;
        var secondVersions = (await Send(engine, RegistryAction.Read, second + "/versions")).Metadata!.RootElement;
        await Assert.That(firstVersions.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["v1", "v2"], StringComparer.Ordinal);
        await Assert.That(secondVersions.EnumerateObject().Single().Name).IsEqualTo("v1");
        using var firstContent = (await Send(engine, RegistryAction.Read, first + "/versions/v1")).Document!.OpenRead();
        using var secondContent = (await Send(engine, RegistryAction.Read, second + "/versions/v1")).Document!.OpenRead();
        await Assert.That(firstContent.ReadByte()).IsEqualTo(255);
        await Assert.That(firstContent.ReadByte()).IsEqualTo(-1);
        await Assert.That(secondContent.ReadByte()).IsEqualTo(0);
        await Assert.That(secondContent.ReadByte()).IsEqualTo(1);
        await Assert.That(secondContent.ReadByte()).IsEqualTo(-1);
    }

    [Test]
    public async Task ImplicitParentsDefaultVersionAndRetentionAreAtomic()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v1$details", """{"filebase64":"AAE="}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v2$details", """{"filebase64":"/w=="}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v3$details", """{"filebase64":""}""");
        var meta = await Send(engine, RegistryAction.Read, "/teams/g/files/f/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo("v3");
        var versions = await Send(engine, RegistryAction.Read, "/teams/g/files/f/versions");
        await Assert.That(versions.Metadata!.RootElement.EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["v2", "v3"], StringComparer.Ordinal);
        await Assert.That(versions.Metadata.RootElement.GetProperty("v2").GetProperty("ancestorid").GetString()).IsEqualTo("v2");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("filescount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task ImplicitParentWithUnsatisfiedRequiredAttributeFailsAtThatParentAndRollsBack()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{"tenant":{"type":"string","required":true}},
              "resources":{"notes":{"singular":"note","hasdocument":false}}}}}
            """;
        var engine = Create(model);

        var failure = await Assert.That(async () =>
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1"}"""))
            .Throws<RegistryException>();

        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("required_attribute_missing");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/teams/g");
        var arguments = failure.Data["xregistry.args"] as IReadOnlyDictionary<string, string>;
        await Assert.That(arguments).IsNotNull();
        await Assert.That(arguments!["list"]).IsEqualTo("tenant");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g"), "not_found");
    }

    [Test]
    public async Task DefaultSatisfiesRequiredAttributeForImplicitParentCreation()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","attributes":{"tenant":{"type":"string","required":true,"default":"default-tenant"}},
              "resources":{"notes":{"singular":"note","hasdocument":false}}}}}
            """;
        var engine = Create(model);

        var created = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1"}""");

        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        var group = await Send(engine, RegistryAction.Read, "/teams/g");
        await Assert.That(group.Metadata!.RootElement.GetProperty("tenant").GetString()).IsEqualTo("default-tenant");
        await Assert.That(group.Metadata.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task StickyDefaultAndDeletingItsVersionSelectNewest()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"v1"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v3"}""");
        var sticky = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta");
        await Assert.That(sticky.Metadata!.RootElement.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        await Assert.That(sticky.Metadata.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        var before = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/v2");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/v1");
        var meta = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        await Assert.That(meta.Metadata.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo("v3");
        var after = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/v2");
        await Assert.That(after.Metadata!.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo("v2");
        await Assert.That(RegistryNumber.Parse(after.Metadata.RootElement.GetProperty("epoch").GetRawText()).ToBigInteger())
            .IsGreaterThan(RegistryNumber.Parse(before.Metadata!.RootElement.GetProperty("epoch").GetRawText()).ToBigInteger());
    }

    [Test]
    public async Task AuthorizationCoversImplicitParentsAndEveryNestedEntityBeforeDocumentConsumption()
    {
        var engine = Create(policy: new DenyGroupPolicy());
        using var document = new MemoryStream([1, 2, 3]);
        await ExpectCode(() => engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/blocked/files/f"))
        {
            Document = document
        }, Writer()), "forbidden");
        await Assert.That(document.Position).IsEqualTo(0L);
        var root = await Send(engine, RegistryAction.Read, "/");
        await Assert.That(root.Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task ResponsePreparationFailureDoesNotCommit()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        using var before = await store.ReadSnapshotAsync();
        string? candidateId = null;
        await ExpectCode(() => engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
        {
            Metadata = RegistryJson.Parse("""{"notes":{"n":{"name":"nested"}}}""")
        }, new RegistryOperationContext(Writer().Caller)
        {
            PrepareResponseAsync = (response, _) =>
            {
                candidateId = response.CorrelationId;
                throw new RegistryException(new("header_error", "", "Rejected pre-publication."));
            }
        }), "header_error");
        await Assert.That(candidateId).IsNotNull();
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(after.Find("/teams/g/notes/n")).IsNull();
        await Assert.That(after.Find("$events/" + candidateId)).IsNull();
        await Assert.That(after.Find("$correlations/" + candidateId)).IsNull();
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    internal static async Task ExpectCode(Func<ValueTask<RegistryResult>> action, string expected)
    {
        RegistryException? failure = null;
        try
        {
            await action();
        }
        catch (RegistryException exception)
        {
            failure = exception;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo(expected);
    }

    private sealed class DenyGroupPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(path.Kind != RegistryPathKind.Group || path.GroupId?.Value != "blocked");
    }
}
