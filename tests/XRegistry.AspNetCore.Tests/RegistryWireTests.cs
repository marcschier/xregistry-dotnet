// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.AspNetCore.Tests;

public class RegistryWireTests
{
    private const string Resource = "/teams/g/files/f";
    private const string Version = "/teams/g/files/f/versions/1";
    private const string ResourceUrl = "https://public.example/registry/teams/g/files/f";
    private const string VersionUrl = "https://public.example/registry/teams/g/files/f/versions/1";
    private const string HttpProblem = "https://github.com/xregistry/spec/blob/main/core/http.md#";
    private const string CoreProblem = "https://github.com/xregistry/spec/blob/main/core/spec.md#";
    private const string Rename = """{"name":"after"}""";

    [Test]
    public async Task DetailsOnlyQualifiesDocumentEntities()
    {
        await using var host = new RegistryWireHost();
        await host.SeedViewsAsync();

        var root = await host.GetJsonAsync("/$details");
        await AssertIdentityAsync(root, "https://public.example/registry", "/");
        var teams = await host.GetJsonAsync("/teams$details");
        await AssertIdentityAsync(teams.GetProperty("g"), "https://public.example/registry/teams/g", "/teams/g");
        var group = await host.GetJsonAsync("/teams/g$details?inline=*");
        await AssertIdentityAsync(group, "https://public.example/registry/teams/g", "/teams/g");
        await AssertIdentityAsync(group.GetProperty("notes").GetProperty("n"),
            "https://public.example/registry/teams/g/notes/n", "/teams/g/notes/n");
        var file = group.GetProperty("files").GetProperty("f");
        await AssertIdentityAsync(file, "https://public.example/registry/teams/g/files/f$details", Resource);
        await AssertIdentityAsync(file.GetProperty("versions").GetProperty("1"),
            "https://public.example/registry/teams/g/files/f/versions/1$details", Version);

        var meta = await host.GetJsonAsync(Resource + "/meta$details");
        await AssertIdentityAsync(meta, "https://public.example/registry/teams/g/files/f/meta", "/teams/g/files/f/meta");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1$details");
        var versions = await host.GetJsonAsync(Resource + "/versions$details");
        await AssertIdentityAsync(versions.GetProperty("1"),
            "https://public.example/registry/teams/g/files/f/versions/1$details", Version);

        // An API-view parent still represents each inlined child as metadata.
        var api = await host.GetJsonAsync("/teams/g?inline=files.meta,notes.meta");
        var fileMeta = api.GetProperty("files").GetProperty("f").GetProperty("meta");
        var noteMeta = api.GetProperty("notes").GetProperty("n").GetProperty("meta");
        await Assert.That(fileMeta.GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1$details");
        await Assert.That(noteMeta.GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://public.example/registry/teams/g/notes/n/versions/1");
    }

    [Test]
    public async Task EscapedIdsSeparateUrlAndHeaderEncoding()
    {
        await using var host = new RegistryWireHost();
        const string path = "/teams/g%3aone/files/item%3A1%40home";
        var created = await host.DocumentAsync("PUT", path, "abc", ("xRegistry-versionid", "1"));
        await created.AssertDocumentAsync(201, "abc");
        await Assert.That(created.Headers["Location"])
            .IsEqualTo("https://public.example/registry/teams/g%3Aone/files/item%3A1%40home");

        var details = await host.GetJsonAsync(path + "$details");
        await Assert.That(details.GetProperty("fileid").GetString()).IsEqualTo("item:1@home");
        await Assert.That(details.GetProperty("self").GetString())
            .IsEqualTo("https://public.example/registry/teams/g%3Aone/files/item%3A1%40home$details");
        var raw = await host.GetAsync(path);
        await raw.AssertDocumentAsync(200, "abc");
        await Assert.That(raw.Headers["xRegistry-self"])
            .IsEqualTo("https://public.example/registry/teams/g%253Aone/files/item%253A1%2540home");
        await Assert.That(raw.Headers["xRegistry-detailsurl"])
            .IsEqualTo("https://public.example/registry/teams/g%253Aone/files/item%253A1%2540home$details");
    }

    [Test]
    [Arguments("/$doc?inline=*", "#/teams/g/files/f")]
    [Arguments("/teams$doc?inline=*", "#/g/files/f")]
    [Arguments("/teams/g$doc?inline=*", "#/files/f")]
    [Arguments("/teams/g/files$doc?inline=*", "#/f")]
    [Arguments(Resource + "$doc?inline=meta,versions", "#")]
    public async Task DocRebasesLinksAndKeepsVersionFieldsOnTheVersion(string target, string self)
    {
        await using var host = new RegistryWireHost();
        await host.SeedViewsAsync();
        var file = await host.GetJsonAsync(target);
        foreach (var key in self.Split('/').Skip(1))
        {
            file = file.GetProperty(key);
        }

        await AssertIdentityAsync(file, self, Resource);
        await Assert.That(file.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(file.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(file.TryGetProperty("color", out _)).IsFalse();
        await Assert.That(file.TryGetProperty("documenturl", out _)).IsFalse();
        await Assert.That(file.TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(file.GetProperty("metaurl").GetString()).IsEqualTo(self + "/meta");
        await Assert.That(file.GetProperty("versionsurl").GetString()).IsEqualTo(self + "/versions");
        var meta = file.GetProperty("meta");
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo(self + "/meta");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo(self + "/versions/1");
        var version = file.GetProperty("versions").GetProperty("1");
        await AssertIdentityAsync(version, self + "/versions/1", Version);
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("before");
        await Assert.That(version.GetProperty("color").GetString()).IsEqualTo("teal");
        await Assert.That(version.TryGetProperty("documenturl", out _)).IsFalse();
        await Assert.That(version.TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    public async Task DocKeepsUnselectedVersionLinksAbsolute()
    {
        await using var host = new RegistryWireHost();
        await host.SeedFileAsync();
        var file = await host.GetJsonAsync(Resource + "$doc?inline=meta");
        await Assert.That(file.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(file.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(file.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions$doc");
        await Assert.That(file.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1$doc");
    }

    [Test]
    [Arguments("/teams/g/files/ref/versions$doc")]
    [Arguments("/teams/g/files/ref/versions/1$doc")]
    public async Task DocRejectsVersionsInheritedThroughXref(string target)
    {
        await using var host = new RegistryWireHost();
        await host.SeedFileAsync();
        var created = await host.JsonAsync("PUT", "/teams/g/files/ref$details",
            """{"meta":{"xref":"/teams/g/files/f"}}""");
        await created.ReadJsonAsync(201);

        var response = await host.GetAsync(target);
        var problem = await response.ReadJsonAsync(400);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("cannot_doc_xref");
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo(CoreProblem + "cannot_doc_xref");
        await Assert.That(problem.GetProperty("subject").GetString()).IsEqualTo("/teams/g/files/ref");
        var inherited = await host.GetJsonAsync("/teams/g/files/ref/versions/1$details");
        await Assert.That(inherited.GetProperty("name").GetString()).IsEqualTo("before");
    }

    [Test]
    public async Task DocEscapesCollectionIdsAsJsonPointerTokens()
    {
        await using var host = new RegistryWireHost();
        var created = await host.JsonAsync("PUT", "/teams/g/files/item%7E1%3A1%40home/versions/v%7E2$details",
            """{"name":"nested"}""");
        await created.ReadJsonAsync(201);

        var files = await host.GetJsonAsync("/teams/g/files$doc?inline=meta,versions");
        var file = files.GetProperty("item~1:1@home");
        await Assert.That(file.GetProperty("self").GetString()).IsEqualTo("#/item~01:1@home");
        await Assert.That(file.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("#/item~01:1@home/versions/v~02");
        var version = file.GetProperty("versions").GetProperty("v~2");
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("#/item~01:1@home/versions/v~02");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("nested");
    }

    private const string AuthoredFields = """
        "name":"before","description":"original","color":"teal","contenttype":"application/octet-stream",
        "labels":{"self":"authored","epoch":"client"}
        """;
    private const string BareVersion = "{" + AuthoredFields + "}";
    private const string BareMeta = """{"labels":{"owner":"team"}}""";
    private const string BareFile = "{" + AuthoredFields + ",\"meta\":" + BareMeta + ",\"versions\":{\"1\":" + BareVersion + "}}";

    [Test]
    [Arguments("/$bare?inline=teams", """{"name":"Catalog","teams":{"g":{"name":"Design"}}}""",
        "https://public.example/registry/$bare")]
    [Arguments("/teams/g$bare?inline=files.meta,files.versions,notes",
        "{\"name\":\"Design\",\"files\":{\"f\":" + BareFile + "},\"notes\":{\"n\":{\"name\":\"memo\"}}}",
        "https://public.example/registry/teams/g$bare")]
    [Arguments(Resource + "$bare?inline=meta,versions", BareFile, "https://public.example/registry/teams/g/files/f$bare")]
    [Arguments(Resource + "$bare", BareVersion, "https://public.example/registry/teams/g/files/f$bare")]
    [Arguments(Resource + "/meta$bare", BareMeta, "https://public.example/registry/teams/g/files/f/meta$bare")]
    [Arguments(Version + "$bare", BareVersion, "https://public.example/registry/teams/g/files/f/versions/1$bare")]
    [Arguments(Version + "$bare?inline=file&binary", "{" + AuthoredFields + ",\"filebase64\":\"YWJj\"}",
        "https://public.example/registry/teams/g/files/f/versions/1$bare")]
    [Arguments("/teams/g/files$bare?inline=meta,versions", "{\"f\":" + BareFile + "}", null)]
    public async Task BarePrunesMetadataWithoutPromotingMembersToHeaders(string target, string expected, string? self)
    {
        await using var host = new RegistryWireHost();
        await host.SeedViewsAsync();
        var response = await host.GetAsync(target);
        var body = await response.ReadJsonAsync(200);
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(body.GetRawText()), JsonNode.Parse(expected))).IsTrue()
            .Because(body.GetRawText());

        var headers = response.Headers;
        await Assert.That(headers.GetValueOrDefault("xRegistry-self")).IsEqualTo(self);
        await Assert.That(headers.ContainsKey("xRegistry-noteid")).IsFalse();
        if (body.TryGetProperty("teams", out _))
        {
            await Assert.That(headers["xRegistry-registryid"]).IsEqualTo("wire");
            await Assert.That(headers["xRegistry-teamsurl"]).IsEqualTo("https://public.example/registry/teams$bare");
            await Assert.That(headers.ContainsKey("xRegistry-teamid")).IsFalse();
        }
        if (target == Resource + "/meta$bare")
        {
            await Assert.That(headers["xRegistry-defaultversionurl"])
                .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1$bare");
        }
        if (body.TryGetProperty("files", out _) || self is null)
        {
            await Assert.That(headers.ContainsKey("xRegistry-fileid")).IsFalse();
            await Assert.That(headers.ContainsKey("xRegistry-versionid")).IsFalse();
        }
        if (self is null)
        {
            await Assert.That(headers.ContainsKey("xRegistry-epoch")).IsFalse();
            await Assert.That(headers.ContainsKey("xRegistry-xid")).IsFalse();
        }
    }

    [Test]
    public async Task BareOnlyIncludesEmptyCollectionsWhenRequested()
    {
        await using var host = new RegistryWireHost();
        var created = await host.JsonAsync("PUT", "/teams/g", """{"name":"Design"}""");
        await created.ReadJsonAsync(201);
        var plain = await host.GetJsonAsync("/teams/g$bare");
        await Assert.That(plain.EnumerateObject().Single().Name).IsEqualTo("name");
        var selected = await host.GetJsonAsync("/teams/g$bare?inline=files");
        await Assert.That(selected.EnumerateObject().Select(member => member.Name))
            .IsEquivalentTo(["name", "files"], StringComparer.Ordinal);
        await Assert.That(selected.GetProperty("name").GetString()).IsEqualTo("Design");
        await Assert.That(selected.GetProperty("files").EnumerateObject()).IsEmpty();
    }

    [Test]
    [Arguments(Resource + "?doc")]
    [Arguments(Resource + "?bare")]
    public async Task QueryOnlyViewNamesKeepTheDefaultRepresentation(string target)
    {
        await using var host = new RegistryWireHost();
        await host.SeedFileAsync();
        var response = await host.GetAsync(target);
        await response.AssertDocumentAsync(200, "abc");
        await Assert.That(response.Headers["xRegistry-self"]).IsEqualTo(ResourceUrl);
        await Assert.That(response.Headers["xRegistry-name"]).IsEqualTo("before");
    }

    [Test]
    [Arguments(Resource, "GET, HEAD, OPTIONS, PUT, POST, DELETE")]
    [Arguments(Version, "GET, HEAD, OPTIONS, PUT, DELETE")]
    [Arguments(Resource + "?doc", "GET, HEAD, OPTIONS, PUT, POST, DELETE")]
    [Arguments(Version + "?bare", "GET, HEAD, OPTIONS, PUT, DELETE")]
    public async Task RawPatchRequiresAPathView(string target, string allow)
    {
        await using var host = new RegistryWireHost();
        var epoch = await host.SeedFileAsync();
        var response = await host.JsonAsync("PATCH", target, Rename);
        await AssertRejectedAsync(host, epoch, response, 405, "view_required", HttpProblem + "view_required", Resource);
        await Assert.That(response.Headers["Allow"]).IsEqualTo(allow);
    }

    [Test]
    [Arguments(Version + "$details")]
    [Arguments(Version + "$doc")]
    [Arguments(Version + "$bare")]
    public async Task SuffixedPatchChangesNameButNotBytes(string target)
    {
        await using var host = new RegistryWireHost();
        var epoch = await host.SeedFileAsync();
        var response = await host.JsonAsync("PATCH", target, Rename);
        var changed = await response.ReadJsonAsync(200);
        await Assert.That(changed.GetProperty("name").GetString()).IsEqualTo("after");
        if (target == Version + "$bare")
        {
            await Assert.That(changed.TryGetProperty("self", out _)).IsFalse();
            await Assert.That(response.Headers["xRegistry-self"]).IsEqualTo(VersionUrl + "$bare");
        }
        else
        {
            await AssertIdentityAsync(changed, target == Version + "$doc" ? "#" : VersionUrl + "$details", Version);
        }
        var details = await host.GetJsonAsync(Version + "$details");
        await Assert.That(details.GetProperty("name").GetString()).IsEqualTo("after");
        await Assert.That(details.GetProperty("epoch").GetUInt64()).IsGreaterThan(epoch);
        var raw = await host.GetAsync(Version);
        await raw.AssertDocumentAsync(200, "abc");
        await Assert.That(raw.Headers["xRegistry-name"]).IsEqualTo("after");
    }

    [Test]
    [Arguments(Version + "$doc", "missing_body")]
    [Arguments(Version + "$bare", "missing_body")]
    [Arguments(Version + "$doc", "extra_xregistry_header")]
    [Arguments(Version + "$bare", "extra_xregistry_header")]
    public async Task DocAndBareWritesValidateBodyAndMetadataHeaders(string target, string code)
    {
        await using var host = new RegistryWireHost();
        var epoch = await host.SeedFileAsync();
        var response = code == "missing_body"
            ? await host.JsonAsync("PATCH", target, "")
            : await host.JsonAsync("PATCH", target, Rename, ("xRegistry-name", "conflict"));
        var error = await AssertRejectedAsync(host, epoch, response, 400, code, HttpProblem + code, "/edge/catalog" + target);
        if (code == "extra_xregistry_header")
        {
            await Assert.That(error.GetProperty("args").GetProperty("name").GetString()).IsEqualTo("xRegistry-name");
        }
    }

    [Test]
    [Arguments("$doc$bare", "bad_request")]
    [Arguments("$details$details", "bad_request")]
    [Arguments("$unknown", "bad_view")]
    public async Task InvalidViewWriteReportsThePathAndPreservesState(string suffix, string code)
    {
        await using var host = new RegistryWireHost();
        var epoch = await host.SeedFileAsync();
        var response = await host.JsonAsync("PUT", Resource + suffix + "?trace=1", Rename);
        var error = await AssertRejectedAsync(host, epoch, response, 400, code, CoreProblem + code,
            "/edge/catalog/teams/g/files/f" + suffix);
        var args = error.GetProperty("args");
        if (code == "bad_view")
        {
            await Assert.That(args.GetProperty("view").GetString()).IsEqualTo("unknown");
        }
        else
        {
            var detail = args.GetProperty("error_detail").GetString()!;
            await Assert.That(detail).Contains("view");
            await Assert.That(error.GetProperty("title").GetString()).IsEqualTo(detail + ".");
        }
    }

    [Test]
    [Arguments(Resource, ResourceUrl)]
    [Arguments(Version, VersionUrl)]
    public async Task RawPutCreatesThenReplacesAtTheSameIdentity(string target, string location)
    {
        await using var host = new RegistryWireHost();
        var created = await host.DocumentAsync("PUT", target, "abc", ("xRegistry-versionid", "1"));
        await created.AssertDocumentAsync(201, "abc");
        await Assert.That(created.Headers["Location"]).IsEqualTo(location);
        await Assert.That(created.Headers["Content-Location"]).IsEqualTo(VersionUrl);
        var replaced = await host.DocumentAsync("PUT", target, "xyz", ("xRegistry-versionid", "1"));
        await replaced.AssertDocumentAsync(200, "xyz");
        await Assert.That(replaced.Headers.ContainsKey("Location")).IsFalse();
        await Assert.That(replaced.Headers.ContainsKey("Content-Location")).IsFalse();

        var file = await host.GetAsync(Resource);
        await file.AssertDocumentAsync(200, "xyz");
        await Assert.That(file.Headers["Content-Location"]).IsEqualTo(VersionUrl);
        await Assert.That(file.Headers["xRegistry-versionid"]).IsEqualTo("1");
        await Assert.That(file.Headers["xRegistry-self"]).IsEqualTo(ResourceUrl);
        await Assert.That(file.Headers["xRegistry-documenturl"]).IsEqualTo(ResourceUrl);
        await Assert.That(file.Headers["xRegistry-detailsurl"]).IsEqualTo("https://public.example/registry/teams/g/files/f$details");
        var version = await host.GetAsync(Version);
        await version.AssertDocumentAsync(200, "xyz");
        await Assert.That(version.Headers["xRegistry-self"]).IsEqualTo(VersionUrl);
        await Assert.That(version.Headers["xRegistry-documenturl"]).IsEqualTo(VersionUrl);
        await Assert.That(version.Headers["xRegistry-detailsurl"])
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1$details");
    }

    [Test]
    [Arguments("PUT")]
    [Arguments("PATCH")]
    public async Task ExactVersionWriteUsesDetailsLocators(string method)
    {
        await using var host = new RegistryWireHost();
        var response = await host.JsonAsync(method, Version + "$details", """{"name":"added"}""");
        var created = await response.ReadJsonAsync(201);
        const string location = "https://public.example/registry/teams/g/files/f/versions/1$details";
        await Assert.That(response.Headers["Location"]).IsEqualTo(location);
        await Assert.That(response.Headers["Content-Location"]).IsEqualTo(location);
        await AssertIdentityAsync(created, location, Version);
        var version = await host.GetJsonAsync(Version + "$details");
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("added");
    }

    [Test]
    [Arguments("PUT", "")]
    [Arguments("PUT", "$details")]
    [Arguments("PUT", "$doc")]
    [Arguments("PUT", "$bare")]
    [Arguments("PATCH", "")]
    [Arguments("PATCH", "$details")]
    [Arguments("PATCH", "$doc")]
    [Arguments("PATCH", "$bare")]
    public async Task GroupWriteReturnsTheSameViewAndInlineSelectionAsGet(string method, string suffix)
    {
        await using var host = new RegistryWireHost();
        await host.SeedViewsAsync();
        var target = "/teams/g" + suffix + "?inline=notes";
        var response = await host.JsonAsync(method, target, Rename);
        var written = await response.ReadJsonAsync(200);
        await Assert.That(response.Headers.ContainsKey("Location")).IsFalse();
        await Assert.That(written.GetProperty("name").GetString()).IsEqualTo("after");
        var note = written.GetProperty("notes").GetProperty("n");
        if (suffix == "$doc")
        {
            await Assert.That(note.TryGetProperty("name", out _)).IsFalse();
            await Assert.That(note.GetProperty("self").GetString()).IsEqualTo("#/notes/n");
        }
        else
        {
            await Assert.That(note.GetProperty("name").GetString()).IsEqualTo("memo");
        }
        await Assert.That(written.TryGetProperty("files", out _)).IsFalse();
        var retrieved = await host.GetJsonAsync(target);
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(written.GetRawText()), JsonNode.Parse(retrieved.GetRawText()))).IsTrue();
    }

    [Test]
    [Arguments("$doc")]
    [Arguments("$bare")]
    public async Task CreationHeadersIdentifyRetrievableViewsWhenSelfIsLocalOrPruned(string suffix)
    {
        await using var host = new RegistryWireHost();
        var response = await host.JsonAsync("PUT", Version + suffix, """{"name":"added"}""");
        var created = await response.ReadJsonAsync(201);
        await Assert.That(response.Headers["Location"]).IsEqualTo(VersionUrl + suffix);
        await Assert.That(response.Headers["Content-Location"]).IsEqualTo(VersionUrl + suffix);
        if (suffix == "$doc")
        {
            await AssertIdentityAsync(created, "#", Version);
        }
        else
        {
            await Assert.That(created.TryGetProperty("self", out _)).IsFalse();
            await Assert.That(response.Headers["xRegistry-self"]).IsEqualTo(VersionUrl + suffix);
        }
        var read = await host.GetJsonAsync(Version + suffix);
        await Assert.That(read.GetProperty("name").GetString()).IsEqualTo("added");
    }

    [Test]
    [Arguments("POST", Resource + "/versions", """{"v2":{"name":"added"}}""", 200)]
    [Arguments("PUT", Resource + "$details", """{"versions":{"v2":{"name":"added"}}}""", 201)]
    [Arguments("PATCH", Resource + "$details", """{"versions":{"v2":{"name":"added"}}}""", 201)]
    public async Task MultiVersionWriteOmitsContentLocationForOneEntry(string method, string target, string json, int status)
    {
        await using var host = new RegistryWireHost();
        var response = await host.JsonAsync(method, target, json);
        var created = await response.ReadJsonAsync(status);
        await Assert.That(response.Headers.ContainsKey("Content-Location")).IsFalse();
        if (method == "POST")
        {
            await Assert.That(response.Headers.ContainsKey("Location")).IsFalse();
            await Assert.That(created.EnumerateObject().Single().Name).IsEqualTo("v2");
        }
        else
        {
            await Assert.That(response.Headers["Location"]).IsEqualTo("https://public.example/registry/teams/g/files/f$details");
            await Assert.That(created.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        }
        var version = await host.GetJsonAsync("/teams/g/files/f/versions/v2$details");
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("v2");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("added");
    }

    [Test]
    [Arguments("PUT", Resource, ResourceUrl)]
    [Arguments("POST", Resource, VersionUrl)]
    [Arguments("PUT", Version, VersionUrl)]
    public async Task DocumentUpdatesAcceptOutlinedHeadersWithoutTrustingResponseLinks(string method, string target, string self)
    {
        await using var host = new RegistryWireHost();
        var created = await host.DocumentAsync(method, target, "first", ("xRegistry-versionid", "1"));
        await created.AssertDocumentAsync(201, "first");
        var updated = await host.DocumentAsync(method, target, "next",
            ("xRegistry-fileid", "f"), ("xRegistry-versionid", "1"), ("xRegistry-epoch", created.Headers["xRegistry-epoch"]),
            ("xRegistry-name", "updated"), ("xRegistry-description", "example"),
            ("xRegistry-documentation", "https://docs.example/"), ("xRegistry-icon", "https://docs.example/icon"),
            ("xRegistry-labels.team", "blue"), ("xRegistry-createdat", "2026-01-01T00:00:00Z"),
            ("xRegistry-modifiedat", "2026-01-02T00:00:00Z"), ("xRegistry-ancestorid", "1"),
            ("xRegistry-format", "example"), ("xRegistry-formatvalidated", "true"),
            ("xRegistry-formatvalidatedreason", "forged"), ("xRegistry-compatibilityvalidated", "true"),
            ("xRegistry-compatibilityvalidatedreason", "forged"), ("xRegistry-isdefault", "false"),
            ("xRegistry-documenturl", "https://other.example/doc"), ("xRegistry-detailsurl", "https://other.example/meta"));
        await updated.AssertDocumentAsync(200, "next");
        await Assert.That(updated.Headers["xRegistry-documenturl"]).IsEqualTo(self);
        await Assert.That(updated.Headers["xRegistry-detailsurl"]).IsEqualTo(self + "$details");
        var details = await host.GetJsonAsync(Version + "$details");
        await Assert.That(details.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(details.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(details.GetProperty("description").GetString()).IsEqualTo("example");
        await Assert.That(details.GetProperty("documentation").GetString()).IsEqualTo("https://docs.example/");
        await Assert.That(details.GetProperty("icon").GetString()).IsEqualTo("https://docs.example/icon");
        await Assert.That(details.GetProperty("labels").GetProperty("team").GetString()).IsEqualTo("blue");
        await Assert.That(details.GetProperty("createdat").GetString()).IsEqualTo("2026-01-01T00:00:00Z");
        await Assert.That(details.GetProperty("modifiedat").GetString()).IsEqualTo("2026-01-02T00:00:00Z");
        await Assert.That(details.GetProperty("ancestorid").GetString()).IsEqualTo("1");
        await Assert.That(details.GetProperty("format").GetString()).IsEqualTo("example");
        await Assert.That(details.TryGetProperty("detailsurl", out _)).IsFalse();
        await Assert.That(details.GetRawText()).DoesNotContain("forged");
        foreach (var field in new[] { "formatvalidated", "compatibilityvalidated" })
        {
            await Assert.That(details.TryGetProperty(field, out var value) && value.GetBoolean()).IsFalse();
        }
        await (await host.GetAsync(Version)).AssertDocumentAsync(200, "next");
    }

    [Test]
    [Arguments("PUT", Resource, ResourceUrl)]
    [Arguments("PUT", Version, VersionUrl)]
    [Arguments("POST", Resource, VersionUrl)]
    public async Task ExternalWriteRedirectsOnlyOnRead(string method, string target, string self)
    {
        await using var host = new RegistryWireHost();
        var created = await WriteAsync("https://documents.example/item", 201);
        await Assert.That(created.Headers["Location"]).IsEqualTo(self);
        if (method == "PUT")
        {
            await Assert.That(created.Headers["Content-Location"]).IsEqualTo(VersionUrl);
        }
        var replaced = await WriteAsync("https://documents.example/replaced", 200);
        await Assert.That(replaced.Headers.ContainsKey("Location")).IsFalse();
        await Assert.That(replaced.Headers.ContainsKey("Content-Location")).IsFalse();

        var read = await host.GetAsync(Resource);
        await read.AssertDocumentAsync(303, "");
        await Assert.That(read.Headers["Location"]).IsEqualTo("https://documents.example/replaced");
        await Assert.That(read.Headers["Content-Location"])
            .IsEqualTo("https://public.example/registry/teams/g/files/f/versions/1$details");
        await Assert.That(read.Headers["xRegistry-versionid"]).IsEqualTo("1");
        await Assert.That(read.Headers["xRegistry-self"]).IsEqualTo(ResourceUrl);
        await Assert.That(read.Headers["xRegistry-documenturl"]).IsEqualTo("https://documents.example/replaced");
        await Assert.That(read.Headers["xRegistry-fileurl"]).IsEqualTo("https://documents.example/replaced");

        async Task<RegistryWireHost.Response> WriteAsync(string reference, int status)
        {
            var response = await host.DocumentAsync(method, target, "", ("xRegistry-versionid", "1"),
                ("xRegistry-fileurl", reference));
            await response.AssertDocumentAsync(status, "");
            await Assert.That(response.Headers["xRegistry-self"]).IsEqualTo(self);
            await Assert.That(response.Headers["xRegistry-versionid"]).IsEqualTo("1");
            await Assert.That(response.Headers["xRegistry-fileurl"]).IsEqualTo(reference);
            await Assert.That(response.Headers["xRegistry-documenturl"]).IsEqualTo(reference);
            return response;
        }
    }

    [Test]
    [Arguments("/teams?filter=name=a%2Cb,description=x%26y&filter=name=other", "comma")]
    [Arguments("/teams?filter=name=a%2cb,description=x%26y&filter=name=other", "comma")]
    [Arguments("/teams?filter=name=a%252Cb,description=x%26y&filter=name=other", "encoded")]
    public async Task FilterSplitsBeforeDecodingOnce(string target, string match)
    {
        await using var host = new RegistryWireHost();
        var seeded = await host.JsonAsync("POST", "/teams", """
            {
              "comma":{"name":"a,b","description":"x&y"},
              "encoded":{"name":"a%2Cb","description":"x&y"},
              "other":{"name":"other","description":"z"},
              "prefix":{"name":"a,b","description":"x"},
              "nameonly":{"name":"a,b","description":"z"},
              "descriptiononly":{"name":"a","description":"x&y"}
            }
            """);
        var teams = await seeded.ReadJsonAsync(200);
        await Assert.That(teams.EnumerateObject().Count()).IsEqualTo(6);
        var result = await host.GetJsonAsync(target);
        await Assert.That(result.EnumerateObject().Select(member => member.Name))
            .IsEquivalentTo([match, "other"], StringComparer.Ordinal);
        await Assert.That(result.GetProperty(match).GetProperty("description").GetString()).IsEqualTo("x&y");
    }

    [Test]
    [Arguments(" \t\"  a,b%22c  \"\t ", "  a,b\"c  ", "%20%20a%2Cb%22c%20%20")]
    [Arguments("%20a%2Cb%252C%09", " a,b%2C\t", "%20a%2Cb%252C%09")]
    [Arguments(" \t~ \"a,b\" %E2%82%AC\t ", "~ a,b €", "~%20a%2Cb%20%E2%82%AC")]
    public async Task DescriptionHeaderTrimsOutsideQuotesBeforeDecoding(string wire, string text, string encoded)
    {
        await using var host = new RegistryWireHost();
        var created = await host.DocumentAsync("PUT", Resource, "abc", ("xRegistry-description", wire));
        await created.AssertDocumentAsync(201, "abc");
        await Assert.That(created.Headers["Location"]).IsEqualTo(ResourceUrl);
        await Assert.That(created.Headers["xRegistry-description"]).IsEqualTo(encoded);
        var details = await host.GetJsonAsync(Resource + "$details");
        await Assert.That(details.GetProperty("description").GetString()).IsEqualTo(text);
        var raw = await host.GetAsync(Resource);
        await raw.AssertDocumentAsync(200, "abc");
        await Assert.That(raw.Headers["xRegistry-description"]).IsEqualTo(encoded);
    }

    [Test]
    public async Task EncodedQuotesDoNotGroupALiteralComma()
    {
        await using var host = new RegistryWireHost();
        var epoch = await host.SeedFileAsync();
        var response = await host.DocumentAsync("PUT", Resource, "xyz", ("xRegistry-description", "%22a,b%22"));
        var error = await AssertRejectedAsync(host, epoch, response, 400, "header_error", HttpProblem + "header_error",
            "/edge/catalog/teams/g/files/f");
        await Assert.That(error.GetProperty("args").GetProperty("name").GetString()).IsEqualTo("xRegistry-description");
    }

    private static async Task AssertIdentityAsync(JsonElement entity, string self, string xid)
    {
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo(self);
        await Assert.That(entity.GetProperty("xid").GetString()).IsEqualTo(xid);
    }

    private static async Task<JsonElement> AssertRejectedAsync(RegistryWireHost host, ulong epoch,
        RegistryWireHost.Response response, int status, string code, string type, string subject)
    {
        var error = await response.ReadJsonAsync(status);
        await Assert.That(response.Headers.ContainsKey("Location")).IsFalse();
        await Assert.That(response.Headers.ContainsKey("Content-Location")).IsFalse();
        var raw = await host.GetAsync(Resource);
        await raw.AssertDocumentAsync(200, "abc");
        await Assert.That(raw.Headers["xRegistry-versionid"]).IsEqualTo("1");
        await Assert.That(raw.Headers["xRegistry-description"]).IsEqualTo("original");
        var details = await host.GetJsonAsync(Version + "$details");
        await Assert.That(details.GetProperty("name").GetString()).IsEqualTo("before");
        await Assert.That(details.GetProperty("description").GetString()).IsEqualTo("original");
        await Assert.That(details.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch);
        await Assert.That(error.GetProperty("status").GetInt32()).IsEqualTo(status);
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo(code);
        await Assert.That(error.GetProperty("type").GetString()).IsEqualTo(type);
        await Assert.That(error.GetProperty("subject").GetString()).IsEqualTo(subject);
        return error;
    }
}
