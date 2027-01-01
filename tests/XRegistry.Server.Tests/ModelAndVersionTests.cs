// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class ModelAndVersionTests
{
    [Test]
    public async Task InitialBatchSelectsANonNewestDefaultAndRollsBackInvalidPrunedCandidates()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note",
              "hasdocument":false,"versionmode":"semver","singleversionroot":true,"maxversions":2,
              "attributes":{"rank":{"type":"integer","required":true}}}}}}}
            """;
        const string resource = "/teams/g/notes/n";
        const string batch = """
            {"versions":{"3.0.0":{"rank":3},"1.0.0":{"rank":1},"2.0.0":{"rank":2}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        var selection = new KeyValuePair<string, string?>("setdefaultversionid", "2.0.0");
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, resource,
            batch.Replace("\"rank\":1", "\"rank\":\"wrong\"", StringComparison.Ordinal), selection), "invalid_attribute");
        using var rejected = await store.ReadSnapshotAsync();
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        await Assert.That(await engine.ReadEventBatchesAsync(Writer())).IsEmpty();

        await Send(engine, RegistryAction.Replace, resource, batch, selection);
        var reopened = Create(model, persistence: store);
        var selected = (await Send(reopened, RegistryAction.Read, resource)).Metadata!.RootElement;
        await Assert.That(selected.GetProperty("rank").GetInt32()).IsEqualTo(2);
        var meta = (await Send(reopened, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("2.0.0");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        var versions = (await Send(reopened, RegistryAction.Read, resource + "/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(versions.GetProperty("2.0.0").GetProperty("ancestorid").GetString()).IsEqualTo("2.0.0");
        await Assert.That(versions.GetProperty("3.0.0").GetProperty("ancestorid").GetString()).IsEqualTo("2.0.0");
        await Assert.That(versions.GetProperty("3.0.0").GetProperty("isdefault").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BackdatedSingleVersionWritesMayPruneTheirOwnResponse(bool post)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"createdat","maxversions":1,"singleversionroot":true
            }}}}}
            """;
        const string resource = "/teams/g/notes/n";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, store);
        await Send(engine, RegistryAction.Replace, resource + "/versions/foo", """{"createdat":"2026-12-12T00:00:00Z"}""");
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, post ? RegistryAction.Post : RegistryAction.Replace,
            post ? resource : resource + "/versions/bar", """{"versionid":"bar","createdat":"2000-01-01T00:00:00Z"}""",
            new KeyValuePair<string, string?>("filter", "name!x")), "bad_filter");
        using var rejected = await store.ReadSnapshotAsync();
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        var result = await Send(engine, post ? RegistryAction.Post : RegistryAction.Replace,
            post ? resource : resource + "/versions/bar", """{"versionid":"bar","createdat":"2000-01-01T00:00:00Z"}""");
        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.NoContent);
        await Assert.That(result.ContentLocation).IsNull();
        await Assert.That(result.Location).IsNull();

        engine = Create(model, store);
        await ExpectCode(() => Send(engine, RegistryAction.Read, resource + "/versions/bar"), "not_found");
        var retained = (await Send(engine, RegistryAction.Read, resource + "/versions")).Metadata!.RootElement.EnumerateObject().Single();
        await Assert.That(retained.Name).IsEqualTo("foo");
        await Assert.That(retained.Value.GetProperty("ancestorid").GetString()).IsEqualTo("foo");
        await Assert.That(retained.Value.GetProperty("isdefault").GetBoolean()).IsTrue();
        var meta = (await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("foo");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments("1.0.0", "2.0.0")]
    [Arguments("3.0.0", "3.0.0")]
    public async Task SingleVersionRetentionKeepsTheNewestSemanticVersion(string incoming, string survivor)
    {
        const string resource = "/teams/g/notes/n";
        var options = new RegistryEngineOptions
        {
            RegistryId = "retention",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"notes":{
                  "singular":"note","hasdocument":false,"versionmode":"semver","maxversions":1,"singleversionroot":true
                }}}}}
                """))
        };
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, resource + "/versions/2.0.0", """{"name":"existing"}""");
        await Send(engine, RegistryAction.Patch, resource,
            $$"""{"versions":{"{{incoming}}":{"name":"incoming"} } }""");

        foreach (var reader in new[] { engine, new RegistryEngine(options, store, new PermitPolicy()) })
        {
            var retained = (await Send(reader, RegistryAction.Read, resource + "/versions")).Metadata!.RootElement
                .EnumerateObject().Single();
            await Assert.That(retained.Name).IsEqualTo(survivor);
            await Assert.That(retained.Value.GetProperty("name").GetString())
                .IsEqualTo(survivor == incoming ? "incoming" : "existing");
            await Assert.That(retained.Value.GetProperty("ancestorid").GetString()).IsEqualTo(survivor);
            await Assert.That(retained.Value.GetProperty("isdefault").GetBoolean()).IsTrue();
            var meta = (await Send(reader, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(survivor);
        }
    }

    [Test]
    [Arguments("manual", -1)]
    [Arguments("manual", 0)]
    [Arguments("manual", 1)]
    [Arguments("manual", 2)]
    [Arguments("createdat", -1)]
    [Arguments("createdat", 0)]
    [Arguments("createdat", 1)]
    [Arguments("createdat", 2)]
    [Arguments("modifiedat", -1)]
    [Arguments("modifiedat", 0)]
    [Arguments("modifiedat", 1)]
    [Arguments("modifiedat", 2)]
    [Arguments("semver", -1)]
    [Arguments("semver", 0)]
    [Arguments("semver", 1)]
    [Arguments("semver", 2)]
    public async Task RetentionBoundariesPreserveExactNewestChainAcrossVersionModes(string mode, int limit)
    {
        var singleRoot = mode == "manual" ? "" : ",\"singleversionroot\":true";
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"MODE" ROOT LIMIT
            }}}}}
            """.Replace("LIMIT", limit < 0 ? "" : ",\"maxversions\":" +
                    limit.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("ROOT", singleRoot, StringComparison.Ordinal)
                .Replace("MODE", mode, StringComparison.Ordinal);
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse(model)).Groups["teams"].Resources["notes"].MaxVersions)
            .IsEqualTo(new System.Numerics.BigInteger(Math.Max(0, limit)));
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "retention",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = new OrderingClock(),
            Model = RegistryModel.Compile(RegistryJson.Parse(model))
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        for (var published = 1; published <= 3; published++)
        {
            var id = published + ".0.0";
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + id,
                "{\"name\":\"" + id + "\",\"createdat\":\"2040-01-0" + published +
                "T00:00:00Z\",\"modifiedat\":\"2040-01-0" + published + "T00:00:00Z\"}");
            var first = limit <= 0 ? 1 : Math.Max(1, published - limit + 1);
            var exported = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
            foreach (var current in new[] { engine, new RegistryEngine(options, store, new PermitPolicy()) })
            {
                var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
                await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(published - first + 1);
                for (var index = 1; index <= published; index++)
                {
                    var retainedId = index + ".0.0";
                    await Assert.That(versions.TryGetProperty(retainedId, out var version)).IsEqualTo(index >= first);
                    if (index >= first)
                    {
                        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo(retainedId);
                        await Assert.That(version.GetProperty("ancestorid").GetString()).IsEqualTo(Math.Max(first, index - 1) + ".0.0");
                        await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsEqualTo(index == published);
                    }
                }
                var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
                await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(id);
                await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
                await Assert.That((await Send(current, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(exported);
                await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(published);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualSingleRootDefaultsAllowIndependentRootsAndRejectInvalidModelTightening(bool explicitFalse)
    {
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0 ROOT
            }}}}}
            """.Replace("ROOT", explicitFalse ? ",\"singleversionroot\":false" : "", StringComparison.Ordinal);
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse(model)).Groups["teams"].Resources["notes"].SingleVersionRoot)
            .IsFalse();
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions",
            """{"A":{"ancestorid":"A"},"B":{"ancestorid":"B"}}""");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var source = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var tightened = explicitFalse
            ? model.Replace("\"singleversionroot\":false", "\"singleversionroot\":true", StringComparison.Ordinal)
            : model.Replace("\"maxversions\":0", "\"maxversions\":0,\"singleversionroot\":true", StringComparison.Ordinal);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", tightened), "multiple_roots");
        var restarted = Create(model, persistence: store);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo(source);
        await Assert.That((await restarted.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var versions = (await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Assert.That(versions.GetProperty("A").GetProperty("ancestorid").GetString()).IsEqualTo("A");
        await Assert.That(versions.GetProperty("B").GetProperty("ancestorid").GetString()).IsEqualTo("B");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/B", """{"ancestorid":"A"}""");
        await Send(engine, RegistryAction.Replace, "/modelsource", tightened);
        var compiled = (await Send(Create(model, persistence: store), RegistryAction.Read, "/model")).Metadata!.RootElement;
        await Assert.That(compiled.GetProperty("groups").GetProperty("teams").GetProperty("resources")
            .GetProperty("notes").GetProperty("singleversionroot").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task SingleRootPolicyRejectsCreationUpdateAndDeletionRepairWithoutPartialState()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"singleversionroot":true
            }}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions",
            """{"Root":{"ancestorid":"Root"},"A":{"ancestorid":"Root"},"B":{"ancestorid":"Root"}}""");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var (action, path, body) in new[]
        {
            (RegistryAction.Replace, "/teams/g/notes/n/versions/New", """{"ancestorid":"New"}"""),
            (RegistryAction.Patch, "/teams/g/notes/n/versions/A", """{"ancestorid":"A"}"""),
            (RegistryAction.Patch, "/teams/g/notes/n/versions", """{"A":{"name":"candidate"},"New":{"ancestorid":"New"}}"""),
            (RegistryAction.Delete, "/teams/g/notes/n/versions/Root", (string?)null)
        })
        {
            using var snapshot = await store.ReadSnapshotAsync();
            await ExpectCode(() => Send(engine, action, path, body), "multiple_roots");
            using var after = await store.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
            await Assert.That((await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await Send(Create(model, persistence: store), RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/A");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/Root");
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(1);
            await Assert.That(versions.GetProperty("B").GetProperty("ancestorid").GetString()).IsEqualTo("B");
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 2);
        }
    }

    [Test]
    public async Task ModifiedAtAncestryUsesTimestampTiesAndPersistsRepairedOrdering()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"modifiedat","singleversionroot":true
            }}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "ordering",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = new OrderingClock(),
            Model = RegistryModel.Compile(RegistryJson.Parse(model))
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"Z":{"createdat":"2000-01-01T00:00:00Z","modifiedat":"2040-01-01T00:00:00Z"},
             "b":{"createdat":"2010-01-01T00:00:00Z","modifiedat":"2040-01-01T00:00:00.0000Z"},
             "A":{"createdat":"2020-01-01T00:00:00Z","modifiedat":"2040-01-01T00:00:00Z"}}
            """);
        await AssertChainAsync(["A", "b", "Z"]);
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"Z":{"modifiedat":"2030-01-01T00:00:00Z"},"Bad":{"modifiedat":"invalid"}}
            """), "invalid_attribute");
        await Assert.That((await Send(new RegistryEngine(options, store, new PermitPolicy()), RegistryAction.Read, "/export"))
            .Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/Z",
            """{"modifiedat":"2030-01-01T00:00:00Z"}""");
        await AssertChainAsync(["Z", "A", "b"]);
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/A");
        await AssertChainAsync(["Z", "b"]);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/New",
            """{"createdat":"1990-01-01T00:00:00Z","modifiedat":"2050-01-01T00:00:00Z"}""");
        await AssertChainAsync(["Z", "b", "New"]);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"Z"}""");
        await Send(engine, RegistryAction.Replace, "/modelsource",
            model.Replace("\"maxversions\":0", "\"maxversions\":2", StringComparison.Ordinal));
        await AssertChainAsync(["Z", "New"], "Z");
        var repaired = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/New")).Metadata!.RootElement;
        await Assert.That(repaired.GetProperty("modifiedat").GetString()).IsEqualTo("2040-01-01T00:00:00.0000000Z");
        await Assert.That(repaired.GetProperty("createdat").GetString()).IsEqualTo("1990-01-01T00:00:00Z");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 5);

        async Task AssertChainAsync(string[] ids, string? selected = null)
        {
            var exported = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
            foreach (var current in new[] { engine, new RegistryEngine(options, store, new PermitPolicy()) })
            {
                var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
                await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(ids.Length);
                for (var index = 0; index < ids.Length; index++)
                {
                    var version = versions.GetProperty(ids[index]);
                    await Assert.That(version.GetProperty("ancestorid").GetString()).IsEqualTo(ids[Math.Max(0, index - 1)]);
                    await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsEqualTo(ids[index] == (selected ?? ids[^1]));
                }
                var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
                await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(selected ?? ids[^1]);
                await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(selected is not null);
                await Assert.That((await Send(current, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(exported);
            }
        }
    }

    [Test]
    public async Task CreatedAtAncestryReordersTiesUpdatesDeletionAndRetentionAtomically()
    {
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"createdat","singleversionroot":true
            }}}}}
            """;
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse(model)).Groups["teams"].Resources["notes"].SingleVersionRoot)
            .IsTrue();
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"Z":{"ancestorid":"request","createdat":"2040-01-03T00:00:00Z"},
             "b":{"ancestorid":"request","createdat":"2040-01-02T00:00:00Z"},
             "A":{"ancestorid":"request","createdat":"2040-01-02T00:00:00.0000Z"}}
            """);
        await AssertChainAsync(engine, ["A", "b", "Z"]);
        await AssertChainAsync(Create(model, persistence: store), ["A", "b", "Z"]);
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"Z":{"createdat":"2040-01-01T00:00:00Z"},"Bad":{"createdat":"not-a-timestamp"}}
            """), "invalid_attribute");
        await Assert.That((await Send(Create(model, persistence: store), RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/Z",
            """{"createdat":"2040-01-01T00:00:00Z"}""");
        await AssertChainAsync(engine, ["Z", "A", "b"]);
        await AssertChainAsync(Create(model, persistence: store), ["Z", "A", "b"]);
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/A");
        await AssertChainAsync(engine, ["Z", "b"]);
        await AssertChainAsync(Create(model, persistence: store), ["Z", "b"]);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/New",
            """{"createdat":"2040-01-04T00:00:00Z"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"Z"}""");
        await Send(engine, RegistryAction.Replace, "/modelsource",
            model.Replace("\"maxversions\":0", "\"maxversions\":2", StringComparison.Ordinal));
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            await AssertChainAsync(current, ["Z", "New"], "Z");
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 5);
        }

        static async Task AssertChainAsync(RegistryEngine current, string[] ids, string? selected = null)
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(ids.Length);
            for (var index = 0; index < ids.Length; index++)
            {
                var version = versions.GetProperty(ids[index]);
                await Assert.That(version.GetProperty("ancestorid").GetString()).IsEqualTo(ids[Math.Max(0, index - 1)]);
                await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsEqualTo(ids[index] == (selected ?? ids[^1]));
            }
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(selected ?? ids[^1]);
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(selected is not null);
        }
    }

    [Test]
    public async Task SemverAncestryUsesPrecedenceThroughBatchDeletionRetentionAndRestart()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"semver","singleversionroot":true
            }}}}}
            """;
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse(model)).Groups["teams"].Resources["notes"].SingleVersionRoot)
            .IsTrue();
        string[] ordered =
        [
            "1.0.0-1", "1.0.0-2", "1.0.0-10", "1.0.0-A", "1.0.0-alpha", "1.0.0-alpha.1",
            "1.0.0-beta.2", "1.0.0-beta.11", "1.0.0-rc.1", "1.0.0",
            "1.0.1", "1.1.0", "2.0.0", "10.0.0", "999999999999999999999999999999.0.0"
        ];
        var batch = "{" + string.Join(",", ordered.AsEnumerable().Reverse().Select(id =>
            "\"" + id + "\":{\"ancestorid\":\"request\",\"createdat\":\"2000-01-01T00:00:00Z\"}")) + "}";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", batch);
        await AssertChainAsync(engine, ordered);
        await AssertChainAsync(Create(model, persistence: store), ordered);
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var id in new[] { "01.0.0", "1.00.0", "1.0", "1.0.0-01", "1.0.0-alpha..1" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + id, "{}"),
                "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await Assert.That((await Send(Create(model, persistence: store), RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/1.0.0-beta.2");
        var remaining = ordered.Where(id => id != "1.0.0-beta.2").ToArray();
        await AssertChainAsync(engine, remaining);
        await AssertChainAsync(Create(model, persistence: store), remaining);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", "{\"defaultversionid\":\"" + ordered[0] + "\"}");
        await Send(engine, RegistryAction.Replace, "/modelsource",
            model.Replace("\"maxversions\":0", "\"maxversions\":3", StringComparison.Ordinal));
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var retained = new[] { ordered[0], ordered[^2], ordered[^1] };
            await AssertChainAsync(current, retained, ordered[0]);
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 3);
        }

        static async Task AssertChainAsync(RegistryEngine current, string[] ids, string? selected = null)
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(ids.Length);
            for (var index = 0; index < ids.Length; index++)
            {
                var version = versions.GetProperty(ids[index]);
                await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo(ids[index]);
                await Assert.That(version.GetProperty("ancestorid").GetString()).IsEqualTo(ids[Math.Max(0, index - 1)]);
                await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsEqualTo(ids[index] == (selected ?? ids[^1]));
            }
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(selected ?? ids[^1]);
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(selected is not null);
        }
    }

    [Test]
    [Arguments("manual", "MANUAL")]
    [Arguments("manual", "MaNuAl")]
    [Arguments("createdat", "CREATEDAT")]
    [Arguments("createdat", "CrEaTeDaT")]
    [Arguments("modifiedat", "MODIFIEDAT")]
    [Arguments("modifiedat", "MoDiFiEdAt")]
    [Arguments("semver", "SEMVER")]
    [Arguments("semver", "SeMvEr")]
    public async Task VersionModeCaseVariantsPreservePublicationRetentionAndRestart(string mode, string authoredMode)
    {
        var singleRoot = mode == "manual" ? "" : ",\"singleversionroot\":true";
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":2,"versionmode":"MODE" ROOT
            }}}}}
            """.Replace("ROOT", singleRoot, StringComparison.Ordinal)
                .Replace("MODE", authoredMode, StringComparison.Ordinal);
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse(model)).Groups["teams"].Resources["notes"].VersionMode)
            .IsEqualTo(mode);
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/1.0.0",
            """{"createdat":"2000-01-01T00:00:00Z","modifiedat":"2000-01-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/2.0.0",
            """{"createdat":"2010-01-01T00:00:00Z","modifiedat":"2010-01-01T00:00:00Z"}""");
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("2.0.0");
        var second = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/2.0.0")).Metadata!.RootElement;
        await Assert.That(second.GetProperty("ancestorid").GetString()).IsEqualTo("1.0.0");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"1.0.0"}""");
        var selected = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/1.0.0")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/3.0.0",
            """{"createdat":"2020-01-01T00:00:00Z","modifiedat":"2020-01-01T00:00:00Z"}""");
        var exported = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
            await Assert.That(versions.TryGetProperty("2.0.0", out _)).IsFalse();
            await Assert.That(versions.GetProperty("1.0.0").GetRawText()).IsEqualTo(selected);
            await Assert.That(versions.GetProperty("3.0.0").GetProperty("ancestorid").GetString())
                .IsEqualTo(mode == "manual" ? "3.0.0" : "1.0.0");
            var retainedMeta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(retainedMeta.GetProperty("defaultversionid").GetString()).IsEqualTo("1.0.0");
            await Assert.That(retainedMeta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
            await Assert.That((await Send(current, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(exported);
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ManualImplicitBatchSortsIdsAndInitializesSelfRoot(bool replacement)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"manual"
            }}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        const string batch = """
            {"Z":{"createdat":"2040-01-01T00:00:00Z"},
             "b":{"createdat":"2040-01-01T00:00:00Z"},
             "a":{"createdat":"2040-01-01T00:00:00Z"}}
            """;
        await Send(engine, replacement ? RegistryAction.Replace : RegistryAction.Patch,
            replacement ? "/teams/g/notes/n" : "/teams/g/notes/n/versions",
            replacement ? "{\"versions\":" + batch + "}" : batch);
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
            await Assert.That(versions.GetProperty("a").GetProperty("ancestorid").GetString()).IsEqualTo("a");
            await Assert.That(versions.GetProperty("b").GetProperty("ancestorid").GetString()).IsEqualTo("a");
            await Assert.That(versions.GetProperty("Z").GetProperty("ancestorid").GetString()).IsEqualTo("b");
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("Z");
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task ManualImplicitBatchReevaluatesNewestAfterBackdatedLeafAndRerootsDeletedParent()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"manual"
            }}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"Root":{"ancestorid":"Root","createdat":"2000-01-01T00:00:00Z"},
             "P":{"ancestorid":"Root","createdat":"2020-01-01T00:00:00Z"},
             "Z":{"ancestorid":"Root","createdat":"2030-01-01T00:00:00Z"}}
            """);
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"a":{"createdat":"2040-01-01T00:00:00Z"},
             "B":{"createdat":"2010-01-01T00:00:00Z"},
             "c":{"ancestorid":"Missing","createdat":"2050-01-01T00:00:00Z"}}
            """), "unknown_id");
        await Assert.That((await Send(Create(model, persistence: store), RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"d":{"ancestorid":"d","createdat":"2060-01-01T00:00:00Z"},
             "c":{"createdat":"2050-01-01T00:00:00Z"},
             "B":{"createdat":"2010-01-01T00:00:00Z"},
             "a":{"createdat":"2040-01-01T00:00:00Z"}}
            """);
        await AssertAncestryAsync(engine, false);
        await AssertAncestryAsync(Create(model, persistence: store), false);
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/a");
        await AssertAncestryAsync(engine, true);
        await AssertAncestryAsync(Create(model, persistence: store), true);

        async Task AssertAncestryAsync(RegistryEngine current, bool deleted)
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(deleted ? 6 : 7);
            await Assert.That(versions.TryGetProperty("a", out _)).IsEqualTo(!deleted);
            if (!deleted)
            {
                await Assert.That(versions.GetProperty("a").GetProperty("ancestorid").GetString()).IsEqualTo("Z");
            }
            await Assert.That(versions.GetProperty("B").GetProperty("ancestorid").GetString()).IsEqualTo(deleted ? "B" : "a");
            await Assert.That(versions.GetProperty("c").GetProperty("ancestorid").GetString()).IsEqualTo("P");
            await Assert.That(versions.GetProperty("d").GetProperty("ancestorid").GetString()).IsEqualTo("d");
            await Assert.That(versions.GetProperty("P").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
            await Assert.That(versions.GetProperty("Z").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("d");
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + (deleted ? 2 : 1));
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ManualRetentionUsesRootTimestampsThenCaseInsensitiveIds(bool defaultIsOldest, bool tied)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":3,"versionmode":"manual"
            }}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Default",
            "{\"ancestorid\":\"Default\",\"createdat\":\"2040-01-" + (defaultIsOldest ? "01" : "04") + "T00:00:00Z\"}");
        foreach (var id in new[] { "Z", "b" })
        {
            var ancestor = defaultIsOldest ? "Default" : id;
            var day = id == "Z" || tied ? "02" : "03";
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + id,
                "{\"ancestorid\":\"" + ancestor + "\",\"createdat\":\"2040-01-" + day + "T00:00:00Z\"}");
        }
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"Default"}""");
        var defaults = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/Default")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/New",
            """{"ancestorid":"Default","createdat":"2040-01-05T00:00:00Z"}""");
        var removed = tied ? "b" : "Z";
        var retained = tied ? "Z" : "b";
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
            await Assert.That(versions.TryGetProperty(removed, out _)).IsFalse();
            await Assert.That(versions.GetProperty(retained).GetProperty("ancestorid").GetString())
                .IsEqualTo(defaultIsOldest ? "Default" : retained);
            await Assert.That(versions.GetProperty("New").GetProperty("ancestorid").GetString()).IsEqualTo("Default");
            await Assert.That(versions.GetProperty("Default").GetRawText()).IsEqualTo(defaults);
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("Default");
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 1);
        }
    }

    [Test]
    [Arguments("manual")]
    [Arguments("createdat")]
    [Arguments("modifiedat")]
    [Arguments("semver")]
    public async Task RetentionSkipsStickyDefaultUsingEachVersionModeOrdering(string mode)
    {
        var singleRoot = mode == "manual" ? "" : ",\"singleversionroot\":true";
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":3,"versionmode":"MODE" ROOT
            }}}}}
            """.Replace("MODE", mode, StringComparison.Ordinal)
                .Replace("ROOT", singleRoot, StringComparison.Ordinal);
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "retention",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = new OrderingClock(),
            Model = RegistryModel.Compile(RegistryJson.Parse(model))
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        string VersionId(int number) => mode == "semver" ? number + ".0.0" : number.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        string Version() => mode == "manual"
            ? "{\"ancestorid\":\"1\",\"createdat\":\"2040-01-01T00:00:00Z\"}"
            : "{\"createdat\":\"2040-01-01T00:00:00Z\",\"modifiedat\":\"2040-01-01T00:00:00Z\"}";

        for (var number = 1; number <= 3; number++)
        {
            var id = VersionId(number);
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + Uri.EscapeDataString(id), Version());
        }

        var defaultId = VersionId(1);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", "{\"defaultversionid\":\"" + defaultId + "\"}");
        var newestId = VersionId(4);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + Uri.EscapeDataString(newestId), Version());

        foreach (var current in new[] { engine, new RegistryEngine(options, store, new PermitPolicy()) })
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
            await Assert.That(versions.TryGetProperty(VersionId(2), out _)).IsFalse();
            await Assert.That(versions.GetProperty(defaultId).GetProperty("ancestorid").GetString()).IsEqualTo(defaultId);
            var expectedAncestor = mode == "manual" ? defaultId : VersionId(3);
            await Assert.That(versions.GetProperty(VersionId(3)).GetProperty("ancestorid").GetString()).IsEqualTo(defaultId);
            await Assert.That(versions.GetProperty(newestId).GetProperty("ancestorid").GetString()).IsEqualTo(expectedAncestor);
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(defaultId);
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        }
    }

    [Test]
    [Arguments("", true)]
    [Arguments("manual", false)]
    [Arguments("MaNuAl", true)]
    public async Task ManualNewestUsesOnlyLeavesThenTimestampAndCaseInsensitiveId(string mode, bool tied)
    {
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0 MODE
            }}}}}
            """.Replace("MODE", mode.Length == 0 ? "" : ",\"versionmode\":\"" + mode + "\"", StringComparison.Ordinal);
        await Assert.That(RegistryModel.Compile(RegistryJson.Parse(model)).Groups["teams"].Resources["notes"].VersionMode)
            .IsEqualTo("manual");
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Root",
            """{"ancestorid":"Root","createdat":"2040-01-09T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Z",
            """{"ancestorid":"Root","createdat":"2040-01-02T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/b",
            "{\"ancestorid\":\"Root\",\"createdat\":\"2040-01-" + (tied ? "02" : "03") + "T00:00:00.0000Z\"}");
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(tied ? "Z" : "b");
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
            await Assert.That(versions.GetProperty("Root").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
            await Assert.That(versions.GetProperty("Z").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
            await Assert.That(versions.GetProperty("b").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
            await Assert.That(versions.GetProperty(tied ? "Z" : "b").GetProperty("isdefault").GetBoolean()).IsTrue();
            await Assert.That(versions.GetProperty(tied ? "b" : "Z").GetProperty("isdefault").GetBoolean()).IsFalse();
            await Assert.That(versions.GetProperty("Root").GetProperty("isdefault").GetBoolean()).IsFalse();
        }
    }

    [Test]
    [Arguments("a")]
    [Arguments("z")]
    public async Task ReducingMaxVersionsToOneRejectsAnyStickyResourceAtomically(string stickyResource)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"semver","singleversionroot":true
            }}}}}
            """;
        var replacement = model.Replace("\"maxversions\":0", "\"maxversions\":1", StringComparison.Ordinal);
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        foreach (var resource in new[] { "a", "z" })
        {
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/" + resource + "/versions/1.0.0", """{"name":"old"}""");
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/" + resource + "/versions/2.0.0", """{"name":"new"}""");
        }
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/" + stickyResource + "/meta",
            """{"defaultversionid":"1.0.0"}""");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var sourceBefore = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var compiledBefore = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            using var snapshot = await store.ReadSnapshotAsync();
            await ExpectCode(() => Send(current, RegistryAction.Replace, "/modelsource", replacement), "setdefaultversionsticky_false");
            using var after = await store.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
            await Assert.That((await Send(current, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await Send(current, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo(sourceBefore);
            await Assert.That((await Send(current, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText()).IsEqualTo(compiledBefore);
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/" + stickyResource + "/meta",
            """{"defaultversionsticky":false}""");
        await Send(engine, RegistryAction.Replace, "/modelsource", replacement);
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var compiled = (await Send(current, RegistryAction.Read, "/model")).Metadata!.RootElement;
            await Assert.That(compiled.GetProperty("groups").GetProperty("teams").GetProperty("resources")
                .GetProperty("notes").GetProperty("maxversions").GetInt32()).IsEqualTo(1);
            foreach (var resource in new[] { "a", "z" })
            {
                var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/" + resource + "/versions")).Metadata!.RootElement;
                await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(1);
                await Assert.That(versions.GetProperty("2.0.0").GetProperty("ancestorid").GetString()).IsEqualTo("2.0.0");
                var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/" + resource + "/meta")).Metadata!.RootElement;
                await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("2.0.0");
                await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
            }
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 2);
        }
    }

    [Test]
    [Arguments("ZBC", "BC")]
    [Arguments("ZYAXBWC", "YAXBWC")]
    [Arguments("ZAYBXCW", "AYBXCW")]
    [Arguments("ZABCYXW", "ABCYXW")]
    [Arguments("WXYZCBA", "YXWABC")]
    [Arguments("WXCYBZA", "YXWABC")]
    [Arguments("WCXBYAZ", "ABCYXW")]
    [Arguments("WAXBYCZ", "ABCYXW")]
    public async Task ManualRetentionMatchesPinnedPrimerPruningExamples(string creationOrder, string deletionOrder)
    {
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":LIMIT,"versionmode":"manual"
            }}}}}
            """.Replace("LIMIT", creationOrder.Length.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var engine = Create(model);
        const string versionsPath = "/teams/g/notes/n/versions";
        const string metaPath = "/teams/g/notes/n/meta";
        (char Version, char Parent)[] graph = creationOrder.Length == 3
            ? [('Z', 'Z'), ('B', 'Z'), ('C', 'B')]
            : [('Z', 'Z'), ('Y', 'Z'), ('X', 'Y'), ('W', 'X'), ('A', 'A'), ('B', 'A'), ('C', 'B')];
        foreach (var (version, parent) in graph)
        {
            var day = (creationOrder.IndexOf(version) + 1).ToString("00", CultureInfo.InvariantCulture);
            await Send(engine, RegistryAction.Replace, $"{versionsPath}/{version}", $$"""
                {"ancestorid":"{{parent}}","createdat":"2040-01-{{day}}T00:00:00Z"}
                """);
        }
        await Send(engine, RegistryAction.Patch, metaPath, """{"defaultversionid":"Z"}""");
        var retained = creationOrder.Select(static id => id.ToString()).ToHashSet(StringComparer.Ordinal);
        var ancestor = "Z";
        for (var index = 0; index < deletionOrder.Length; index++)
        {
            var day = (index + 1).ToString("00", CultureInfo.InvariantCulture);
            var added = "trigger" + day;
            await Send(engine, RegistryAction.Replace, versionsPath + "/" + added, $$"""
                {"ancestorid":"{{ancestor}}","createdat":"2041-01-{{day}}T00:00:00Z"}
                """);
            ancestor = added;
            retained.Remove(deletionOrder[index].ToString());
            retained.Add(added);
            var actual = (await Send(engine, RegistryAction.Read, versionsPath)).Metadata!.RootElement
                .EnumerateObject().Select(static item => item.Name).ToArray();
            await Assert.That(actual).IsEquivalentTo(retained.ToArray(), StringComparer.Ordinal);
        }
        var meta = (await Send(engine, RegistryAction.Read, metaPath)).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("Z");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RetentionRecalculatesRootsWhenOldestVersionIsStickyDefault(bool independentRoot)
    {
        var store = new InMemoryRegistryPersistence();
        var limit = independentRoot ? "4" : "3";
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":LIMIT,"versionmode":"manual"
            }}}}}
            """.Replace("LIMIT", limit, StringComparison.Ordinal);
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/A",
            """{"ancestorid":"A","createdat":"2040-01-01T00:00:00Z","name":"default"}""");
        if (independentRoot)
        {
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/R",
                """{"ancestorid":"R","createdat":"2040-01-02T00:00:00Z","name":"other root"}""");
        }

        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Z",
            """{"ancestorid":"A","createdat":"2040-01-03T00:00:00Z","name":"child"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/B",
            """{"ancestorid":"Z","createdat":"2040-01-04T00:00:00Z","name":"grandchild"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"A"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Assert.That(before.EnumerateObject().Count()).IsEqualTo(independentRoot ? 4 : 3);
        await Assert.That(before.GetProperty("Z").GetProperty("ancestorid").GetString()).IsEqualTo("A");
        var defaultMetadata = before.GetProperty("A").GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/C",
            """{"ancestorid":"B","createdat":"2040-01-05T00:00:00Z","name":"new leaf"}""");
        await AssertRetainedAsync(engine);
        await AssertRetainedAsync(Create(model, persistence: store));
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """
            {"D":{"ancestorid":"C","createdat":"2040-01-06T00:00:00Z","name":"fourth"},
             "E":{"ancestorid":"D","createdat":"2040-01-07T00:00:00Z","name":"fifth"}}
            """);
        foreach (var current in new[] { engine, Create(model, persistence: store) })
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(independentRoot ? 4 : 3);
            await Assert.That(versions.GetProperty("A").GetRawText()).IsEqualTo(defaultMetadata);
            await Assert.That(versions.TryGetProperty("B", out _)).IsFalse();
            await Assert.That(versions.TryGetProperty("Z", out _)).IsFalse();
            await Assert.That(versions.TryGetProperty("C", out _)).IsEqualTo(independentRoot);
            await Assert.That(versions.GetProperty("D").GetProperty("ancestorid").GetString()).IsEqualTo(independentRoot ? "C" : "D");
            await Assert.That(versions.GetProperty("E").GetProperty("ancestorid").GetString()).IsEqualTo("D");
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 2);
        }

        async Task AssertRetainedAsync(RegistryEngine current)
        {
            var versions = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(independentRoot ? 4 : 3);
            await Assert.That(versions.TryGetProperty(independentRoot ? "R" : "Z", out _)).IsFalse();
            await Assert.That(versions.GetProperty("A").GetRawText()).IsEqualTo(defaultMetadata);
            await Assert.That(versions.GetProperty("B").GetProperty("ancestorid").GetString())
                .IsEqualTo(independentRoot ? "Z" : "B");
            await Assert.That(versions.GetProperty("C").GetProperty("ancestorid").GetString()).IsEqualTo("B");
            await Assert.That(versions.GetProperty("B").GetProperty("name").GetString()).IsEqualTo("grandchild");
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("A");
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DefaultAndExplicitSetVersionIdModelsAllowClientChosenVersionCreation(bool explicitPolicy)
    {
        var policy = explicitPolicy ? ",\"setversionid\":true" : "";
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0 POLICY
            }}}}}
            """.Replace("POLICY", policy, StringComparison.Ordinal);
        var source = RegistryJson.Parse(model);
        await Assert.That(RegistryModel.Compile(source).Groups["teams"].Resources["notes"].SetVersionId).IsTrue();
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Client", """{"name":"route"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"Second","name":"post"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """{"Third":{"name":"collection"}}""");
        var restarted = Create(model, persistence: store);
        var versions = (await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
        foreach (var (id, name) in new[] { ("Client", "route"), ("Second", "post"), ("Third", "collection") })
        {
            var version = versions.GetProperty(id);
            await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo(id);
            await Assert.That(version.GetProperty("name").GetString()).IsEqualTo(name);
        }
    }

    [Test]
    [Arguments("manual")]
    [Arguments("semver")]
    public async Task ServerAssignedVersionIdsSurviveRestartDeletionAndRejectedPublication(string mode)
    {
        var store = new InMemoryRegistryPersistence();
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"setversionid":false,"maxversions":0,"versionmode":"MODE" ROOT
            }}}}}
            """.Replace("ROOT", mode == "manual" ? "" : ",\"singleversionroot\":true", StringComparison.Ordinal)
                .Replace("MODE", mode, StringComparison.Ordinal);
        var engine = Create(model, persistence: store);
        var first = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"first"}""");
        var firstId = mode == "semver" ? "1.0.0" : "1";
        var secondId = mode == "semver" ? "2.0.0" : "2";
        var thirdId = mode == "semver" ? "3.0.0" : "3";
        await Assert.That(first.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(firstId);
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var (action, path, body) in new[]
        {
            (RegistryAction.Replace, "/teams/g/notes/n/versions/" + secondId, """{"name":"client supplied"}"""),
            (RegistryAction.Post, "/teams/g/notes/n", "{\"versionid\":\"" + secondId + "\",\"name\":\"client supplied\"}"),
            (RegistryAction.Patch, "/teams/g/notes/n/versions", "{\"" + secondId + "\":{\"name\":\"client supplied\"}}"),
            (RegistryAction.Replace, "/teams/g/notes/new", "{\"versionid\":\"" + secondId + "\"}")
        })
        {
            await ExpectCode(() => Send(engine, action, path, body), "versionid_not_allowed");
            await AssertUnchangedAsync(engine);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"name":""}"""),
            "invalid_attribute");
        await AssertUnchangedAsync(engine);
        engine = Create(model, persistence: store);
        await AssertUnchangedAsync(engine);
        var second = await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"name":"second"}""");
        await Assert.That(second.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(secondId);
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/" + secondId);
        engine = Create(model, persistence: store);
        var third = await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"name":"third"}""");
        await Assert.That(third.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(thirdId);
        foreach (var action in new[] { RegistryAction.Patch, RegistryAction.Replace })
        {
            await Send(engine, action, "/teams/g/notes/n/versions/" + firstId,
                "{\"versionid\":\"" + firstId + "\",\"name\":\"updated\"}");
            var updated = (await Send(Create(model, persistence: store), RegistryAction.Read,
                "/teams/g/notes/n/versions/" + firstId)).Metadata!.RootElement;
            await Assert.That(updated.GetProperty("versionid").GetString()).IsEqualTo(firstId);
            await Assert.That(updated.GetProperty("name").GetString()).IsEqualTo("updated");
        }
        var meta = (await Send(Create(model, persistence: store), RegistryAction.Read, "/teams/g/notes/n/meta"))
            .Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(thirdId);
        var versions = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(versions.TryGetProperty(secondId, out _)).IsFalse();
        var sibling = await Send(engine, RegistryAction.Replace, "/teams/g/notes/sibling", "{}");
        await Assert.That(sibling.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(firstId);

        async Task AssertUnchangedAsync(RegistryEngine current)
        {
            await Assert.That((await Send(current, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
    }

    [Test]
    public async Task ServerAssignedVersionIdsSkipOccupiedNumericIdsWithoutOverwritingThem()
    {
        const string resource = "/teams/g/notes/n";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        foreach (var id in new[] { "1", "3" })
        {
            await Send(engine, RegistryAction.Replace, resource + "/versions/" + id, """{"name":"client-assigned"}""");
        }
        foreach (var expected in new[] { "2", "4" })
        {
            engine = Create(persistence: store);
            var assigned = await Send(engine, RegistryAction.Post, resource, """{"name":"server-assigned"}""");
            await Assert.That(assigned.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo(expected);
        }
        var versions = (await Send(engine, RegistryAction.Read, resource + "/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(4);
        await Assert.That(versions.GetProperty("1").GetProperty("name").GetString()).IsEqualTo("client-assigned");
        await Assert.That(versions.GetProperty("3").GetProperty("name").GetString()).IsEqualTo("client-assigned");
    }

    [Test]
    [Arguments("null")]
    [Arguments("request")]
    public async Task ReservedVersionIdsRejectAcrossPublicationRoutesWithoutChangingState(string id)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Root", """{"name":"retained"}""");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var (action, path, body) in new[]
        {
            (RegistryAction.Replace, "/teams/g/notes/n/versions/" + id, """{"name":"invalid"}"""),
            (RegistryAction.Post, "/teams/g/notes/n", "{\"versionid\":\"" + id + "\",\"name\":\"invalid\"}"),
            (RegistryAction.Patch, "/teams/g/notes/n/versions", "{\"" + id + "\":{\"name\":\"invalid\"}}"),
            (RegistryAction.Replace, "/teams/g/notes/new", "{\"versionid\":\"" + id + "\"}")
        })
        {
            await ExpectCode(() => Send(engine, action, path, body), "malformed_id");
            await Assert.That((await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await Assert.That((await Send(Create(persistence: store), RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        var allowedId = id == "null" ? "Null" : "Request";
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + allowedId, """{"name":"case-sensitive"}""");
        var accepted = (await Send(Create(persistence: store), RegistryAction.Read,
            "/teams/g/notes/n/versions/" + allowedId)).Metadata!.RootElement;
        await Assert.That(accepted.GetProperty("versionid").GetString()).IsEqualTo(allowedId);
        await Assert.That(accepted.GetProperty("name").GetString()).IsEqualTo("case-sensitive");
    }

    [Test]
    [Arguments(RegistryAction.Patch)]
    [Arguments(RegistryAction.Replace)]
    public async Task ResourceDefaultVersionIdentityRejectsMismatchesAndIgnoresForgedMembership(RegistryAction action)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Root", """{"name":"root"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"Child","name":"child"}""");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var id in new[] { "Root", "child", "missing" })
        {
            await ExpectCode(() => Send(engine, action, "/teams/g/notes/n",
                "{\"versionid\":\"" + id + "\",\"name\":\"must not persist\"}"), "mismatched_id");
            await Assert.That((await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await Assert.That((await Send(Create(persistence: store), RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Send(engine, action, "/teams/g/notes/n", """{"versionid":"Child","name":"matched","isdefault":false}""");
        foreach (var input in new[] { "true", "false", "null", "\"True\"", "{}", "1" })
        {
            await Send(engine, action, "/teams/g/notes/n/versions/Root", "{\"name\":\"root\",\"isdefault\":" + input + "}");
            await Send(engine, action, "/teams/g/notes/n/versions/Child", "{\"name\":\"matched\",\"isdefault\":" + input + "}");
            await AssertMembershipAsync(engine);
        }
        await AssertMembershipAsync(Create(persistence: store));
        var doc = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement
            .GetProperty("teams").GetProperty("g").GetProperty("notes").GetProperty("n").GetProperty("versions");
        await Assert.That(doc.GetProperty("Root").GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(doc.GetProperty("Child").GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(doc.GetProperty("Root").GetProperty("versionid").GetString()).IsEqualTo("Root");
        await Assert.That(doc.GetProperty("Child").GetProperty("versionid").GetString()).IsEqualTo("Child");

        async Task AssertMembershipAsync(RegistryEngine current)
        {
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("Child");
            var root = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions/Root")).Metadata!.RootElement;
            var child = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions/Child")).Metadata!.RootElement;
            await Assert.That(root.GetProperty("versionid").GetString()).IsEqualTo("Root");
            await Assert.That(child.GetProperty("versionid").GetString()).IsEqualTo("Child");
            await Assert.That(root.GetProperty("noteid").GetString()).IsEqualTo("n");
            await Assert.That(child.GetProperty("noteid").GetString()).IsEqualTo("n");
            await Assert.That(root.GetProperty("isdefault").GetBoolean()).IsFalse();
            await Assert.That(child.GetProperty("isdefault").GetBoolean()).IsTrue();
            await Assert.That(child.GetProperty("name").GetString()).IsEqualTo("matched");
        }
    }

    [Test]
    public async Task DefaultSelectionFlagOverridesMetaAndAtomicallyReplacesDeletedDefault()
    {
        var store = new InMemoryRegistryPersistence();
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"semver","singleversionroot":true
            }}}}}
            """;
        var engine = Create(model, persistence: store);
        foreach (var id in new[] { "1.0.0", "2.0.0", "3.0.0" })
        {
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + id, "{\"name\":\"" + id + "\"}");
        }
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta",
            """{"defaultversionid":"3.0.0","defaultversionsticky":false}""", new KeyValuePair<string, string?>("setdefaultversionid", "1.0.0"));
        await AssertSelectionAsync(engine, "1.0.0", true);
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/1.0.0", null,
            new KeyValuePair<string, string?>("setdefaultversionid", "2.0.0"));
        await AssertSelectionAsync(engine, "2.0.0", true);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/1.0.0"), "not_found");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events + 1);
        engine = Create(model, persistence: store);
        await AssertSelectionAsync(engine, "2.0.0", true);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta",
            """{"defaultversionid":"2.0.0","defaultversionsticky":true}""", new KeyValuePair<string, string?>("setdefaultversionid", "null"));
        await AssertSelectionAsync(engine, "3.0.0", false);
        await AssertSelectionAsync(Create(model, persistence: store), "3.0.0", false);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n", """{"meta":{"defaultversionsticky":false}}""",
            new KeyValuePair<string, string?>("setdefaultversionid", "2.0.0"));
        await AssertSelectionAsync(engine, "2.0.0", true);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/3.0.0", """{"name":"changed"}""",
            new KeyValuePair<string, string?>("setdefaultversionid", "3.0.0"));
        await AssertSelectionAsync(engine, "3.0.0", true);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions", """{"4.0.0":{"name":"new target"}}""",
            new KeyValuePair<string, string?>("setdefaultversionid", "4.0.0"));
        await AssertSelectionAsync(engine, "4.0.0", true);
        await AssertSelectionAsync(Create(model, persistence: store), "4.0.0", true);

        async Task AssertSelectionAsync(RegistryEngine current, string id, bool sticky)
        {
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(id);
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
            var version = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions/" + id)).Metadata!.RootElement;
            await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsTrue();
        }
    }

    [Test]
    [Arguments(null, DisplayName = "IgnoredMissingDefaultDoesNotRejectAnExistingResourceUpdate(absent flag)")]
    [Arguments("null", DisplayName = "IgnoredMissingDefaultDoesNotRejectAnExistingResourceUpdate(literal null flag)")]
    [Arguments("Root")]
    public async Task IgnoredMissingDefaultDoesNotRejectAnExistingResourceUpdate(string? flag)
    {
        const string path = "/teams/g/notes/n";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, path + "/versions/Root", "{}");

        const string update = """{"defaultversionid":"Missing","defaultversionsticky":false}""";
        if (flag is null)
        {
            await Send(engine, RegistryAction.Patch, path + "/meta", update);
        }
        else
        {
            await Send(engine, RegistryAction.Patch, path + "/meta", update,
                new KeyValuePair<string, string?>("setdefaultversionid", flag));
        }

        var meta = (await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("Root");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(flag == "Root");
        await ExpectCode(() => Send(engine, RegistryAction.Read, path + "/versions/Missing"), "not_found");
    }

    [Test]
    [Arguments("/versions", """{"absent":{}}""")]
    [Arguments("/versions", "{}")]
    [Arguments("/versions/Root", null)]
    public async Task DeleteCannotSelectAMissingVersionEvenWhenNoMembersRemain(string suffix, string? body)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        const string path = "/teams/g/notes/n";
        await Send(engine, RegistryAction.Replace, path + "/versions/Root", "{}");
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Delete, path + suffix, body,
            new KeyValuePair<string, string?>("setdefaultversionid", "missing")), "unknown_id");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = await Send(engine, RegistryAction.Read, path + "/versions/Root");
        await Assert.That(retained.Metadata!.RootElement.GetProperty("isdefault").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task EmptyVersionsPatchAppliesTheDefaultSelectionAndRejectsMissingIds()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        const string path = "/teams/g/notes/n";
        await Send(engine, RegistryAction.Replace, path + "/versions/Root", "{}");
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path + "/versions", "{}",
            new KeyValuePair<string, string?>("setdefaultversionid", "missing")), "unknown_id");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Send(engine, RegistryAction.Patch, path + "/versions", "{}",
            new KeyValuePair<string, string?>("setdefaultversionid", "Root"));
        var meta = (await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
    }

    [Test]
    [Arguments("Selected")]
    [Arguments("null")]
    public async Task InitialDefaultFlagPrecedesConflictingMetaWithoutCreatingExtraVersion(string flag)
    {
        var engine = Create();
        const string path = "/teams/g/notes/n";
        await Send(engine, RegistryAction.Replace, path, """
            {"meta":{"defaultversionid":"Ignored","defaultversionsticky":true},"versions":{"Selected":{"name":"only"}}}
            """, new KeyValuePair<string, string?>("setdefaultversionid", flag));
        var versions = (await Send(engine, RegistryAction.Read, path + "/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Single().Name).IsEqualTo("Selected");
        var meta = (await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("Selected");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(flag != "null");
    }

    [Test]
    public async Task DefaultSelectionFlagRejectsInvalidUsesWithoutPersistingMutations()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Root", """{"name":"stored"}""");
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var target in new[] { "missing", "root" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionsticky":true}""",
                new KeyValuePair<string, string?>("setdefaultversionid", target)), "unknown_id");
            await AssertUnchangedAsync(engine);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions",
            """{"New":{"name":"must not persist"}}""", new KeyValuePair<string, string?>("setdefaultversionid", "missing")),
            "unknown_id");
        await AssertUnchangedAsync(engine);
        foreach (var target in new string?[] { null, "", "bad/id" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", "{}",
                new KeyValuePair<string, string?>("setdefaultversionid", target)), "bad_defaultversionid");
            await AssertUnchangedAsync(engine);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", "{}",
            new("setdefaultversionid", "Root"), new("setdefaultversionid", "Root")), "bad_flag");
        await AssertUnchangedAsync(engine);
        foreach (var (action, path) in new[]
        {
            (RegistryAction.Read, "/teams/g/notes/n"),
            (RegistryAction.Head, "/teams/g/notes/n"),
            (RegistryAction.Options, "/teams/g/notes/n"),
            (RegistryAction.Patch, "/teams/g/notes/n/meta"),
            (RegistryAction.Replace, "/teams/g/notes/n/versions/new"),
            (RegistryAction.Post, "/teams/g/notes/n/versions")
        })
        {
            await ExpectCode(() => Send(engine, action, path, "{}", new KeyValuePair<string, string?>("setdefaultversionid", "request")), "bad_flag");
            await AssertUnchangedAsync(engine);
        }
        foreach (var path in new[] { "/", "/teams", "/teams/g", "/teams/g/notes" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, "{}", new KeyValuePair<string, string?>("setdefaultversionid", "Root")), "bad_flag");
            await AssertUnchangedAsync(engine);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n/versions",
            """{"first":{"name":"one"},"second":{"name":"two"}}""",
            new KeyValuePair<string, string?>("setdefaultversionid", "request")), "bad_flag");
        await AssertUnchangedAsync(engine);
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n",
            """{"versionid":"Root","name":"changed"}""", new KeyValuePair<string, string?>("setdefaultversionid", "request")),
            "defaultversionid_request");
        await AssertUnchangedAsync(engine);
        await AssertUnchangedAsync(Create(persistence: store));
        var options = await Send(engine, RegistryAction.Options, "/teams/g/notes/n", null,
            new KeyValuePair<string, string?>("unknownflag", "ignored"));
        await Assert.That(options.AllowedActions.Contains(RegistryAction.Options)).IsTrue();
        await Assert.That(options.AllowedActions.Contains(RegistryAction.Read)).IsTrue();
        await AssertUnchangedAsync(engine);

        async Task AssertUnchangedAsync(RegistryEngine current)
        {
            await Assert.That((await Send(current, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
    }

    [Test]
    public async Task DefaultSelectionRequestFlagSelectsOnlyNewAssignedVersionAndPersists()
    {
        var store = new InMemoryRegistryPersistence();
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"setversionid":false,"maxversions":0
            }}}}}
            """;
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"first"}""");
        var created = await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"name":"assigned"}""",
            new KeyValuePair<string, string?>("setdefaultversionid", "request"));
        var id = created.Metadata!.RootElement.GetProperty("versionid").GetString()!;
        await Assert.That(id).IsEqualTo("2");
        await Assert.That(created.Metadata.RootElement.GetProperty("isdefault").GetBoolean()).IsTrue();
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(id);
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"name":"later"}""");
        var persisted = (await Send(Create(model, persistence: store), RegistryAction.Read, "/teams/g/notes/n/meta"))
            .Metadata!.RootElement;
        await Assert.That(persisted.GetProperty("defaultversionid").GetString()).IsEqualTo(id);
        await Assert.That(persisted.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        var selected = (await Send(Create(model, persistence: store), RegistryAction.Read,
            "/teams/g/notes/n/versions/" + id)).Metadata!.RootElement;
        await Assert.That(selected.GetProperty("name").GetString()).IsEqualTo("assigned");
        await Assert.That(selected.GetProperty("isdefault").GetBoolean()).IsTrue();
    }

    [Test]
    [Arguments(false, RegistryAction.Patch)]
    [Arguments(false, RegistryAction.Replace)]
    [Arguments(true, RegistryAction.Patch)]
    [Arguments(true, RegistryAction.Replace)]
    public async Task ModeledStickyPolicyControlsSelectionAndRejectsOppositeValues(
        bool requiredSticky, RegistryAction action)
    {
        var store = new InMemoryRegistryPersistence();
        var value = requiredSticky ? "true" : "false";
        var model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":0,"versionmode":"semver","singleversionroot":true,
              "metaattributes":{"defaultversionsticky":{
                "enum":[STICKY],"required":true,"default":STICKY
              }}
            }}}}}
            """.Replace("STICKY", value, StringComparison.Ordinal);
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/1.0.0", """{"name":"first"}""");
        await AssertSelectionAsync(engine, "1.0.0");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/2.0.0", """{"name":"second"}""");
        var selected = requiredSticky ? "1.0.0" : "2.0.0";
        await AssertSelectionAsync(engine, selected);
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText();
        var versions = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, action, "/teams/g/notes/n/meta",
            "{\"defaultversionsticky\":" + (requiredSticky ? "false" : "true") + "}"), "invalid_attribute");
        if (!requiredSticky && action == RegistryAction.Patch)
        {
            await ExpectCode(() => Send(engine, action, "/teams/g/notes/n/meta",
                """{"defaultversionid":"1.0.0"}"""), "invalid_attribute");
        }
        await AssertUnchangedAsync(engine);
        engine = Create(model, persistence: store);
        await AssertUnchangedAsync(engine);
        await Send(engine, action, "/teams/g/notes/n/meta", "{\"defaultversionsticky\":" + value + "}");
        if (requiredSticky && action == RegistryAction.Replace)
        {
            selected = "2.0.0";
        }
        await AssertSelectionAsync(engine, selected);
        await Send(engine, action, "/teams/g/notes/n/meta", "{}");
        await AssertSelectionAsync(engine, selected);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/3.0.0", """{"name":"third"}""");
        await AssertSelectionAsync(engine, requiredSticky ? selected : "3.0.0");
        await AssertSelectionAsync(Create(model, persistence: store), requiredSticky ? selected : "3.0.0");

        async Task AssertSelectionAsync(RegistryEngine current, string expectedId)
        {
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(requiredSticky);
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(expectedId);
        }

        async Task AssertUnchangedAsync(RegistryEngine current)
        {
            await Assert.That((await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(versions);
            await Assert.That((await current.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DefaultVersionUrlsUseAuthoritativeMetadataAndDocumentPointers(bool hasDocument)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        var collection = hasDocument ? "files" : "notes";
        var resource = "/teams/g/" + collection + "/r";
        var detailsSuffix = hasDocument ? "$details" : "";
        var versionId = "v~:@";
        var versionPath = resource + "/versions/" + Uri.EscapeDataString(versionId);
        await Send(engine, RegistryAction.Replace, versionPath + detailsSuffix,
            hasDocument ? """{"filebase64":"AAE="}""" : """{"name":"stored"}""");
        var expectedUrl = "https://registry.example/catalog" + versionPath + detailsSuffix;
        var expectedMetaUrl = "https://registry.example/catalog" + resource + "/meta";
        await AssertApiAsync(engine);
        var changedVersion = await Send(engine, RegistryAction.Patch, versionPath + detailsSuffix,
            """{"xid":{},"description":"accepted Version update"}""");
        await Assert.That(changedVersion.Metadata!.RootElement.GetProperty("description").GetString())
            .IsEqualTo("accepted Version update");
        await AssertApiAsync(engine);
        foreach (var action in new[] { RegistryAction.Patch, RegistryAction.Replace })
        {
            foreach (var body in new[] { """{"defaultversionurl":null,"xid":{}}""", """{"defaultversionurl":{}}""",
                """{"defaultversionurl":"https://forged.example/document"}""" })
            {
                await Send(engine, action, resource + "/meta", body);
                await AssertApiAsync(engine);
            }
        }
        var restarted = Create(persistence: store);
        await AssertApiAsync(restarted);
        var exported = (await Send(restarted, RegistryAction.Read, "/export")).Metadata!.RootElement;
        var exportedResource = exported.GetProperty("teams").GetProperty("g").GetProperty(collection).GetProperty("r");
        var pointer = "#/teams/g/" + collection + "/r/versions/v~0:@";
        await Assert.That(exportedResource.GetProperty("meta").GetProperty("defaultversionurl").GetString()).IsEqualTo(pointer);
        var exportedVersion = exportedResource.GetProperty("versions").GetProperty(versionId);
        await Assert.That(exportedVersion.GetProperty("self").GetString()).IsEqualTo(pointer);
        await Assert.That(exportedVersion.GetProperty("xid").GetString()).IsEqualTo(versionPath);
        await Assert.That(exportedVersion.GetProperty("versionid").GetString()).IsEqualTo(versionId);
        await Assert.That(exportedVersion.GetProperty(hasDocument ? "fileid" : "noteid").GetString()).IsEqualTo("r");
        var apiResource = (await Send(restarted, RegistryAction.Read, resource + detailsSuffix)).Metadata!.RootElement;
        await Assert.That(apiResource.TryGetProperty("meta", out _)).IsFalse();
        var apiWithMeta = (await Send(restarted, RegistryAction.Read, resource + detailsSuffix, null,
            new KeyValuePair<string, string?>("inline", "meta"))).Metadata!.RootElement;
        await Assert.That(apiWithMeta.GetProperty("meta").GetProperty("xid").GetString()).IsEqualTo(resource + "/meta");
        await Assert.That(apiWithMeta.GetProperty("meta").GetProperty("defaultversionid").GetString()).IsEqualTo(versionId);
        var documentWithoutInline = (await Send(restarted, RegistryAction.Read, resource + detailsSuffix, null,
            new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement;
        await Assert.That(documentWithoutInline.TryGetProperty("meta", out _)).IsFalse();
        await Assert.That(documentWithoutInline.GetProperty("metaurl").GetString()).IsEqualTo(expectedMetaUrl);
        await Assert.That(documentWithoutInline.GetProperty("versionsurl").GetString())
            .IsEqualTo(apiResource.GetProperty("versionsurl").GetString());
        var unexpanded = (await Send(restarted, RegistryAction.Read, resource + detailsSuffix, null,
            new("doc", null), new("inline", "meta"))).Metadata!.RootElement;
        await Assert.That(unexpanded.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(unexpanded.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(unexpanded.GetProperty("meta").GetProperty("xid").GetString()).IsEqualTo(resource + "/meta");
        await Assert.That(unexpanded.GetProperty("versionsurl").GetString())
            .IsEqualTo(apiResource.GetProperty("versionsurl").GetString());
        await Assert.That(unexpanded.GetProperty("meta").GetProperty("defaultversionurl").GetString()).IsEqualTo(expectedUrl);
        var expanded = (await Send(restarted, RegistryAction.Read, resource + detailsSuffix, null,
            new("doc", null), new("inline", "meta,versions"))).Metadata!.RootElement;
        await Assert.That(expanded.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(expanded.GetProperty("versionsurl").GetString()).IsEqualTo("#/versions");
        await Assert.That(expanded.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("#/versions/" + versionId.Replace("~", "~0", StringComparison.Ordinal));
        var metaOnly = (await Send(restarted, RegistryAction.Read, resource + "/meta", null,
            new KeyValuePair<string, string?>("doc", null)))
            .Metadata!.RootElement;
        await Assert.That(metaOnly.GetProperty("defaultversionurl").GetString()).IsEqualTo(expectedUrl);
        await Assert.That(metaOnly.GetProperty(hasDocument ? "fileid" : "noteid").GetString()).IsEqualTo("r");
        await Assert.That(metaOnly.GetProperty("xid").GetString()).IsEqualTo(resource + "/meta");
        await Send(restarted, RegistryAction.Post, resource + detailsSuffix,
            hasDocument ? """{"versionid":"next","filebase64":"Ag=="}""" : """{"versionid":"next","name":"newer"}""");
        versionId = "next";
        versionPath = resource + "/versions/next";
        expectedUrl = "https://registry.example/catalog" + versionPath + detailsSuffix;
        await AssertApiAsync(restarted);
        await AssertApiAsync(Create(persistence: store));

        async Task AssertApiAsync(RegistryEngine current)
        {
            var meta = (await Send(current, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
            var version = (await Send(current, RegistryAction.Read, versionPath + detailsSuffix)).Metadata!.RootElement;
            var resourceView = (await Send(current, RegistryAction.Read, resource + detailsSuffix)).Metadata!.RootElement;
            await Assert.That(resourceView.GetProperty("metaurl").GetString()).IsEqualTo(expectedMetaUrl);
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(versionId);
            await Assert.That(meta.GetProperty(hasDocument ? "fileid" : "noteid").GetString()).IsEqualTo("r");
            await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo(resource + "/meta");
            await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo(expectedUrl);
            await Assert.That(version.GetProperty("self").GetString()).IsEqualTo(expectedUrl);
            await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo(versionPath);
            await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo(versionId);
            await Assert.That(version.GetProperty(hasDocument ? "fileid" : "noteid").GetString()).IsEqualTo("r");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceWritesIgnoreClientSuppliedMetaUrls(bool hasDocument)
    {
        var engine = Create();
        var resource = hasDocument ? "/teams/g/files/r" : "/teams/g/notes/r";
        var target = resource + (hasDocument ? "$details" : "");
        var created = await Send(engine, RegistryAction.Replace, target,
            hasDocument ? """{"filebase64":"AAE="}""" : """{"name":"initial"}""");
        var expected = "https://registry.example/catalog" + resource + "/meta";
        await Assert.That(created.Metadata!.RootElement.GetProperty("metaurl").GetString()).IsEqualTo(expected);

        foreach (var (value, name) in new[] { ("\"https://forged.example/meta\"", "one"), ("{}", "two") })
        {
            var patched = await Send(engine, RegistryAction.Patch, target, $$"""{"name":"{{name}}","metaurl":{{value}}}""");
            await Assert.That(patched.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo(name);
            await Assert.That(patched.Metadata.RootElement.GetProperty("metaurl").GetString()).IsEqualTo(expected);
        }

        var resourceView = (await Send(engine, RegistryAction.Read, target)).Metadata!.RootElement;
        await Assert.That(resourceView.GetProperty("metaurl").GetString()).IsEqualTo(expected);
    }

    [Test]
    [Arguments(RegistryAction.Patch)]
    [Arguments(RegistryAction.Replace)]
    public async Task DefaultStickyRequiresJsonBooleansAndRejectsOtherTypesAtomically(RegistryAction action)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"only","name":"stored"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText();
        var version = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/only")).Metadata!.RootElement.GetRawText();
        foreach (var value in new[] { "\"true\"", "\"false\"", "\"True\"", "\"FALSE\"", "0", "1", "{}", "[]" })
        {
            await ExpectCode(() => Send(engine, action, "/teams/g/notes/n/meta",
                "{\"defaultversionsticky\":" + value + "}"), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/only")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(version);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        }
        engine = Create(persistence: store);
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        foreach (var value in new[] { "true", "false", "true", "null" })
        {
            await Send(engine, action, "/teams/g/notes/n/meta", "{\"defaultversionsticky\":" + value + "}");
            var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(value == "true");
            engine = Create(persistence: store);
            var persisted = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(persisted.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(value == "true");
        }
    }

    [Test]
    [Arguments(RegistryAction.Patch)]
    [Arguments(RegistryAction.Replace)]
    public async Task OneVersionResourceRejectsExplicitAndImplicitStickyDefaults(RegistryAction action)
    {
        var store = new InMemoryRegistryPersistence();
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"maxversions":1
            }}}}}
            """;
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"only","name":"stored"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText();
        var version = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/only")).Metadata!.RootElement.GetRawText();
        var bodies = action == RegistryAction.Patch
            ? new[] { """{"defaultversionsticky":true}""", """{"defaultversionid":"only"}""" }
            : new[] { """{"defaultversionsticky":true}""", """{"defaultversionid":"only","defaultversionsticky":true}""" };
        foreach (var body in bodies)
        {
            await ExpectCode(() => Send(engine, action, "/teams/g/notes/n/meta", body), "setdefaultversionsticky_false");
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/only")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(version);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        }
        engine = Create(model, persistence: store);
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/only")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(version);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        foreach (var value in new[] { "false", "null" })
        {
            await Send(engine, action, "/teams/g/notes/n/meta", "{\"defaultversionsticky\":" + value + "}");
            var accepted = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(accepted.GetProperty("defaultversionid").GetString()).IsEqualTo("only");
            await Assert.That(accepted.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        }
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"next","name":"replacement"}""");
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("next");
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/only"), "not_found");
        var retained = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/next")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("ancestorid").GetString()).IsEqualTo("next");
    }

    [Test]
    [Arguments("select", true, "1.0.0")]
    [Arguments("clear", false, "2.0.0")]
    [Arguments("nonsticky", false, "2.0.0")]
    [Arguments("replace", true, "2.0.0")]
    [Arguments("freeze", true, "2.0.0")]
    [Arguments("null-and-freeze", true, "2.0.0")]
    public async Task DefaultPointerTransitionsChangeOnlyMetaAndPersist(
        string transition, bool sticky, string selected)
    {
        var clock = new AncestryClock();
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "default-pointer",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = clock,
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"notes":{
                  "singular":"note","hasdocument":false,"versionmode":"semver","singleversionroot":true
                }}}}}
                """))
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        var creationTime = clock.Now;
        var createdVersion = (await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/1.0.0",
            """{"name":"old"}""")).Metadata!.RootElement;
        await Assert.That(createdVersion.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(creationTime);
        await Assert.That(createdVersion.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(creationTime);
        var afterCreation = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        clock.Now = creationTime.AddMinutes(1);
        var versionEditTime = clock.Now;
        var editedVersion = (await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/1.0.0",
            """{"name":"older","isdefault":false}""")).Metadata!.RootElement;
        await Assert.That(editedVersion.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(editedVersion.GetProperty("epoch").GetUInt64())
            .IsEqualTo(createdVersion.GetProperty("epoch").GetUInt64() + 1);
        await Assert.That(editedVersion.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(creationTime);
        await Assert.That(editedVersion.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(versionEditTime);
        var afterVersionEdit = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(afterVersionEdit.GetProperty("epoch").GetUInt64())
            .IsEqualTo(afterCreation.GetProperty("epoch").GetUInt64());
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/2.0.0", """{"name":"newer"}""");
        var initial = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(initial.GetProperty("defaultversionid").GetString()).IsEqualTo("2.0.0");
        await Assert.That(initial.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        if (transition is "clear" or "nonsticky" or "replace")
        {
            await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"1.0.0"}""");
        }
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        var snapshots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var version in new[] { "1.0.0", "2.0.0" })
        {
            var details = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/" + version);
            snapshots.Add(version, StoredAttributes(details.Metadata!.RootElement.GetRawText()));
        }
        var body = transition switch
        {
            "select" => """{"defaultversionid":"1.0.0"}""",
            "clear" => """{"defaultversionid":null}""",
            "nonsticky" => """{"defaultversionid":"1.0.0","defaultversionsticky":false}""",
            "null-and-freeze" => """{"defaultversionid":null,"defaultversionsticky":true}""",
            _ => """{"defaultversionsticky":true}"""
        };
        clock.Now = clock.Now.AddMinutes(1);
        var updated = await Send(engine, transition == "replace" ? RegistryAction.Replace : RegistryAction.Patch,
            "/teams/g/notes/n/meta", body);
        await AssertPointerAsync(engine);
        await AssertPointerAsync(new RegistryEngine(options, store, new PermitPolicy()));
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == updated.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Length).IsEqualTo(1);
        await Assert.That(events[0].GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/3.0.0", """{"name":"latest"}""");
        var afterAddition = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(afterAddition.GetProperty("defaultversionid").GetString()).IsEqualTo(sticky ? selected : "3.0.0");
        await Assert.That(afterAddition.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
        await Assert.That(afterAddition.GetProperty("epoch").GetUInt64())
            .IsEqualTo(before.GetProperty("epoch").GetUInt64() + 2);
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/" +
            (selected == "1.0.0" ? "2.0.0" : "1.0.0"));
        var afterDeletion = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(afterDeletion.GetProperty("defaultversionid").GetString()).IsEqualTo(sticky ? selected : "3.0.0");
        await Assert.That(afterDeletion.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
        await Assert.That(afterDeletion.GetProperty("epoch").GetUInt64())
            .IsEqualTo(afterAddition.GetProperty("epoch").GetUInt64() + 1);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionsticky":null}""");
        var cleared = (await Send(new RegistryEngine(options, store, new PermitPolicy()), RegistryAction.Read,
            "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(cleared.GetProperty("defaultversionid").GetString()).IsEqualTo("3.0.0");
        await Assert.That(cleared.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();

        async Task AssertPointerAsync(RegistryEngine current)
        {
            var meta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(selected);
            await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
            await Assert.That(RegistryNumber.Parse(meta.GetProperty("epoch").GetRawText()).ToBigInteger())
                .IsEqualTo(RegistryNumber.Parse(before.GetProperty("epoch").GetRawText()).ToBigInteger() + 1);
            await Assert.That(meta.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Now);
            await Assert.That(meta.GetProperty("createdat").GetString()).IsEqualTo(before.GetProperty("createdat").GetString());
            var documentMeta = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/meta", null,
                new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement;
            await Assert.That(documentMeta.GetProperty("defaultversionid").GetString()).IsEqualTo(selected);
            await Assert.That(documentMeta.GetProperty("createdat").GetDateTimeOffset())
                .IsEqualTo(initial.GetProperty("createdat").GetDateTimeOffset());
            await Assert.That(documentMeta.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Now);
            await Assert.That(documentMeta.GetProperty("epoch").GetRawText()).IsEqualTo(meta.GetProperty("epoch").GetRawText());
            var resource = (await Send(current, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement;
            await Assert.That(resource.GetProperty("versionid").GetString()).IsEqualTo(selected);
            await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo(selected == "1.0.0" ? "older" : "newer");
            var documentVersion = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions/1.0.0", null,
                new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement;
            await Assert.That(documentVersion.GetProperty("isdefault").GetBoolean()).IsEqualTo(selected == "1.0.0");
            await Assert.That(documentVersion.GetProperty("epoch").GetUInt64())
                .IsEqualTo(editedVersion.GetProperty("epoch").GetUInt64());
            await Assert.That(documentVersion.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(creationTime);
            await Assert.That(documentVersion.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(versionEditTime);
            foreach (var version in new[] { "1.0.0", "2.0.0" })
            {
                var details = (await Send(current, RegistryAction.Read, "/teams/g/notes/n/versions/" + version)).Metadata!.RootElement;
                await Assert.That(details.GetProperty("isdefault").GetBoolean()).IsEqualTo(version == selected);
                await Assert.That(StoredAttributes(details.GetRawText())).IsEqualTo(snapshots[version]);
            }
        }

        static string StoredAttributes(string json)
        {
            var value = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
            value.Remove("isdefault");
            return value.ToJsonString();
        }
    }

    [Test]
    [Arguments("""{"defaultversionsticky":true}""", "v2", true)]
    [Arguments("""{"defaultversionsticky":true,"defaultversionid":null}""", "v3", true)]
    [Arguments("""{"defaultversionsticky":false}""", "v3", false)]
    public async Task DefaultSelectionDistinguishesFreezingThePreviousVersionFromRecalculating(string meta,
        string expected, bool sticky)
    {
        const string resource = "/teams/g/notes/n";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, resource, """{"versionid":"v1"}""");
        await Send(engine, RegistryAction.Post, resource, """{"versionid":"v2"}""");
        var initial = (await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
        await Assert.That(initial.GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        await Assert.That(initial.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();

        await Send(engine, RegistryAction.Patch, resource,
            $$$$"""{"meta":{{{{meta}}}},"versions":{"v3":{}}}""");

        var selected = (await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
        await Assert.That(selected.GetProperty("defaultversionid").GetString()).IsEqualTo(expected);
        await Assert.That(selected.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
        var added = (await Send(engine, RegistryAction.Read, resource + "/versions/v3")).Metadata!.RootElement;
        await Assert.That(added.GetProperty("isdefault").GetBoolean()).IsEqualTo(expected == "v3");
    }

    [Test]
    [Arguments("""{"versionid":"picked","name":"outer","versions":{"other":{"name":"other"}}}""", "picked", "outer", 2)]
    [Arguments("""{"versionid":"picked","name":"outer","versions":{"picked":{"name":"nested"}}}""", "picked", "nested", 1)]
    [Arguments("""{"meta":{"defaultversionid":"picked","defaultversionsticky":true},"name":"outer","versions":{"other":{"name":"other"}}}""", "picked", "outer", 2)]
    [Arguments("""{"meta":{"defaultversionid":"picked","defaultversionsticky":true},"name":"outer","versions":{"picked":{"name":"nested"}}}""", "picked", "nested", 1)]
    [Arguments("""{"meta":{"defaultversionid":"picked"},"name":"outer","versions":{"other":{"name":"other"}}}""", "picked", "outer", 2)]
    [Arguments("""{"name":"outer"}""", "1", "outer", 1)]
    [Arguments("""{"name":"outer","versions":{}}""", "1", "outer", 1)]
    [Arguments("""{"name":"outer","versions":{"picked":{"name":"nested"}}}""", "picked", "nested", 1)]
    public async Task InitialResourceAttributesUseTheSelectedVersionOrYieldToItsNestedEntry(
        string body, string id, string name, int count)
    {
        var engine = Create();
        const string resource = "/teams/g/notes/n";
        var result = await Send(engine, RegistryAction.Replace, resource, body);
        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        var versions = (await Send(engine, RegistryAction.Read, resource + "/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(count);
        await Assert.That(versions.GetProperty(id).GetProperty("name").GetString()).IsEqualTo(name);
        if (count == 2)
        {
            await Assert.That(versions.GetProperty("other").GetProperty("name").GetString()).IsEqualTo("other");
        }
    }

    [Test]
    public async Task DefaultPointerIsCheckedAgainstTheVersionsInTheSameWrite()
    {
        const string resource = "/teams/g/notes/n";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, resource, """{"versionid":"initial"}""");
        var before = (await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, resource, """
            {"meta":{"defaultversionid":"missing"},"versions":{"staged":{"name":"not committed"}}}
            """), "unknown_id");
        await ExpectCode(() => Send(engine, RegistryAction.Read, resource + "/versions/staged"), "not_found");
        await Assert.That((await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);

        await Send(engine, RegistryAction.Patch, resource, """
            {"meta":{"defaultversionid":"staged"},"versions":{"staged":{"name":"committed"}}}
            """);
        var current = (await Send(engine, RegistryAction.Read, resource + "/meta")).Metadata!.RootElement;
        await Assert.That(current.GetProperty("defaultversionid").GetString()).IsEqualTo("staged");
        await Assert.That(current.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
    }

    [Test]
    [Arguments("missing")]
    [Arguments("root")]
    public async Task UnknownDefaultPointerRejectsWithoutChangingMetaVersionsOrEvents(string target)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Root", """{"name":"stored"}""");
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText();
        var version = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/Root")).Metadata!.RootElement.GetRawText();
        foreach (var action in new[] { RegistryAction.Patch, RegistryAction.Replace })
        {
            await ExpectCode(() => Send(engine, action, "/teams/g/notes/n/meta",
                "{\"defaultversionid\":\"" + target + "\",\"defaultversionsticky\":true}"), "unknown_id");
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(meta);
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/Root")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(version);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        }
        var restarted = Create(persistence: store);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(meta);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/versions/Root")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(version);
        await Assert.That((await restarted.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    public async Task ManualAncestryUsesAssignedRootIdentityAndExactCaseReferences()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        var root = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"ancestorid":"request"}""");
        var assigned = root.Metadata!.RootElement.GetProperty("versionid").GetString();
        await Assert.That(assigned).IsNotNullOrEmpty();
        await Assert.That(assigned).IsNotEqualTo("request");
        await Assert.That(root.Metadata.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo(assigned);
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"Root","ancestorid":"Root"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"Child","ancestorid":"Root"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var ancestor in new[] { "root", "missing" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/Child",
                "{\"ancestorid\":\"" + ancestor + "\"}"), "unknown_id");
            await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/Root",
            """{"ancestorid":"Child"}"""), "ancestor_circular_reference");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/Child", """{"name":"updated"}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/Child")).Metadata!.RootElement
            .GetProperty("ancestorid").GetString()).IsEqualTo("Root");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Child", """{"name":"replaced"}""");
        var restarted = Create(persistence: store);
        var retained = (await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/versions/Child")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("ancestorid").GetString()).IsEqualTo("Root");
        await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("replaced");
        var restoredRoot = await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/versions/" + assigned);
        await Assert.That(restoredRoot.Metadata!.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo(assigned);
        var document = (await Send(restarted, RegistryAction.Read, "/teams/g/notes/n", null,
            new("doc", null), new("inline", "versions"))).Metadata!.RootElement.GetProperty("versions");
        await Assert.That(document.GetProperty(assigned!).GetProperty("ancestorid").GetString()).IsEqualTo(assigned);
        await Assert.That(document.GetProperty("Root").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
        await Assert.That(document.GetProperty("Child").GetProperty("ancestorid").GetString()).IsEqualTo("Root");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExplicitAndDeletionRepairedAncestryUpdateEpochAndModifiedTime(bool deleteAncestor)
    {
        var clock = new AncestryClock();
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "ancestry-time",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = clock,
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"notes":{
                  "singular":"note","hasdocument":false,"versionmode":"manual"
                }}}}}
                """))
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Root", """{"ancestorid":"Root"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/Child", """{"ancestorid":"Root"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/Child")).Metadata!.RootElement;
        clock.Now = clock.Now.AddMinutes(1);
        if (deleteAncestor)
        {
            await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/Root");
        }
        else
        {
            await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/Child", """{"ancestorid":"Child"}""");
        }
        var after = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/Child")).Metadata!.RootElement;
        await Assert.That(after.GetProperty("ancestorid").GetString()).IsEqualTo("Child");
        await Assert.That(RegistryNumber.Parse(after.GetProperty("epoch").GetRawText()).ToBigInteger())
            .IsEqualTo(RegistryNumber.Parse(before.GetProperty("epoch").GetRawText()).ToBigInteger() + 1);
        await Assert.That(after.GetProperty("createdat").GetString()).IsEqualTo(before.GetProperty("createdat").GetString());
        await Assert.That(after.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Now);
        var restarted = new RegistryEngine(options, store, new PermitPolicy());
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g/notes/n/versions/Child")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(after.GetRawText());
        await Assert.That((await restarted.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(3);
    }

    [Test]
    public async Task ModifiedAtOrderingReachesAStableAncestryAfterIndirectTimestampTouches()
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "ordering",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = new OrderingClock(),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"notes":{
                  "singular":"note","hasdocument":false,"versionmode":"modifiedat","singleversionroot":true
                }}}}}
                """))
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/a", """{"modifiedat":"2000-01-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/b", """{"modifiedat":"2010-01-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/c", """{"modifiedat":"2020-01-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/a", """{"modifiedat":"2030-01-01T00:00:00Z"}""");
        var meta = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo("c");
        var versions = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Assert.That(versions.GetProperty("a").GetProperty("ancestorid").GetString()).IsEqualTo("a");
        await Assert.That(versions.GetProperty("b").GetProperty("ancestorid").GetString()).IsEqualTo("a");
        await Assert.That(versions.GetProperty("c").GetProperty("ancestorid").GetString()).IsEqualTo("b");
    }

    [Test]
    public async Task TimestampOrderingTreatsEquivalentZeroFractionsAsTies()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"createdat","singleversionroot":true
            }}}}}
            """);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/z", """{"createdat":"2020-01-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/a", """{"createdat":"2020-01-01T00:00:00.0000Z"}""");
        var meta = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo("z");
        var newest = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/z");
        await Assert.That(newest.Metadata!.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo("a");
    }

    [Test]
    public async Task ModifiedAtOrderingUsesCaseInsensitiveVersionIdsForTimestampTies()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"modifiedat","singleversionroot":true
            }}}}}
            """;
        var engine = new RegistryEngine(new()
        {
            RegistryId = "ordering",
            PublicRoot = new Uri("https://registry.example"),
            TimeProvider = new OrderingClock(),
            Model = RegistryModel.Compile(RegistryJson.Parse(model))
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/z",
            """{"modifiedat":"2040-01-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/a",
            """{"modifiedat":"2040-01-01T00:00:00Z"}""");
        var versions = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions")).Metadata!.RootElement;
        await Assert.That(versions.GetProperty("a").GetProperty("ancestorid").GetString()).IsEqualTo("a");
        await Assert.That(versions.GetProperty("z").GetProperty("ancestorid").GetString()).IsEqualTo("a");
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("z");
    }

    [Test]
    public async Task ModelNullResetAndReadonlyCapabilitiesInputFollowRootProcessing()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Patch, "/", """{"capabilities":{"not":"mutable"},"modelsource":null}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo("{}");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams"), "unknown_group_type");
    }

    [Test]
    public async Task CancelledPersistedModelReloadDoesNotPopulateTheModelCache()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        using var cancellation = new CancellationTokenSource();
        var charges = 0;
        var restarted = new RegistryEngine(new()
        {
            RegistryId = "test",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            ModelCompilation = new()
            {
                ChargeWork = _ =>
                {
                    if (++charges == 1) { cancellation.Cancel(); }
                }
            }
        }, store, new PermitPolicy());

        var exception = await Assert.That(async () => await restarted.ExecuteAsync(
            new(RegistryAction.Read, RegistryPath.Parse("/teams/g")), Writer(), cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(exception!.CancellationToken).IsEqualTo(cancellation.Token);
        var cancelledCharges = charges;
        await Assert.That(cancelledCharges).IsGreaterThan(0);

        var read = await Send(restarted, RegistryAction.Read, "/teams/g");
        await Assert.That(read.Metadata!.RootElement.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That(charges).IsGreaterThan(cancelledCharges);
    }

    [Test]
    public async Task EquivalentLocalIncludeAndImportModelsPreserveExistingVersionMetadata()
    {
        const string local = """
            {"groups":{
              "templates":{"singular":"template","resources":{"notes":{"singular":"note","hasdocument":false,
                "attributes":{"color":{"type":"string","enum":["red","blue"]}}}}},
              "teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
                "attributes":{"color":{"type":"string","enum":["red","blue"]}}}}}
            }}
            """;
        const string included = """
            {"groups":{
              "templates":{"singular":"template","resources":{"notes":{"singular":"note","hasdocument":false,
                "attributes":{"color":{"type":"string","enum":["red","blue"]}}}}},
              "teams":{"singular":"team","resources":{"notes":{"$include":"#/groups/templates/resources/notes"}}}
            }}
            """;
        const string imported = """
            {"groups":{
              "templates":{"singular":"template","resources":{"notes":{"singular":"note","hasdocument":false,
                "attributes":{"color":{"type":"string","enum":["red","blue"]}}}}},
              "teams":{"singular":"team","ximportresources":["/templates/notes"]}
            }}
            """;
        var engine = Create(local);
        const string version = "/teams/g/notes/n/versions/v1";
        await Send(engine, RegistryAction.Replace, version, """{"color":"red"}""");
        var before = (await Send(engine, RegistryAction.Read, version)).Metadata!.RootElement.GetRawText();
        foreach (var source in new[] { included, imported, local })
        {
            await Send(engine, RegistryAction.Replace, "/modelsource", source);
            await Assert.That((await Send(engine, RegistryAction.Read, version)).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await ExpectCode(() => Send(engine, RegistryAction.Patch, version, """{"color":"green"}"""),
                "invalid_attribute");
        }
    }

    [Test]
    public async Task PersistedModelFreezesResolvedIncludesWithoutRefetchingOnRestart()
    {
        var resolver = new IncludeResolver();
        const string authored = """{"$include":"https://models.example/model"}""";
        var options = new RegistryEngineOptions
        {
            RegistryId = "frozen",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("{}")),
            ModelCompilation = new() { Resolver = resolver }
        };
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/modelsource", authored);
        var effective = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement;
        await Assert.That(effective.GetProperty("groups").GetProperty("teams").GetProperty("singular").GetString())
            .IsEqualTo("team");
        await Assert.That(effective.GetProperty("attributes").GetProperty("registryid").GetProperty("type").GetString())
            .IsEqualTo("string");
        await Assert.That(effective.TryGetProperty("$include", out _)).IsFalse();
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        resolver.Available = false;
        var restarted = new RegistryEngine(options, store, new PermitPolicy());
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(authored);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(effective.GetRawText());
        await Assert.That(resolver.Calls).IsEqualTo(1);

        resolver.Available = true;
        await Send(restarted, RegistryAction.Replace, "/modelsource", authored);
        await Assert.That(resolver.Calls).IsEqualTo(2);
    }

    [Test]
    [Arguments("createdat", "late", "early")]
    [Arguments("modifiedat", "late", "early")]
    [Arguments("semver", "2.0.0", "1.0.0-rc.1")]
    public async Task VersionOrderingRebuildsAncestry(string mode, string newest, string oldest)
    {
        var model = $$"""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"{{mode}}","singleversionroot":true
            } } } } }
            """;
        var engine = Create(model);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + newest,
            """{"createdat":"2025-06-01T00:00:00Z","modifiedat":"2025-06-01T00:00:00Z"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/" + oldest,
            """{"createdat":"2020-01-01T00:00:00Z","modifiedat":"2020-01-01T00:00:00Z"}""");
        var meta = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta");
        await Assert.That(meta.Metadata!.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo(newest);
        var version = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/" + newest);
        await Assert.That(version.Metadata!.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo(oldest);
    }

    [Test]
    public async Task InvalidAncestryAndMultipleRootsRollBack()
    {
        var engine = Create("""{"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,"singleversionroot":true}}}}}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1"}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2"}""");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/v1", """{"ancestorid":"v2"}"""), "ancestor_circular_reference");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/v2", """{"ancestorid":"v2"}"""), "multiple_roots");
        var version = await Send(engine, RegistryAction.Read, "/teams/g/notes/n/versions/v1");
        await Assert.That(version.Metadata!.RootElement.GetProperty("ancestorid").GetString()).IsEqualTo("v1");
    }

    [Test]
    public async Task ModelReplacementValidatesExistingEntitiesAtomicallyAndSurvivesEngineRestart()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"existing"}""");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", "{}"), "model_compliance_error");
        var replacement = """{"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false},"files":{"singular":"file","maxversions":2}}},"projects":{"singular":"project"}}}""";
        await Send(engine, RegistryAction.Replace, "/modelsource", replacement);
        var restarted = Create(persistence: store);
        var projects = await Send(restarted, RegistryAction.Replace, "/projects/p", """{"name":"new type"}""");
        await Assert.That(projects.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("existing");
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetProperty("groups").TryGetProperty("projects", out _)).IsTrue();
    }

    [Test]
    public async Task EnablingDocumentsCannotLeaveExistingVersionsWithoutDocuments()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","hasdocument":false}}}}}
            """;
        const string replacement = """
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","hasdocument":true}}}}}
            """;
        const string resource = "/teams/g/files/f";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, resource, """{"name":"metadata only"}""");
        var prior = (await Send(engine, RegistryAction.Read, resource)).Metadata!.RootElement.GetRawText();
        using var before = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", replacement), "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await Send(engine, RegistryAction.Read, resource)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(prior);

        await Send(engine, RegistryAction.Delete, resource);
        await Send(engine, RegistryAction.Replace, "/modelsource", replacement);
        await Send(engine, RegistryAction.Replace, resource + "$details", """{"name":"new Document"}""");
        var document = await Send(engine, RegistryAction.Read, resource);
        await Assert.That(document.Document!.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ModelCannotReclassifyAnExternalDocumentUrlAsMetadata()
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file"}}}}}
            """;
        const string replacement = """
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","hasdocument":false,
              "attributes":{"fileurl":"url"}}}}}}
            """;
        const string resource = "/teams/g/files/f";
        const string url = "https://documents.example/item";
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "test",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, resource + "$details",
            """{"fileurl":"https://documents.example/item"}""");
        using var before = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", replacement), "hasdocument_violation");

        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = await Send(engine, RegistryAction.Read, resource);
        await Assert.That(retained.Kind).IsEqualTo(RegistryResultKind.SeeOther);
        await Assert.That(retained.Location!.AbsoluteUri).IsEqualTo(url);

        await Send(engine, RegistryAction.Delete, resource);
        await Send(engine, RegistryAction.Replace, "/modelsource", replacement);
        await Send(engine, RegistryAction.Replace, resource, """{"fileurl":"https://documents.example/item"}""");
        await Send(engine, RegistryAction.Replace, "/modelsource", replacement);
        var metadata = await Send(engine, RegistryAction.Read, resource);
        await Assert.That(metadata.Kind).IsEqualTo(RegistryResultKind.Success);
        await Assert.That(metadata.Metadata!.RootElement.GetProperty("fileurl").GetString()).IsEqualTo(url);
    }

    [Test]
    [Arguments("AAE=")]
    [Arguments("")]
    [Arguments(null)]
    public async Task ModelCannotDisableDocumentsForExistingVersions(string? documentBase64)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","hasdocument":true}}}}}
            """;
        const string replacement = """
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","hasdocument":false}}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", documentBase64 is null
            ? "{}" : """{"filebase64":"BASE64"}""".Replace("BASE64", documentBase64, StringComparison.Ordinal));
        var before = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText();
        var source = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var compiled = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var snapshot = await store.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", replacement), "hasdocument_violation");

        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
        await Assert.That((await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo(source);
        await Assert.That((await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText()).IsEqualTo(compiled);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using var document = (await Send(engine, RegistryAction.Read, "/teams/g/files/f")).Document!.OpenRead();
        using var bytes = new MemoryStream();
        await document.CopyToAsync(bytes);
        await Assert.That(Convert.ToBase64String(bytes.ToArray())).IsEqualTo(documentBase64 ?? "");
    }

    [Test]
    public async Task ServerChosenVersionIdsContinueAfterDeletionAndRespectSetVersionId()
    {
        var engine = Create("""{"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,"setversionid":false}}}}}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        var second = await Send(engine, RegistryAction.Post, "/teams/g/notes/n", "{}", new KeyValuePair<string, string?>("setdefaultversionid", "request"));
        await Assert.That(second.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/2");
        var third = await Send(engine, RegistryAction.Post, "/teams/g/notes/n", "{}");
        await Assert.That(third.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("3");
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"chosen"}"""), "versionid_not_allowed");
    }

    private const string GraphQlApiDocument =
        """{"format":"GraphQL/September2025","contenttype":"text/plain","api":"type Query { find: String }"}""";
    private const string ThriftApiDocument =
        """{"format":"Thrift","contenttype":"text/plain","api":"service Users { string get(1: string id) }"}""";

    [Test]
    public async Task ApiResourceCreationProducesItsOwningApiGroup()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());

        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);

        var registry = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        var group = (await Send(engine, RegistryAction.Read, "/apigroups/g")).Metadata!.RootElement;
        var api = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details")).Metadata!.RootElement;
        await Assert.That(registry.GetProperty("apigroupscount").GetInt32()).IsEqualTo(1);
        await Assert.That(group.GetProperty("apigroupid").GetString()).IsEqualTo("g");
        await Assert.That(group.GetProperty("apiscount").GetInt32()).IsEqualTo(1);
        await Assert.That(api.GetProperty("apiid").GetString()).IsEqualTo("graphql");
        await Assert.That(api.GetProperty("xid").GetString()).IsEqualTo("/apigroups/g/apis/graphql");
        await AssertApiDocumentText(engine, "graphql", "type Query { find: String }");
    }

    [Test]
    [Arguments("""{"api":"type Query { changed: String }","apibase64":"dHlwZQ=="}""")]
    [Arguments("""{"api":"type Query { changed: String }","apiurl":"https://documents.example/api"}""")]
    [Arguments("""{"apibase64":"dHlwZQ==","apiurl":"https://documents.example/api"}""")]
    [Arguments("""{"api":"type Query { changed: String }","apibase64":"dHlwZQ==","apiurl":"https://documents.example/api"}""")]
    public async Task ApiDocumentAlternativesRejectMultipleInputsWithoutChangingState(string conflict)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(source.RootElement.GetRawText(), persistence: persistence);
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);
        using var before = await persistence.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/apigroups/g/apis/graphql$details",
            conflict), "one_resource");

        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var details = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details")).Metadata!.RootElement;
        await Assert.That(details.GetProperty("format").GetString()).IsEqualTo("GraphQL/September2025");
        await AssertApiDocumentText(engine, "graphql", "type Query { find: String }");
    }

    [Test]
    [Arguments("application/json", "OpenAPI/3.1", """{"looks":"json"}""", "api")]
    [Arguments("application/vnd.oai.openapi+json", "OpenAPI/3.1", """{"looks":"json"}""", "api")]
    [Arguments("application/graphql", "GraphQL/September2025", "type Query { find: String }", "api")]
    [Arguments("text/vnd.example+json", "OpenAPI/3.1", """{"looks":"json"}""", "apibase64")]
    [Arguments("application/octet-stream", "gRPC", null, "apibase64")]
    [Arguments("application/octet-stream", "gRPC/descriptor-set", null, "apibase64")]
    public async Task ApiInlineDocumentRepresentationUsesEffectiveMediaMappings(
        string contentType, string format, string? documentText, string expectedAttribute)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        var bytes = format == "gRPC/descriptor-set"
            ? Convert.FromHexString(
                "0A670A0C73616D706C652E70726F746F120673616D706C6522090A0752657175657374220A0A08526573706F6E7365" +
                "32300A044563686F12280A03476574120F2E73616D706C652E526571756573741A102E73616D706C652E526573706F6E7365620670726F746F33")
            : documentText is null ? new byte[] { 0, 1, 255 } : System.Text.Encoding.UTF8.GetBytes(documentText);
        using var input = new MemoryStream(bytes, writable: false);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/apigroups/g/apis/example"))
        {
            Metadata = RegistryJson.Parse("{\"format\":\"" + format + "\"}"),
            Document = input,
            ContentType = contentType
        }, Writer());

        var details = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/example$details",
            null, new KeyValuePair<string, string?>("inline", "api"))).Metadata!.RootElement;
        await Assert.That(details.GetProperty("contenttype").GetString()).IsEqualTo(contentType);
        await Assert.That(details.TryGetProperty("apiurl", out _)).IsFalse();
        var inline = details.GetProperty(expectedAttribute);
        if (expectedAttribute == "apibase64")
        {
            await Assert.That(inline.GetString()).IsEqualTo(Convert.ToBase64String(bytes));
            await Assert.That(details.TryGetProperty("api", out _)).IsFalse();
        }
        else
        {
            await Assert.That(details.TryGetProperty("apibase64", out _)).IsFalse();
            if (contentType.Contains("json", StringComparison.Ordinal))
            {
                await Assert.That(inline.GetProperty("looks").GetString()).IsEqualTo("json");
            }
            else
            {
                await Assert.That(inline.GetString()).IsEqualTo(documentText);
            }
        }

        using var stored = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/example")).Document!.OpenRead();
        using var storedBytes = new MemoryStream();
        await stored.CopyToAsync(storedBytes);
        await Assert.That(Convert.ToBase64String(storedBytes.ToArray())).IsEqualTo(Convert.ToBase64String(bytes));
    }

    [Test]
    public async Task ApiExternalDocumentUrlIsAuthorizedSeparatelyFromResourceIdentity()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var model = RegistryModel.Compile(RegistryJson.Parse(source.RootElement.GetRawText()));
        const string input = """
            {"format":"OpenAPI/3.1","apiurl":"https://documents.example/api"}
            """;
        await ExpectCode(() => Send(Create(source.RootElement.GetRawText()), RegistryAction.Replace,
            "/apigroups/g/apis/external$details", input), "document_reference_policy_required");

        var policy = new ValidationIntegrationTests.ReferencePolicy();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-references",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = model,
            DocumentReferencePolicy = policy,
            AllowAnonymousReads = true
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/external$details", input);

        var details = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/external$details")).Metadata!.RootElement;
        await Assert.That(details.GetProperty("apiurl").GetString()).IsEqualTo("https://documents.example/api");
        await Assert.That(details.TryGetProperty("api", out _)).IsFalse();
        await Assert.That(details.TryGetProperty("apibase64", out _)).IsFalse();
        await Assert.That(details.GetProperty("self").GetString())
            .IsEqualTo("https://registry.example/catalog/apigroups/g/apis/external$details");
        var document = await Send(engine, RegistryAction.Read, "/apigroups/g/apis/external");
        await Assert.That(document.Kind).IsEqualTo(RegistryResultKind.SeeOther);
        await Assert.That(document.Location!.AbsoluteUri).IsEqualTo("https://documents.example/api");
        await Assert.That(document.Document).IsNull();
        await Assert.That(policy.Calls).IsEqualTo(2);
    }

    [Test]
    public async Task ApiUnconfiguredValidationReportsUncheckedAndClearsAbsentCompatibility()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(capabilities.GetProperty("formats").GetArrayLength()).IsEqualTo(0);
        await Assert.That(capabilities.GetProperty("compatibilities").EnumerateObject().Count()).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);

        await AssertUncheckedAsync(expectCompatibility: false);
        await Send(engine, RegistryAction.Patch, "/apigroups/g/apis/graphql/meta",
            """{"compatibility":"backward"}""");
        await AssertUncheckedAsync(expectCompatibility: true);
        await Send(engine, RegistryAction.Patch, "/apigroups/g/apis/graphql/meta", """{"compatibility":null}""");
        await AssertUncheckedAsync(expectCompatibility: false);
        await AssertApiDocumentText(engine, "graphql", "type Query { find: String }");

        async Task AssertUncheckedAsync(bool expectCompatibility)
        {
            var details = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details"))
                .Metadata!.RootElement;
            await Assert.That(details.GetProperty("formatvalidated").GetBoolean()).IsFalse();
            await Assert.That(details.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
            await Assert.That(details.TryGetProperty("compatibilityvalidated", out var compatibility))
                .IsEqualTo(expectCompatibility);
            await Assert.That(details.TryGetProperty("compatibilityvalidatedreason", out var reason))
                .IsEqualTo(expectCompatibility);
            if (expectCompatibility)
            {
                await Assert.That(compatibility.GetBoolean()).IsFalse();
                await Assert.That(reason.GetString()).IsNotNullOrEmpty();
            }
        }
    }

    [Test]
    [Arguments("text/plain", "$version: \"2\"\nnamespace example\noperation Read {}")]
    [Arguments("application/json", """{"smithy":"2.0","shapes":{"example#Read":{"type":"operation"}}}""")]
    public async Task ApiSmithyPublicationValidatesUsingItsDeclaredRepresentation(string contentType, string protocol)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        const string format = "Smithy/2.0";
        const string api = "/apigroups/g/apis/smithy";
        var adapter = new BuiltInRegistryResourceValidator(new()
        {
            ResolveReference = (_, _) => throw new InvalidOperationException("Smithy does not fetch shape IDs.")
        });
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-smithy-validation",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(source.RootElement.GetRawText())),
            ResourceValidator = adapter
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var bytes = System.Text.Encoding.UTF8.GetBytes(protocol);
        var result = await Send(engine, RegistryAction.Replace, api + "$details", $$"""
            {"versionid":"v1","format":"{{format}}","contenttype":"{{contentType}}",
             "apibase64":"{{Convert.ToBase64String(bytes)}}"}
            """);

        await Assert.That(adapter.Formats.Contains(format)).IsTrue();
        await Assert.That(adapter.Compatibilities.ContainsKey(format)).IsFalse();
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var stored = (await Send(engine, RegistryAction.Read, api)).Document!.OpenRead();
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy);
        await Assert.That(copy.ToArray().SequenceEqual(bytes)).IsTrue();
    }

    [Test]
    [Arguments("password", false)]
    [Arguments("accessToken", true)]
    [Arguments("privateKey", false)]
    public async Task ApiPublisherCanRejectEmbeddedCredentialsBeforeCommit(string field, bool validate)
    {
        var store = new InMemoryRegistryPersistence();
        var inspected = new List<string>();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-policy",
            PublicRoot = new Uri("https://registry.example"),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            ResourceValidator = validate ? new BuiltInRegistryResourceValidator { EnableHttpApi = true } : null,
            ApproveApiDocument = (path, candidate, token) =>
            {
                token.ThrowIfCancellationRequested();
                inspected.Add(path.ToXid());
                using var stream = candidate.Document.OpenRead();
                using var document = System.Text.Json.JsonDocument.Parse(stream);
                var scheme = document.RootElement.GetProperty("components").GetProperty("securitySchemes").GetProperty("Auth");
                return scheme.EnumerateObject().All(member => member.Name is "type" or "scheme");
            }
        }, store, new PermitPolicy());
        const string path = "/apigroups/g/apis/plant";
        const string description = """
            {"openapi":"3.1.0","info":{"title":"Plant","version":"1"},"paths":{},
             "components":{"securitySchemes":{"Auth":{"type":"http","scheme":"bearer"}}}}
            """;
        static string Details(string version, string value) => $$"""
            {"versionid":"{{version}}","format":"OpenAPI/3.1","contenttype":"application/json",
             "apibase64":"{{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value))}}"}
            """;
        await Send(engine, RegistryAction.Replace, path + "$details", Details("v1", description));
        using var before = await store.ReadSnapshotAsync();
        var rejected = description.Replace("\"bearer\"", $"\"bearer\",\"x-{field}\":\"fixture\"", StringComparison.Ordinal);
        await ExpectCode(() => Send(engine, RegistryAction.Post, path + "$details", Details("v2", rejected)), "forbidden");
        await Assert.That(inspected.Contains(path + "/versions/v2", StringComparer.Ordinal)).IsTrue();
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await ExpectCode(() => Send(engine, RegistryAction.Read, path + "/versions/v2"), "not_found");
    }

    [Test]
    [Arguments("OpenAPI/3.0", "application/json",
        """{"openapi":"3.0.3","info":{"title":"Plant","version":"1"},"paths":{"/read":{"get":{"responses":{"200":{"description":"OK"}}}}}}""",
        "\"description\":\"OK\"", "\"description\":false")]
    [Arguments("OpenAPI/3.1", "application/json",
        """{"openapi":"3.1.0","info":{"title":"Plant","version":"1"},"paths":{"/read":{"get":{"responses":{"200":{"description":"OK"}}}}}}""",
        "\"description\":\"OK\"", "\"description\":false")]
    [Arguments("Swagger/2.0", "application/json",
        """{"swagger":"2.0","info":{"title":"Plant","version":"1"},"paths":{"/read":{"get":{"responses":{"200":{"description":"OK"}}}}}}""",
        "\"description\":\"OK\"", "\"description\":false")]
    [Arguments("OpenRPC/1.4", "application/json",
        """{"openrpc":"1.4.0","info":{"title":"Plant","version":"1"},"methods":[{"name":"Read","params":[]}]}""",
        "\"params\":[]", "\"params\":{}")]
    [Arguments("WSDL/1.1", "application/xml",
        """<definitions xmlns="http://schemas.xmlsoap.org/wsdl/" xmlns:t="urn:plant" targetNamespace="urn:plant"><message name="Input"/><portType name="Port"><operation name="Read"><input message="t:Input"/></operation></portType></definitions>""",
        "t:Input", "t:Missing")]
    [Arguments("WSDL/2.0", "application/wsdl+xml",
        """<description xmlns="http://www.w3.org/ns/wsdl" targetNamespace="urn:plant"><interface name="Port"><operation name="Read"><input element="#none"/><output element="#any"/></operation></interface></description>""",
        "#any", "#invalid")]
    [Arguments("GraphQL/September2025", "application/graphql", "type Query { read: String }", "String", "Missing")]
    [Arguments("Thrift", "text/plain", "service Plant { string read() }", "string", "Missing")]
    [Arguments("Smithy/2.0", "application/json",
        """{"smithy":"2.0","shapes":{"plant#Read":{"type":"operation"}}}""", "operation", "unknown")]
    public async Task ApiProfileViolationsLeaveTheValidatedVersionAndEventsUnchanged(
        string format, string contentType, string document, string valid, string invalid)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-validation",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(source.RootElement.GetRawText())),
            ResourceValidator = new BuiltInRegistryResourceValidator
            {
                EnableHttpApi = true, EnableOpenRpc = true, EnableWsdl = true, EnableThrift = true
            }
        }, store, new PermitPolicy());
        const string path = "/apigroups/g/apis/plant";
        string Details(string version, string text) => $$"""
            {"versionid":"{{version}}","format":"{{format}}","contenttype":"{{contentType}}",
             "apibase64":"{{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text))}}"}
            """;
        var first = await Send(engine, RegistryAction.Replace, path + "$details", Details("v1", document));
        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Post, path + "$details",
            Details("v2", document.Replace(valid, invalid, StringComparison.Ordinal))), "format_violation");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await ExpectCode(() => Send(engine, RegistryAction.Read, path + "/versions/v2"), "not_found");
        var retained = await Send(engine, RegistryAction.Read, path + "$details");
        await Assert.That(retained.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(retained.Metadata.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task ApiAvroProtocolRejectsAnInvalidVersionWithoutChangingThePublishedDocument()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-avro-validation",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(source.RootElement.GetRawText())),
            ResourceValidator = new BuiltInRegistryResourceValidator()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        const string api = "/apigroups/g/apis/receipts";
        const string protocol = """
            {"protocol":"Receipts","types":[{"type":"record","name":"Receipt","fields":[]}],
             "messages":{"Get":{"request":[],"response":"Receipt"}}}
            """;
        static string Details(string version, string text) => $$"""
            {"versionid":"{{version}}","format":"AvroProtocol/1.12.0","contenttype":"application/json",
             "apibase64":"{{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text))}}"}
            """;

        var first = await Send(engine, RegistryAction.Replace, api + "$details", Details("v1", protocol));
        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await ExpectCode(() => Send(engine, RegistryAction.Post, api + "$details",
            Details("v2", protocol.Replace("\"response\":\"Receipt\"", "\"response\":\"Missing\"", StringComparison.Ordinal))),
            "format_violation");
        var current = await Send(engine, RegistryAction.Read, api);
        using var stored = current.Document!.OpenRead();
        using var copy = new MemoryStream();
        await stored.CopyToAsync(copy);
        await Assert.That(copy.ToArray().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(protocol))).IsTrue();
    }

    [Test]
    public async Task ApiGrpcDescriptorValidationUsesPerVersionPolicyAndRetainsBinaryDocuments()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var document = Convert.FromHexString(
            "0A740A0C73616D706C652E70726F746F120673616D706C6522090A0752657175657374220A0A08526573706F6E7365" +
            "32300A044563686F12280A03476574120F2E73616D706C652E526571756573741A102E73616D706C652E526573706F6E7365620670726F746F33" +
            "1A0B74797065732E70726F746F");
        var dependency = Convert.FromHexString("0A150A0B74797065732E70726F746F620670726F746F33");
        var calls = new List<(string Version, string Name)>();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-descriptor-validation",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(source.RootElement.GetRawText())),
            ResourceValidator = new BuiltInRegistryResourceValidator(
                new() { ResolveReference = (_, _) => throw new InvalidOperationException("Unexpected URI resolver call.") },
                getProtobufSourceTree: null, getDescriptorResolver: version =>
                    version.VersionId == "v1" ? (name, _) =>
                    {
                        calls.Add((version.VersionId, name));
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(dependency);
                    }
                : null)
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var encoded = Convert.ToBase64String(document);
        const string api = "/apigroups/g/apis/grpc";
        string Details(string version) => $$"""
            {"versionid":"{{version}}","format":"gRPC/descriptor-set","contenttype":"application/octet-stream","apibase64":"{{encoded}}"}
            """;

        var first = await Send(engine, RegistryAction.Replace, api + "$details", Details("v1"));
        await Assert.That(calls.SequenceEqual([("v1", "types.proto")])).IsTrue();
        var second = await Send(engine, RegistryAction.Post, api + "$details", Details("v2"));

        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(second.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(second.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()!).Contains("reference.unresolved");
        await Assert.That(calls.SequenceEqual([("v1", "types.proto"), ("v1", "types.proto")])).IsTrue();
        foreach (var version in new[] { "v1", "v2" })
        {
            using var stored = (await Send(engine, RegistryAction.Read, api + "/versions/" + version)).Document!.OpenRead();
            using var copy = new MemoryStream();
            await stored.CopyToAsync(copy);
            await Assert.That(copy.ToArray().SequenceEqual(document)).IsTrue();
        }

        var before = (await Send(engine, RegistryAction.Read, api + "$details")).Metadata!.RootElement.GetRawText();
        await ExpectCode(() => Send(engine, RegistryAction.Post, api + "$details",
            """{"versionid":"invalid","format":"gRPC/descriptor-set","contenttype":"application/octet-stream","apibase64":"CgI="}"""),
            "format_violation");
        var after = (await Send(engine, RegistryAction.Read, api + "$details")).Metadata!.RootElement.GetRawText();
        await Assert.That(after).IsEqualTo(before);
        await ExpectCode(() => Send(engine, RegistryAction.Read, api + "/versions/invalid$details"), "not_found");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
    }

    [Test]
    [Arguments("backward", "rpc Get(Other) returns (Reply);")]
    [Arguments("forward", "rpc Get(Request) returns (Other);")]
    [Arguments("full", "rpc Rename(Request) returns (Reply);")]
    [Arguments("backward_transitive", "rpc Get(stream Request) returns (Reply);")]
    [Arguments("forward_transitive", "rpc Get(Request) returns (stream Reply);")]
    [Arguments("full_transitive", "rpc Get(stream Request) returns (stream Reply);")]
    public async Task ApiGrpcModesDoNotCertifyChangedServiceContracts(string mode, string changed)
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-compatibility",
            PublicRoot = new("https://registry.example"),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Api),
            ResourceValidator = new BuiltInRegistryResourceValidator()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        var modes = capabilities.GetProperty("compatibilities").GetProperty("gRPC/proto3");
        await Assert.That(modes.EnumerateArray().Any(item => item.GetString() == mode)).IsTrue();
        const string path = "/apigroups/g/apis/grpc$details";
        const string original = "rpc Get(Request) returns (Reply);";
        string Metadata(string id, string method)
        {
            var source = "syntax='proto3'; package p; message Request {} message Reply {} message Other {} " +
                "service Lookup { " + method + " }";
            var bytes = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(source));
            var policy = id == "v1" ? ",\"meta\":{\"compatibility\":\"" + mode + "\"}" : "";
            return $$$"""
                {"versionid":"{{{id}}}","format":"gRPC/proto3","contenttype":"text/plain","apibase64":"{{{bytes}}}"{{{policy}}}}
                """;
        }
        await Send(engine, RegistryAction.Replace, path, Metadata("v1", original));
        var same = await Send(engine, RegistryAction.Post, path, Metadata("v2", original));
        await Assert.That(same.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var next = await Send(engine, RegistryAction.Post, path, Metadata("v3", changed));
        await Assert.That(next.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!)
            .Contains("compatibility.policy");
        var repeated = await Send(engine, RegistryAction.Post, path, Metadata("v4", changed));
        await Assert.That(repeated.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean())
            .IsEqualTo(!mode.EndsWith("_transitive", StringComparison.Ordinal));
    }

    [Test]
    public async Task ApiGrpcCompatibilityDoesNotEquateMutableImportedContracts()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        const string document = """
            syntax = "proto3";
            import "types.proto";
            service S { rpc Get(p.Request) returns (p.Response); }
            """;
        const string originalDependency =
            "syntax='proto3'; package p; message Request { string value = 1; } message Response {}";
        const string changedDependency =
            "syntax='proto3'; package p; message Request { int32 value = 1; } message Response {}";
        var dependency = originalDependency;
        var supplied = new List<string>();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "api-compatibility",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(source.RootElement.GetRawText())),
            ResourceValidator = new BuiltInRegistryResourceValidator(new()
            {
                DocumentUri = new Uri("https://schemas.example/api.proto"),
                ResolveReference = (reference, _) =>
                {
                    if (reference != "https://schemas.example/types.proto")
                    {
                        throw new InvalidOperationException("Unexpected dependency identity.");
                    }

                    supplied.Add(dependency);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(System.Text.Encoding.UTF8.GetBytes(dependency));
                }
            })
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(document));
        string Metadata(string version, bool first) =>
            "{\"versionid\":\"" + version + "\",\"format\":\"gRPC/proto3\",\"contenttype\":\"text/plain\"," +
            "\"apibase64\":\"" + encoded + "\"" + (first ? ",\"meta\":{\"compatibility\":\"full\"}" : "") + "}";

        var first = await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/grpc$details", Metadata("v1", true));
        await Assert.That(first.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(first.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await Assert.That(first.Metadata.RootElement.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        dependency = changedDependency;
        var next = await Send(engine, RegistryAction.Post, "/apigroups/g/apis/grpc$details", Metadata("v2", false));

        await Assert.That(next.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(next.Metadata.RootElement.GetProperty("compatibilityvalidatedreason").GetString()!)
            .Contains("compatibility.dependencies");
        await Assert.That(supplied.Contains(originalDependency)).IsTrue();
        await Assert.That(supplied.Contains(changedDependency)).IsTrue();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
        foreach (var version in new[] { "v1", "v2" })
        {
            using var bytes = (await Send(engine, RegistryAction.Read,
                "/apigroups/g/apis/grpc/versions/" + version)).Document!.OpenRead();
            using var reader = new StreamReader(bytes, System.Text.Encoding.UTF8);
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(document);
        }

        await Send(engine, RegistryAction.Patch, "/apigroups/g/apis/grpc/meta", """{"compatibility":null}""");
        foreach (var version in new[] { "v1", "v2" })
        {
            var retained = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/grpc/versions/" + version + "$details"))
                .Metadata!.RootElement;
            await Assert.That(retained.GetProperty("formatvalidated").GetBoolean()).IsTrue();
            await Assert.That(retained.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
            await Assert.That(retained.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        }
    }

    [Test]
    public async Task ApiVersionIdsUseCoreGenerationAndSkipExistingValues()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var model = source.RootElement.GetRawText();
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence: persistence);
        await Send(engine, RegistryAction.Replace, "/apigroups/g", "{}");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details",
            """{"versionid":"1","format":"GraphQL/September2025","contenttype":"text/plain","api":"type Query { find: String }"}""");

        var second = await Send(engine, RegistryAction.Post, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);
        await Assert.That(second.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Send(engine, RegistryAction.Delete, "/apigroups/g/apis/graphql/versions/2$details");
        engine = Create(model, persistence: persistence);
        var retained = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("versionid").GetString()).IsEqualTo("1");
        var third = await Send(engine, RegistryAction.Post, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);

        await Assert.That(third.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("3");
        var current = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details")).Metadata!.RootElement;
        await Assert.That(current.GetProperty("versionid").GetString()).IsEqualTo("3");
        var versions = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["1", "3"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false, """{"format":"Open API/3"}""")]
    [Arguments(true, """{"format":"Open API/3"}""")]
    [Arguments(false, """{"format":"OpenAPI/"}""")]
    [Arguments(true, """{"format":"OpenAPI/"}""")]
    public async Task ApiGroupRejectsInvalidFormatWithoutResourcesOnCreationOrUpdate(bool existing, string metadata)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(source.RootElement.GetRawText(), persistence: persistence);
        if (existing)
        {
            await Send(engine, RegistryAction.Replace, "/apigroups/g", """{"format":"OpenAPI/3"}""");
        }
        using var before = await persistence.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var action = existing ? RegistryAction.Patch : RegistryAction.Replace;

        await ExpectCode(() => Send(engine, action, "/apigroups/g", metadata), "invalid_attribute");

        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        if (existing)
        {
            var retained = (await Send(engine, RegistryAction.Read, "/apigroups/g")).Metadata!.RootElement;
            await Assert.That(retained.GetProperty("format").GetString()).IsEqualTo("OpenAPI/3");
            await Assert.That(retained.GetProperty("apiscount").GetInt32()).IsEqualTo(0);
        }
        else
        {
            await ExpectCode(() => Send(engine, RegistryAction.Read, "/apigroups/g"), "not_found");
        }

        await Send(engine, action, "/apigroups/g", """{"format":"OpenAPI/3.1"}""");
        var accepted = (await Send(engine, RegistryAction.Read, "/apigroups/g")).Metadata!.RootElement;
        await Assert.That(accepted.GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(accepted.GetProperty("apiscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task ApiGroupWithoutFormatAcceptsDistinctResourceDocuments()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", "{}");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/thrift$details", ThriftApiDocument);

        var group = (await Send(engine, RegistryAction.Read, "/apigroups/g")).Metadata!.RootElement;
        await Assert.That(group.TryGetProperty("format", out _)).IsFalse();
        await Assert.That(group.GetProperty("apiscount").GetInt32()).IsEqualTo(2);
        var graphql = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details")).Metadata!.RootElement;
        var thrift = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/thrift$details")).Metadata!.RootElement;
        await Assert.That(graphql.GetProperty("format").GetString()).IsEqualTo("GraphQL/September2025");
        await Assert.That(thrift.GetProperty("format").GetString()).IsEqualTo("Thrift");
        await AssertApiDocumentText(engine, "graphql", "type Query { find: String }");
        await AssertApiDocumentText(engine, "thrift", "service Users { string get(1: string id) }");
    }

    [Test]
    public async Task ApiGroupCannotAddAFormatThatConflictsWithExistingResources()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(source.RootElement.GetRawText(), persistence: persistence);
        await Send(engine, RegistryAction.Replace, "/apigroups/g", "{}");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/thrift$details", ThriftApiDocument);
        using var before = await persistence.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/apigroups/g",
            """{"format":"GraphQL/September2025"}"""), "constraint_failure");

        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var group = (await Send(engine, RegistryAction.Read, "/apigroups/g")).Metadata!.RootElement;
        await Assert.That(group.TryGetProperty("format", out _)).IsFalse();
        await Assert.That(group.GetProperty("apiscount").GetInt32()).IsEqualTo(2);
        await Assert.That((await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details"))
            .Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("GraphQL/September2025");
        await Assert.That((await Send(engine, RegistryAction.Read, "/apigroups/g/apis/thrift$details"))
            .Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("Thrift");
        await AssertApiDocumentText(engine, "graphql", "type Query { find: String }");
        await AssertApiDocumentText(engine, "thrift", "service Users { string get(1: string id) }");
    }

    [Test]
    public async Task RemovingApiGroupFormatAllowsAnotherResourceFormat()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", """{"format":"GraphQL/September2025"}""");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/graphql$details", GraphQlApiDocument);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/apigroups/g/apis/thrift$details",
            ThriftApiDocument), "constraint_failure");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/apigroups/g/apis/thrift"), "not_found");

        await Send(engine, RegistryAction.Patch, "/apigroups/g", """{"format":null}""");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/thrift$details", ThriftApiDocument);

        var group = (await Send(engine, RegistryAction.Read, "/apigroups/g")).Metadata!.RootElement;
        await Assert.That(group.TryGetProperty("format", out _)).IsFalse();
        await Assert.That(group.GetProperty("apiscount").GetInt32()).IsEqualTo(2);
        await Assert.That((await Send(engine, RegistryAction.Read, "/apigroups/g/apis/graphql$details"))
            .Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("GraphQL/September2025");
        await Assert.That((await Send(engine, RegistryAction.Read, "/apigroups/g/apis/thrift$details"))
            .Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("Thrift");
        await AssertApiDocumentText(engine, "graphql", "type Query { find: String }");
        await AssertApiDocumentText(engine, "thrift", "service Users { string get(1: string id) }");
    }

    [Test]
    public async Task ApiGroupFormatConstrainsExistingAliasesCaseInsensitively()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(source.RootElement.GetRawText(), persistence: persistence);
        await Send(engine, RegistryAction.Replace, "/apigroups/source", "{}");
        await Send(engine, RegistryAction.Replace, "/apigroups/source/apis/graphql$details", GraphQlApiDocument);
        await Send(engine, RegistryAction.Replace, "/apigroups/restricted", """{"format":"graphql/september2025"}""");
        await Send(engine, RegistryAction.Replace, "/apigroups/restricted/apis/alias$details",
            """{"meta":{"xref":"/apigroups/source/apis/graphql"}}""");
        using var before = await persistence.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/apigroups/restricted",
            """{"format":"Thrift"}"""), "constraint_failure");

        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That((await Send(engine, RegistryAction.Read, "/apigroups/restricted")).Metadata!.RootElement
            .GetProperty("format").GetString()).IsEqualTo("graphql/september2025");
        var alias = (await Send(engine, RegistryAction.Read, "/apigroups/restricted/apis/alias$details")).Metadata!.RootElement;
        await Assert.That(alias.GetProperty("format").GetString()).IsEqualTo("GraphQL/September2025");
        var meta = (await Send(engine, RegistryAction.Read, "/apigroups/restricted/apis/alias/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("xref").GetString())
            .IsEqualTo("/apigroups/source/apis/graphql");
    }

    private static async Task AssertApiDocumentText(RegistryEngine engine, string id, string expected)
    {
        using var stream = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/" + id)).Document!.OpenRead();
        using var reader = new StreamReader(stream);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(expected);
    }

    [Test]
    public async Task ApiGroupAndVersionFormatsMatchCaseInsensitively()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", """{"format":"OpenAPI/3.1"}""");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/a", """{"format":"OpenAPI/3.1"}""");

        var second = await Send(engine, RegistryAction.Post, "/apigroups/g/apis/a",
            """{"versionid":"v2","format":"openapi/3.1"}""");

        await Assert.That(second.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("v2");
    }

    [Test]
    public async Task ApiVersionFormatCaseOnlyAndExactValuesAreAcceptedByOrdinaryMutation()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", """{"format":"OpenAPI/3.1"}""");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/a", """{"versionid":"v1","format":"OpenAPI/3.1"}""");
        await Send(engine, RegistryAction.Post, "/apigroups/g/apis/a",
            """{"versionid":"v2","format":"openapi/3.1"}""");
        await Send(engine, RegistryAction.Post, "/apigroups/g/apis/a",
            """{"versionid":"v3","format":"OpenAPI/3.1"}""");

        var versions = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/a/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(versions.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo("openapi/3.1");
        await Assert.That(versions.GetProperty("v3").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
    }

    [Test]
    [Arguments("OpenAPI/3.1", true)]
    [Arguments("openapi/3.1", true)]
    [Arguments("OpenAPI/3.0", false)]
    [Arguments("AsyncAPI/3.1", false)]
    public async Task ApiSuccessorModelAndCoreAgreeOnVersionFormats(string secondFormat, bool equal)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Conformance", "Successors", "pr715-e86c3b4c",
            "workingdrafts", "models", "api", "model.json");
        var source = await File.ReadAllTextAsync(path);
        var model = RegistryModel.Compile(RegistryJson.Parse(source));
        var group = model.Groups["apigroups"];
        var resource = group.Resources["apis"];
        var first = System.Text.Json.Nodes.JsonValue.Create("OpenAPI/3.1");
        var second = System.Text.Json.Nodes.JsonValue.Create(secondFormat);
        await Assert.That(group.Constraints.ContainsKey("apis.format")).IsTrue();
        await Assert.That(resource.Attributes["format"].MatchVersions).IsTrue();
        await Assert.That(RegistryMetadataValidator.ApiVersionFormatsEqual(first, second)).IsEqualTo(equal);
        await Assert.That(RegistryMetadataValidator.MatchVersionsEqual(resource, ["format"],
            RegistryValueType.String, first, second)).IsEqualTo(equal);
    }

    [Test]
    [Arguments(false, null, null, true)]
    [Arguments(false, "alpha", "beta", true)]
    [Arguments(false, null, "alpha", true)]
    [Arguments(false, "alpha", null, true)]
    [Arguments(true, null, null, true)]
    [Arguments(true, "alpha", "alpha", true)]
    [Arguments(true, "alpha", "ALPHA", true)]
    [Arguments(true, "Straße", "STRASSE", true)]
    [Arguments(true, "é", "e\u0301", false)]
    [Arguments(true, "alpha", "beta", false)]
    public async Task ApiNamedResourceOutsideApiGroupUsesOnlyModelVersionMatching(
        bool matchVersions, string? firstFormat, string? secondFormat, bool accepted)
    {
        const string model = """
            {"groups":{"sets":{"singular":"set","resources":{"apis":{
              "singular":"api","hasdocument":false,
              "attributes":{"format":{"type":"string","matchversions":MATCH}}
            }}}}}
            """;
        var engine = Create(model.Replace("MATCH", matchVersions ? "true" : "false", StringComparison.Ordinal));
        await Send(engine, RegistryAction.Replace, "/sets/g", "{}");
        await Send(engine, RegistryAction.Replace, "/sets/g/apis/a/versions/v1", Metadata(firstFormat));
        if (accepted)
        {
            await Send(engine, RegistryAction.Replace, "/sets/g/apis/a/versions/v2", Metadata(secondFormat));
        }
        else
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/sets/g/apis/a/versions/v2",
                Metadata(secondFormat)), "mismatched_version_attribute");
        }

        var versions = (await Send(engine, RegistryAction.Read, "/sets/g/apis/a/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(accepted ? 2 : 1);
        var v1 = versions.GetProperty("v1");
        await Assert.That(v1.TryGetProperty("format", out var first)).IsEqualTo(firstFormat is not null);
        if (firstFormat is not null) { await Assert.That(first.GetString()).IsEqualTo(firstFormat); }
        await Assert.That(versions.TryGetProperty("v2", out var v2)).IsEqualTo(accepted);
        if (accepted)
        {
            await Assert.That(v2.TryGetProperty("format", out var second)).IsEqualTo(secondFormat is not null);
            if (secondFormat is not null) { await Assert.That(second.GetString()).IsEqualTo(secondFormat); }
        }

        static string Metadata(string? format) => format is null
            ? "{}"
            : new System.Text.Json.Nodes.JsonObject { ["format"] = format }.ToJsonString();
    }

    [Test]
    [Arguments("apigroup")]
    [Arguments("set")]
    public async Task GroupFormatEqualsConstraintIgnoresCaseButPreservesSpelling(string groupSingular)
    {
        const string model = """
            {"groups":{"teams":{"singular":"GROUP","attributes":{"format":"string"},
              "constraints":{"schemas.format":{"equals":"format"}},
              "resources":{"schemas":{"singular":"api","hasdocument":false,
                "attributes":{"format":{"type":"string"}}}}}}}
            """;
        var engine = Create(model.Replace("GROUP", groupSingular, StringComparison.Ordinal));
        await Send(engine, RegistryAction.Replace, "/teams/g", """{"format":"OpenAPI/3.1"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/schemas/a/versions/v1",
            """{"format":"OpenAPI/3.1"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/schemas/a/versions/v2",
            """{"format":"openapi/3.1"}""");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g/schemas/a/versions/v3",
            """{"format":"openapi/3.0"}"""), "constraint_failure");

        var versions = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/a/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(versions.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo("openapi/3.1");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ImportedApiResourceUsesOwningGroupForVersionFormatRules(bool apiFirst)
    {
        const string model = """
            {"groups":{
              "apigroups":{"singular":"apigroup","resources":{"apis":{"singular":"api",
                "hasdocument":false,"attributes":{"format":{"type":"string"}}}}},
              "sets":{"singular":"set","ximportresources":["/apigroups/apis"]}
            }}
            """;
        var compiled = RegistryModel.Compile(RegistryJson.Parse(model));
        await Assert.That(ReferenceEquals(compiled.Groups["apigroups"].Resources["apis"],
            compiled.Groups["sets"].Resources["apis"])).IsTrue();
        var engine = Create(model);
        await Send(engine, RegistryAction.Replace, "/apigroups/g", "{}");
        await Send(engine, RegistryAction.Replace, "/sets/g", "{}");
        if (apiFirst)
        {
            await AddApiVersions();
            await AddGenericVersions();
        }
        else
        {
            await AddGenericVersions();
            await AddApiVersions();
        }

        var api = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/a/versions")).Metadata!.RootElement;
        var generic = (await Send(engine, RegistryAction.Read, "/sets/g/apis/a/versions")).Metadata!.RootElement;
        await Assert.That(api.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(api.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo("openapi/3.1");
        await Assert.That(api.TryGetProperty("v3", out _)).IsFalse();
        await Assert.That(generic.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(generic.GetProperty("v1").TryGetProperty("format", out _)).IsFalse();
        await Assert.That(generic.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo("other");

        async Task AddApiVersions()
        {
            await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/a/versions/v1",
                """{"format":"OpenAPI/3.1"}""");
            await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/a/versions/v2",
                """{"format":"openapi/3.1"}""");
            await ExpectCode(() => Send(engine, RegistryAction.Replace, "/apigroups/g/apis/a/versions/v3",
                """{"format":"AsyncAPI/3.1"}"""), "mismatched_version_attribute");
        }

        async Task AddGenericVersions()
        {
            await Send(engine, RegistryAction.Replace, "/sets/g/apis/a/versions/v1", "{}");
            await Send(engine, RegistryAction.Replace, "/sets/g/apis/a/versions/v2", """{"format":"other"}""");
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0")]
    [Arguments("AsyncAPI/3.1")]
    public async Task ApiGroupAndVersionFormatsRejectDistinctCompleteFormatOnMutation(string differentFormat)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", "{}");
        await Send(engine, RegistryAction.Replace, "/apigroups/g/apis/a", """{"versionid":"v1","format":"OpenAPI/3.1"}""");

        await ExpectCode(() => Send(engine, RegistryAction.Post, "/apigroups/g/apis/a",
            $$"""{"versionid":"v2","format":"{{differentFormat}}"}"""), "mismatched_version_attribute");

        var versions = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/a/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["v1"], StringComparer.Ordinal);
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(versions.TryGetProperty("v2", out _)).IsFalse();
    }

    [Test]
    public async Task ApiVersionFormatsCaseOnlyAndExactValuesAreAcceptedDuringCompleteResourceReconciliation()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", """
            {"apis":{"a":{"versions":{
              "v1":{"format":"OpenAPI/3.1"},
              "v2":{"format":"openapi/3.1"},
              "v3":{"format":"OpenAPI/3.1"}
            }}}}
            """);

        var versions = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/a/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Count()).IsEqualTo(3);
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(versions.GetProperty("v2").GetProperty("format").GetString()).IsEqualTo("openapi/3.1");
        await Assert.That(versions.GetProperty("v3").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
    }

    [Test]
    [Arguments("OpenAPI/3.0")]
    [Arguments("AsyncAPI/3.1")]
    public async Task DistinctApiVersionFormatsAreRejectedDuringCompleteResourceReconciliationWithoutChangingStoredState(
        string differentFormat)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Api);
        var engine = Create(source.RootElement.GetRawText());
        await Send(engine, RegistryAction.Replace, "/apigroups/g", """
            {"apis":{"a":{"versions":{"v1":{"format":"OpenAPI/3.1"}}}}}
            """);

        var importedGroup = new System.Text.Json.Nodes.JsonObject
        {
            ["apis"] = new System.Text.Json.Nodes.JsonObject
            {
                ["a"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["versions"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["v1"] = new System.Text.Json.Nodes.JsonObject { ["format"] = "OpenAPI/3.1" },
                        ["v2"] = new System.Text.Json.Nodes.JsonObject { ["format"] = differentFormat }
                    }
                }
            }
        };
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/apigroups/g", importedGroup.ToJsonString()),
            "mismatched_version_attribute");

        var versions = (await Send(engine, RegistryAction.Read, "/apigroups/g/apis/a/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["v1"], StringComparer.Ordinal);
        await Assert.That(versions.GetProperty("v1").GetProperty("format").GetString()).IsEqualTo("OpenAPI/3.1");
        await Assert.That(versions.TryGetProperty("v2", out _)).IsFalse();
    }

    private sealed class IncludeResolver : IRegistryModelResolver
    {
        internal bool Available { get; set; } = true;
        internal int Calls { get; private set; }
        public RegistryJson Resolve(Uri documentUri)
        {
            Calls++;
            return Available ? RegistryJson.Parse(Model) : throw new InvalidOperationException("A stored model must not refetch a mutable include.");
        }
    }

    private sealed class OrderingClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2040, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class AncestryClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2040, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
