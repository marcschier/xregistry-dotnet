// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;
using static XRegistry.Server.Tests.RegistryCapabilityTests;

namespace XRegistry.Server.Tests;

public class RegistryRepresentationTests
{
    [Test]
    public async Task ExternalValidatorLabelDoesNotEnableCompatibilityValidation()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{
              "singular":"file","validatecompatibility":false}}}}}
            """);
        const string path = "/teams/g/files/f";
        await Send(engine, RegistryAction.Replace, path + "$details", """
            {"file":{"v":1},"meta":{"labels":{"validator":"https://example.test/validator"}}}
            """);
        var meta = (await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("labels").GetProperty("validator").GetString()).IsEqualTo("https://example.test/validator");
        var version = (await Send(engine, RegistryAction.Read, path + "/versions/1$details")).Metadata!.RootElement;
        await Assert.That(version.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(version.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
    }

    [Test]
    public async Task RegistryMetadataRoundTripsAndClearsWithoutAcceptingClientSpecVersion()
    {
        var engine = MutableEngine();
        var written = await Send(engine, RegistryAction.Patch, "/", """
            {"description":"Site registry","documentation":"https://example.test/docs","icon":"https://example.test/icon",
             "labels":{"region":"east"},"specversion":"forged"}
            """);
        foreach (var value in new[] { written.Metadata!.RootElement,
            (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement,
            (await Send(engine, RegistryAction.Read, "/$doc")).Metadata!.RootElement })
        {
            await Assert.That(value.GetProperty("description").GetString()).IsEqualTo("Site registry");
            await Assert.That(value.GetProperty("documentation").GetString()).IsEqualTo("https://example.test/docs");
            await Assert.That(value.GetProperty("icon").GetString()).IsEqualTo("https://example.test/icon");
            await Assert.That(value.GetProperty("labels").GetProperty("region").GetString()).IsEqualTo("east");
            await Assert.That(value.GetProperty("specversion").GetString()).IsEqualTo("1.0-rc4");
        }
        await Send(engine, RegistryAction.Patch, "/", """
            {"description":null,"documentation":null,"icon":null,"labels":null,"specversion":null}
            """);
        var cleared = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        foreach (var field in new[] { "description", "documentation", "icon", "labels" })
        {
            await Assert.That(cleared.TryGetProperty(field, out _)).IsFalse();
        }
        await Assert.That(cleared.GetProperty("specversion").GetString()).IsEqualTo("1.0-rc4");
    }

    [Test]
    public async Task VersionIconAndComputedDocumentUrlSurviveDirectAndInlineReads()
    {
        var engine = Create();
        const string resource = "/teams/g/files/f";
        const string version = resource + "/versions/v1";
        var created = await Send(engine, RegistryAction.Replace, version + "$details",
            """{"file":{"value":1},"icon":"https://example.test/icon","documenturl":"https://other.test/create"}""");
        await Send(engine, RegistryAction.Patch, version + "$details", """{"documenturl":"https://other.test/patch","name":"edited"}""");
        var direct = (await Send(engine, RegistryAction.Read, version + "$details")).Metadata!.RootElement;
        var inline = (await Send(engine, RegistryAction.Read, resource + "$details", null,
            new KeyValuePair<string, string?>("inline", "versions"))).Metadata!.RootElement.GetProperty("versions").GetProperty("v1");
        foreach (var value in new[] { created.Metadata!.RootElement, direct, inline })
        {
            await Assert.That(value.GetProperty("icon").GetString()).IsEqualTo("https://example.test/icon");
            await Assert.That(value.GetProperty("documenturl").GetString()).IsEqualTo("https://registry.example/catalog" + version);
        }
        await Assert.That(inline.GetProperty("name").GetString()).IsEqualTo("edited");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceSerializationKeepsNavigationSeparateFromDefaultVersionMetadata(bool documentView)
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file",
             "attributes":{"edition":"string"}}}}}}
            """);
        const string resource = "/teams/g/files/f";
        const string origin = "https://registry.example/catalog";
        await Send(engine, RegistryAction.Replace, resource + "/versions/first$details",
            """{"name":"Selected","edition":"retained","file":{"value":3}}""");
        await Send(engine, RegistryAction.Replace, resource + "/versions/second$details",
            """{"name":"Not selected","file":{"value":4}}""");
        await Send(engine, RegistryAction.Patch, resource + "/meta",
            """{"defaultversionid":"first","defaultversionsticky":true}""");

        var path = resource + (documentView ? "$doc" : "$details");
        var metadata = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        string[] navigation = ["fileid", "self", "xid", "metaurl", "versionsurl", "versionscount"];
        string[] expected = documentView ? navigation :
            [.. navigation, "versionid", "epoch", "name", "isdefault", "createdat", "modifiedat", "ancestorid", "contenttype", "edition", "documenturl"];
        await Assert.That(metadata.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(expected, StringComparer.Ordinal);
        await Assert.That(metadata.GetProperty("fileid").GetString()).IsEqualTo("f");
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(resource);
        await Assert.That(metadata.GetProperty("self").GetString()).IsEqualTo(documentView ? "#" : origin + resource + "$details");
        await Assert.That(metadata.GetProperty("metaurl").GetString()).IsEqualTo(origin + resource + "/meta");
        await Assert.That(metadata.GetProperty("versionsurl").GetString()).IsEqualTo(origin + resource + (documentView ? "/versions$doc" : "/versions"));
        await Assert.That(metadata.GetProperty("versionscount").GetUInt64()).IsEqualTo(2UL);
        if (!documentView)
        {
            await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("first");
            await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
            await Assert.That(metadata.GetProperty("name").GetString()).IsEqualTo("Selected");
            await Assert.That(metadata.GetProperty("edition").GetString()).IsEqualTo("retained");
        }

        var expanded = (await Send(engine, RegistryAction.Read, path, null,
            new KeyValuePair<string, string?>("inline", "versions"))).Metadata!.RootElement;
        await Assert.That(expanded.GetProperty("versionsurl").GetString())
            .IsEqualTo(documentView ? "#/versions" : origin + resource + "/versions");
        var versions = expanded.GetProperty("versions");
        await Assert.That(versions.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
        await Assert.That(versions.GetProperty("first").GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(versions.GetProperty("second").GetProperty("isdefault").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VersionSerializationKeepsItsOwnIdentityAndDocumentMetadata(bool documentView)
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file",
             "attributes":{"edition":"string"}}}}}}
            """);
        const string resource = "/teams/g/files/f";
        const string version = resource + "/versions/first";
        await Send(engine, RegistryAction.Replace, version + "$details", """
            {"name":"Document name","edition":"retained","contenttype":"application/json","file":{"value":3}}
            """);
        var path = version + (documentView ? "$doc" : "$details");
        var metadata = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        string[] expected = ["fileid", "versionid", "self", "xid", "epoch", "name", "isdefault", "createdat", "modifiedat",
            "ancestorid", "contenttype", "edition"];
        await Assert.That(metadata.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(documentView ? expected : [.. expected, "documenturl"], StringComparer.Ordinal);
        await Assert.That(metadata.GetProperty("fileid").GetString()).IsEqualTo("f");
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("first");
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(version);
        await Assert.That(metadata.GetProperty("self").GetString())
            .IsEqualTo(documentView ? "#" : "https://registry.example/catalog" + version + "$details");
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(metadata.GetProperty("ancestorid").GetString()).IsEqualTo("first");
        await Assert.That(metadata.GetProperty("edition").GetString()).IsEqualTo("retained");
        var inlined = (await Send(engine, RegistryAction.Read, path, null, new KeyValuePair<string, string?>("inline", "file")))
            .Metadata!.RootElement;
        await Assert.That(inlined.GetProperty("file").GetProperty("value").GetInt32()).IsEqualTo(3);
        await Assert.That(inlined.TryGetProperty("filebase64", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MetaSerializationKeepsVersionAttributesOnTheirOwnEntity(bool documentView)
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
             "metaattributes":{"provenance":"string"}}}}}}
            """);
        const string resource = "/teams/g/notes/n";
        const string origin = "https://registry.example/catalog";
        await Send(engine, RegistryAction.Replace, resource, """
            {"versionid":"first","name":"Version name","labels":{"plane":"version"},
             "meta":{"labels":{"plane":"meta"},"provenance":"retained","defaultversionid":"first","defaultversionsticky":true}}
            """);
        KeyValuePair<string, string?>[] view = documentView ? [new("doc", null)] : [];
        var meta = (await Send(engine, RegistryAction.Read, resource + "/meta", null, view)).Metadata!.RootElement;
        await Assert.That(meta.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["noteid", "self", "xid", "epoch", "labels", "createdat", "modifiedat",
                "readonly", "defaultversionid", "defaultversionurl", "defaultversionsticky", "provenance"], StringComparer.Ordinal);
        await Assert.That(meta.GetProperty("noteid").GetString()).IsEqualTo("n");
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo(documentView ? "#" : origin + resource + "/meta");
        await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo(resource + "/meta");
        await Assert.That(meta.GetProperty("labels").GetProperty("plane").GetString()).IsEqualTo("meta");
        await Assert.That(meta.GetProperty("provenance").GetString()).IsEqualTo("retained");
        await Assert.That(meta.GetProperty("readonly").GetBoolean()).IsFalse();
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("first");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo(origin + resource + "/versions/first");
        var version = (await Send(engine, RegistryAction.Read, resource + "/versions/first", null, view)).Metadata!.RootElement;
        await Assert.That(version.GetProperty("labels").GetProperty("plane").GetString()).IsEqualTo("version");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("Version name");
        await Assert.That(version.TryGetProperty("provenance", out _)).IsFalse();
        if (documentView)
        {
            var inlined = (await Send(engine, RegistryAction.Read, resource, null, new("doc", null), new("inline", "meta")))
                .Metadata!.RootElement;
            await Assert.That(inlined.TryGetProperty("versionid", out _)).IsFalse();
            await Assert.That(inlined.TryGetProperty("labels", out _)).IsFalse();
            await Assert.That(inlined.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
            var nested = inlined.GetProperty("meta");
            await Assert.That(nested.GetProperty("self").GetString()).IsEqualTo("#/meta");
            await Assert.That(nested.GetProperty("provenance").GetString()).IsEqualTo("retained");
            await Assert.That(nested.GetProperty("defaultversionurl").GetString()).IsEqualTo(origin + resource + "/versions/first");
        }
    }

    [Test]
    [Arguments("/", "")]
    [Arguments("/teams/g", "teams/g")]
    [Arguments("/teams/g/files/f$details", "teams/g/files/f")]
    [Arguments("/teams/g/files/f/meta", "teams/g/files/f/meta")]
    [Arguments("/teams/g/files/f/versions/1$details", "teams/g/files/f/versions/1")]
    public async Task DocumentSelfIsPresentForEveryEntityPlaneInDirectAndInlineViews(string route, string inlinePath)
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """{"filebase64":"AAE="}""");

        var doc = new KeyValuePair<string, string?>("doc", null);
        var direct = (await Send(engine, RegistryAction.Read, route, null, doc)).Metadata!.RootElement;
        await Assert.That(direct.GetProperty("self").GetString()).IsEqualTo("#");

        var inlined = (await Send(engine, RegistryAction.Read, "/", null, doc,
            new KeyValuePair<string, string?>("inline", "*"))).Metadata!.RootElement;
        foreach (var segment in inlinePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            inlined = inlined.GetProperty(segment);
        }
        await Assert.That(inlined.GetProperty("xid").GetString()).IsEqualTo("/" + inlinePath);
        await Assert.That(inlined.GetProperty("self").GetString())
            .IsEqualTo(inlinePath.Length == 0 ? "#" : "#/" + inlinePath);
    }

    [Test]
    [Arguments("/", "")]
    [Arguments("/teams/g", "/teams/g")]
    [Arguments("/teams/g/files/f$details", "/teams/g/files/f$details")]
    [Arguments("/teams/g/files/f/meta", "/teams/g/files/f/meta")]
    [Arguments("/teams/g/files/f/versions/1$details", "/teams/g/files/f/versions/1$details")]
    public async Task ApiSelfSurvivesMetadataWritesAndRestartAcrossEntityPlanes(string path, string suffix)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store);
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """{"filebase64":"AAE="}""");
        var expected = "https://registry.example/catalog" + suffix;
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(before.GetProperty("self").GetString()).IsEqualTo(expected);

        var meta = path.EndsWith("/meta", StringComparison.Ordinal);
        var body = meta
            ? """{"defaultversionsticky":true,"self":"https://forged.example/changed"}"""
            : """{"name":"updated","self":"https://forged.example/changed"}""";
        var updated = (await Send(engine, RegistryAction.Patch, path, body)).Metadata!.RootElement;
        await Assert.That(updated.GetProperty("self").GetString()).IsEqualTo(expected);

        var restarted = (await Send(MutableEngine(store), RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(restarted.GetProperty("self").GetString()).IsEqualTo(expected);
        if (meta)
        {
            await Assert.That(restarted.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        }
        else
        {
            await Assert.That(restarted.GetProperty("name").GetString()).IsEqualTo("updated");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncludedEmptyCollectionsAreSerializedAsEmptyMaps(bool doc)
    {
        var engine = Create();
        KeyValuePair<string, string?>[] rootFlags = doc ? [new("doc", null), new("inline", "teams")] : [new("inline", "teams")];
        var root = (await Send(engine, RegistryAction.Read, "/", null, rootFlags)).Metadata!.RootElement;
        await Assert.That(root.GetProperty("teams").EnumerateObject().Any()).IsFalse();
        await Assert.That(root.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        await Assert.That(root.GetProperty("teamsurl").GetString()).IsEqualTo(doc ? "#/teams" : "https://registry.example/catalog/teams");

        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        KeyValuePair<string, string?>[] groupFlags = doc ? [new("doc", null), new("inline", "notes")] : [new("inline", "notes")];
        var group = (await Send(engine, RegistryAction.Read, "/teams/g", null, groupFlags)).Metadata!.RootElement;
        await Assert.That(group.GetProperty("notes").EnumerateObject().Any()).IsFalse();
        await Assert.That(group.GetProperty("notescount").GetInt32()).IsEqualTo(0);
        await Assert.That(group.GetProperty("notesurl").GetString())
            .IsEqualTo(doc ? "#/notes" : "https://registry.example/catalog/teams/g/notes");
        await Assert.That(group.TryGetProperty("files", out _)).IsFalse();
        await Assert.That(group.GetProperty("filescount").GetInt32()).IsEqualTo(0);
        await Assert.That(group.GetProperty("filesurl").GetString()).IsEqualTo("https://registry.example/catalog/teams/g/files");

        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        KeyValuePair<string, string?>[] allFlags = doc ? [new("doc", null), new("inline", "notes,files")] :
            [new("inline", "notes,files")];
        var all = (await Send(engine, RegistryAction.Read, "/teams/g", null, allFlags)).Metadata!.RootElement;
        await Assert.That(all.GetProperty("notescount").GetInt32()).IsEqualTo(1);
        await Assert.That(all.GetProperty("notes").GetProperty("n").GetProperty("noteid").GetString()).IsEqualTo("n");
        await Assert.That(all.GetProperty("files").EnumerateObject()).IsEmpty();
        await Assert.That(all.GetProperty("filescount").GetInt32()).IsEqualTo(0);
        await Assert.That(all.GetProperty("filesurl").GetString())
            .IsEqualTo(doc ? "#/files" : "https://registry.example/catalog/teams/g/files");
    }

    [Test]
    public async Task InlineFlagWithoutValueMatchesWildcard()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"nested"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """{"filebase64":"AAE="}""");

        var withoutValue = (await Send(engine, RegistryAction.Read, "/", null,
            new KeyValuePair<string, string?>("inline", null))).Metadata!.RootElement;
        var wildcard = (await Send(engine, RegistryAction.Read, "/", null,
            new KeyValuePair<string, string?>("inline", "*"))).Metadata!.RootElement;

        foreach (var root in new[] { withoutValue, wildcard })
        {
            var group = root.GetProperty("teams").GetProperty("g");
            await Assert.That(group.GetProperty("notes").GetProperty("n").GetProperty("name").GetString()).IsEqualTo("nested");
            await Assert.That(group.GetProperty("files").GetProperty("f").GetProperty("versions")
                .GetProperty("1").GetProperty("filebase64").GetString()).IsEqualTo("AAE=");
        }
    }

    [Test]
    public async Task InlinePathsAreRelativeToTheTargetAndCanBeCombined()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """{"filebase64":"AAE="}""");

        var registry = (await Send(engine, RegistryAction.Read, "/", null,
            new KeyValuePair<string, string?>("inline", "teams.notes.versions"))).Metadata!.RootElement;
        var group = registry.GetProperty("teams").GetProperty("g");
        await Assert.That(group.GetProperty("notes").GetProperty("n").GetProperty("versions")
            .GetProperty("1").GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(group.TryGetProperty("files", out _)).IsFalse();

        var direct = (await Send(engine, RegistryAction.Read, "/teams/g", null,
            new KeyValuePair<string, string?>("inline", "notes.versions,files.versions.file"))).Metadata!.RootElement;
        await Assert.That(direct.GetProperty("notes").GetProperty("n").GetProperty("versions")
            .GetProperty("1").GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(direct.GetProperty("files").GetProperty("f").GetProperty("versions")
            .GetProperty("1").GetProperty("filebase64").GetString()).IsEqualTo("AAE=");

        var wildcard = (await Send(engine, RegistryAction.Read, "/", null,
            new KeyValuePair<string, string?>("inline", "teams.*"))).Metadata!.RootElement;
        await Assert.That(wildcard.GetProperty("teams").GetProperty("g").GetProperty("files").GetProperty("f")
            .GetProperty("versions").GetProperty("1").GetProperty("filebase64").GetString()).IsEqualTo("AAE=");
        foreach (var config in new[] { "capabilities", "model", "modelsource" })
        {
            await Assert.That(wildcard.TryGetProperty(config, out _)).IsFalse();
        }

        foreach (var invalid in new[] { "teams.notes", "Notes", "note", "notes.n.versions", "*.versions", "files*", "files.versions.filebase64" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g", null,
                new KeyValuePair<string, string?>("inline", invalid)), "bad_inline");
        }
    }

    [Test]
    public async Task InlineJsonNullDocumentUsesBase64ToPreserveTheLiteralOnReplay()
    {
        var engine = Create();
        const string path = "/teams/g/files/f$details";
        await Send(engine, RegistryAction.Replace, path,
            """{"contenttype":"application/json","filebase64":"bnVsbA=="}""");

        var version = (await Send(engine, RegistryAction.Read, "/", null,
            new KeyValuePair<string, string?>("inline", "*"))).Metadata!.RootElement
            .GetProperty("teams").GetProperty("g").GetProperty("files").GetProperty("f")
            .GetProperty("versions").GetProperty("1");

        await Assert.That(version.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(version.GetProperty("filebase64").GetString()).IsEqualTo("bnVsbA==");
        const string copy = "/teams/g/files/copy";
        await Send(engine, RegistryAction.Replace, copy + "$details",
            $$"""{"filebase64":"{{version.GetProperty("filebase64").GetString()}}"}""");
        var replay = await Send(engine, RegistryAction.Read, copy);
        using var stream = replay.Document!.OpenRead();
        using var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        await Assert.That(bytes.ToArray().AsSpan().SequenceEqual("null"u8)).IsTrue();
    }

    [Test]
    public async Task GroupRequiredMetadataUsesCanonicalEntityValuesInBothViews()
    {
        var engine = MutableEngine(model: RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","attributes":{"region":"string"},"resources":{
             "files":{"singular":"file"},"notes":{"singular":"note","hasdocument":false}}}}}
            """)));
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var api = (await Send(engine, RegistryAction.Replace, "/teams/g", """
            {"self":"https://forged.example/group","shortself":"forged","xid":"/forged","epoch":99,
             "region":"west","deprecated":{"effective":"2050-01-01T00:00:00Z"}}
            """)).Metadata!.RootElement;

        string[] fields = ["teamid", "self", "xid", "epoch", "createdat", "modifiedat", "region", "deprecated",
            "filesurl", "filescount", "notesurl", "notescount"];
        await Assert.That(api.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo([.. fields, "shortself"], StringComparer.Ordinal);
        await Assert.That(api.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That(api.GetProperty("self").GetString()).IsEqualTo("https://registry.example/catalog/teams/g");
        await Assert.That(api.GetProperty("shortself").GetString()).IsNotNullOrEmpty();
        await Assert.That(api.GetProperty("shortself").GetString()).IsNotEqualTo("forged");
        await Assert.That(api.GetProperty("xid").GetString()).IsEqualTo("/teams/g");
        await Assert.That(api.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That(api.GetProperty("createdat").GetString()).IsNotNullOrEmpty();
        await Assert.That(api.GetProperty("modifiedat").GetString()).IsNotNullOrEmpty();

        var doc = (await Send(engine, RegistryAction.Read, "/teams/g", null,
            new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement;
        await Assert.That(doc.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(fields, StringComparer.Ordinal);
        foreach (var projection in new[] { api, doc })
        {
            await Assert.That(projection.GetProperty("region").GetString()).IsEqualTo("west");
            await Assert.That(projection.GetProperty("deprecated").GetProperty("effective").GetString())
                .IsEqualTo("2050-01-01T00:00:00Z");
            foreach (var collection in new[] { "files", "notes" })
            {
                await Assert.That(projection.GetProperty(collection + "url").GetString())
                    .IsEqualTo("https://registry.example/catalog/teams/g/" + collection);
                await Assert.That(projection.GetProperty(collection + "count").GetUInt64()).IsEqualTo(0UL);
            }
        }
        await Assert.That(doc.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That(doc.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(doc.TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(doc.GetProperty("xid").GetString()).IsEqualTo("/teams/g");
        await Assert.That(doc.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That(doc.GetProperty("createdat").GetString()).IsEqualTo(api.GetProperty("createdat").GetString());
        await Assert.That(doc.GetProperty("modifiedat").GetString()).IsEqualTo(api.GetProperty("modifiedat").GetString());

        var updated = (await Send(engine, RegistryAction.Patch, "/teams/g", """
            {"name":"updated","self":"https://forged.example/changed"}
            """)).Metadata!.RootElement;
        await Assert.That(updated.GetProperty("epoch").GetInt32()).IsEqualTo(1);
        await Assert.That(updated.GetProperty("self").GetString()).IsEqualTo("https://registry.example/catalog/teams/g");

        var updatedDoc = (await Send(engine, RegistryAction.Read, "/teams/g", null,
            new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement;
        await Assert.That(updatedDoc.GetProperty("self").GetString()).IsEqualTo("#");
    }

    [Test]
    public async Task RegistryIdentityAndEpochAreProjectedInBothViews()
    {
        var engine = MutableEngine();
        var initial = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(initial.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["specversion", "registryid", "self", "xid", "epoch", "createdat", "modifiedat",
                "teamsurl", "teamscount"], StringComparer.Ordinal);
        await Assert.That(initial.GetProperty("registryid").GetString()).IsEqualTo("mutable");
        await Assert.That(initial.GetProperty("specversion").GetString()).IsEqualTo("1.0-rc4");
        await Assert.That(initial.GetProperty("teamsurl").GetString()).IsEqualTo("https://registry.example/catalog/teams");
        await Assert.That(initial.GetProperty("teamscount").GetUInt64()).IsEqualTo(0UL);
        await Assert.That(initial.TryGetProperty("shortself", out _)).IsFalse();

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var before = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        var epoch = before.GetProperty("epoch").GetInt32();
        var shortSelf = before.GetProperty("shortself").GetString();
        await Assert.That(shortSelf).IsNotNullOrEmpty();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"registryid":"different"}"""), "mismatched_id");

        var api = (await Send(engine, RegistryAction.Patch, "/", """
            {"name":"Registry title","self":"https://ignored.example/","shortself":"forged","xid":"/forged"}
            """)).Metadata!.RootElement;
        var doc = (await Send(engine, RegistryAction.Read, "/", null, new KeyValuePair<string, string?>("doc", null)))
            .Metadata!.RootElement;
        foreach (var view in new[] { api, doc })
        {
            await Assert.That(view.GetProperty("registryid").GetString()).IsEqualTo("mutable");
            await Assert.That(view.GetProperty("xid").GetString()).IsEqualTo("/");
            await Assert.That(view.GetProperty("epoch").GetInt32()).IsEqualTo(epoch + 1);
        }
        await Assert.That(api.GetProperty("self").GetString()).IsEqualTo("https://registry.example/catalog");
        await Assert.That(api.GetProperty("shortself").GetString()).IsEqualTo(shortSelf);
        await Assert.That(doc.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(doc.TryGetProperty("shortself", out _)).IsFalse();

        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        var inlined = (await Send(engine, RegistryAction.Read, "/", null, new("doc", null),
            new("inline", "teams,capabilities,model,modelsource"))).Metadata!.RootElement;
        await Assert.That(inlined.GetProperty("teamsurl").GetString()).IsEqualTo("#/teams");
        await Assert.That(inlined.GetProperty("teamscount").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(inlined.GetProperty("teams").GetProperty("g").GetProperty("self").GetString()).IsEqualTo("#/teams/g");
        foreach (var name in new[] { "capabilities", "model", "modelsource" })
        {
            var separate = (await Send(engine, RegistryAction.Read, "/" + name)).Metadata!.RootElement;
            await Assert.That(inlined.GetProperty(name).GetRawText()).IsEqualTo(separate.GetRawText());
        }
    }

    [Test]
    public async Task CollectionsOnlyResponseBudgetExcludesOmittedGroupMetadata()
    {
        var store = new InMemoryRegistryPersistence();
        const string path = "/teams/g";
        var writer = Create(persistence: store);
        await Send(writer, RegistryAction.Replace, path,
            "{\"description\":\"" + new string('x', 2048) + "\"}");
        const string expected = """{"files":{},"notes":{}}""";
        var flags = new KeyValuePair<string, string?>("collections", null);
        var bounded = Create(persistence: store, limits: new() { MaxResponseBytes = expected.Length });

        var result = (await Send(bounded, RegistryAction.Read, path, null, flags)).Metadata!.RootElement;
        await Assert.That(result.GetRawText().Length).IsEqualTo(expected.Length);
        await Assert.That(result.GetProperty("files").GetRawText()).IsEqualTo("{}");
        await Assert.That(result.GetProperty("notes").GetRawText()).IsEqualTo("{}");
        await ExpectCode(() => Send(bounded, RegistryAction.Read, path), "too_large");
        var smaller = Create(persistence: store, limits: new() { MaxResponseBytes = expected.Length - 1 });
        await ExpectCode(() => Send(smaller, RegistryAction.Read, path, null, flags), "too_large");
    }

    [Test]
    public async Task CollectionsOnlyOmitsConfigurationWithoutRevealingDeniedChildren()
    {
        var store = new InMemoryRegistryPersistence();
        var writer = Create(persistence: store);
        await Send(writer, RegistryAction.Replace, "/teams/visible", "{}");
        await Send(writer, RegistryAction.Replace, "/teams/hidden", "{}");
        var engine = Create(persistence: store, policy: new HideConfigurationAndGroup());
        var inline = new KeyValuePair<string, string?>("inline", "model,modelsource,capabilities");

        await ExpectCode(() => Send(engine, RegistryAction.Read, "/", null, inline), "forbidden");
        var result = (await Send(engine, RegistryAction.Read, "/", null, inline, new("collections", null)))
            .Metadata!.RootElement;
        await Assert.That(result.EnumerateObject().Single().Name).IsEqualTo("teams");
        await Assert.That(result.GetProperty("teams").EnumerateObject().Single().Name).IsEqualTo("visible");
    }

    private sealed class HideConfigurationAndGroup : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(access != RegistryAccess.Read ||
                path.EscapedPath is not ("/model" or "/modelsource" or "/capabilities" or "/teams/hidden"));
    }

    [Test]
    public async Task CollectionsOnlyRootDoesNotExposeItsShortSelf()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"Nested note"}""");

        var response = await Send(engine, RegistryAction.Read, "/", null, new KeyValuePair<string, string?>("collections", null));
        var root = response.Metadata!.RootElement;
        await Assert.That(root.EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["teams"], StringComparer.Ordinal);
        var group = root.GetProperty("teams").GetProperty("g");
        await Assert.That(group.GetProperty("shortself").GetString()).IsNotNullOrEmpty();
        var resource = group.GetProperty("notes").GetProperty("n");
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo("Nested note");
        await Assert.That(resource.GetProperty("shortself").GetString()).IsNotNullOrEmpty();
    }

    [Test]
    [Arguments("/teams/g/notes")]
    [Arguments("/teams/g/notes/n")]
    [Arguments("/teams/g/notes/n/meta")]
    [Arguments("/teams/g/notes/n/versions")]
    [Arguments("/teams/g/notes/n/versions/1")]
    [Arguments("/capabilities")]
    [Arguments("/export")]
    public async Task CollectionsFlagRejectsTargetsOtherThanRegistryOrGroup(string path)
    {
        var engine = MutableEngine();
        await ExpectCode(() => Send(engine, RegistryAction.Read, path, null,
            new KeyValuePair<string, string?>("collections", null)), "bad_flag");
    }

    [Test]
    public async Task DocVersionOmitsValidationReasonsButApiRetainsThem()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{
              "singular":"file","validateformat":true,"validatecompatibility":true
            }}}}}
            """);
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """
            {"format":"unregistered/v1","filebase64":"AP8=","meta":{"compatibility":"backward"}}
            """);
        const string path = "/teams/g/files/f/versions/1$details";
        var api = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(api.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(api.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(api.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
        await Assert.That(api.GetProperty("compatibilityvalidatedreason").GetString()).IsNotNullOrEmpty();

        var doc = (await Send(engine, RegistryAction.Read, path, null, new KeyValuePair<string, string?>("doc", null)))
            .Metadata!.RootElement;
        await Assert.That(doc.TryGetProperty("formatvalidated", out _)).IsFalse();
        await Assert.That(doc.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(doc.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(doc.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        await Assert.That(doc.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(doc.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(api.GetRawText());
    }

    [Test]
    [Arguments("/", false, false)]
    [Arguments("/", true, false)]
    [Arguments("/", false, true)]
    [Arguments("/", true, true)]
    [Arguments("/teams/g", false, false)]
    [Arguments("/teams/g", true, false)]
    [Arguments("/teams/g", false, true)]
    [Arguments("/teams/g", true, true)]
    public async Task CollectionsProjectionKeepsOnlyNestedEntityShortSelf(string path, bool shortSelf, bool doc)
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", shortSelf ? """{"shortself":true}""" : """{"shortself":false}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"Nested note"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """
            {"contenttype":"application/json","file":{"shortself":"opaque short","formatvalidatedreason":"opaque reason"}}
            """);
        KeyValuePair<string, string?>[] flags = doc ? [new("collections", null), new("doc", null)] : [new("collections", null)];
        var top = (await Send(engine, RegistryAction.Read, path, null, flags)).Metadata!.RootElement;
        await Assert.That(top.EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(path == "/" ? ["teams"] : ["notes", "files"], StringComparer.Ordinal);
        var group = path == "/" ? top.GetProperty("teams").GetProperty("g") : top;
        if (path == "/")
        {
            await Assert.That(group.GetProperty("teamid").GetString()).IsEqualTo("g");
            await Assert.That(group.TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        }
        var resource = group.GetProperty("notes").GetProperty("n");
        await Assert.That(resource.GetProperty("xid").GetString()).IsEqualTo("/teams/g/notes/n");
        await Assert.That(resource.TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        await Assert.That(resource.GetProperty("meta").TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        var version = resource.GetProperty("versions").GetProperty("1");
        await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo("/teams/g/notes/n/versions/1");
        await Assert.That(version.TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("Nested note");
        var file = group.GetProperty("files").GetProperty("f");
        var content = (doc ? file.GetProperty("versions").GetProperty("1") : file).GetProperty("file");
        await Assert.That(content.GetProperty("shortself").GetString()).IsEqualTo("opaque short");
        await Assert.That(content.GetProperty("formatvalidatedreason").GetString()).IsEqualTo("opaque reason");
    }

    [Test]
    [Arguments("/teams/g/files/f/versions/1$details", "")]
    [Arguments("/teams/g/files/f/versions", "1")]
    [Arguments("/teams/g/files/f$details", "versions/1")]
    [Arguments("/", "teams/g/files/f/versions/1")]
    public async Task DocProjectionRemovesValidationReasonsAtEveryVersionDepth(string path, string location)
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{
              "singular":"file","validateformat":true,"validatecompatibility":true
            }}}}}
            """);
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """
            {"format":"unregistered/v1","contenttype":"application/octet-stream",
             "filebase64":"AP8=","meta":{"compatibility":"backward"}}
            """);
        const string versionPath = "/teams/g/files/f/versions/1$details";
        var before = (await Send(engine, RegistryAction.Read, versionPath)).Metadata!.RootElement;
        var value = (await Send(engine, RegistryAction.Read, path, null, new("doc", null), new("inline", "*")))
            .Metadata!.RootElement;
        foreach (var segment in location.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            value = value.GetProperty(segment);
        }
        await Assert.That(value.TryGetProperty("formatvalidated", out _)).IsFalse();
        await Assert.That(value.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(value.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(value.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        await Assert.That(value.GetProperty("filebase64").GetString()).IsEqualTo("AP8=");
        await Assert.That(value.GetProperty("versionid").GetString()).IsEqualTo("1");
        var after = (await Send(engine, RegistryAction.Read, versionPath)).Metadata!.RootElement;
        await Assert.That(after.GetRawText()).IsEqualTo(before.GetRawText());
        await Assert.That(after.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(after.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(after.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
        await Assert.That(after.GetProperty("compatibilityvalidatedreason").GetString()).IsNotNullOrEmpty();
    }
}
