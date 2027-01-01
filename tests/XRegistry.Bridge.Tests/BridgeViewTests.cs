// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Federation;

namespace XRegistry.Bridge.Tests;

public class BridgeViewTests
{
    [Test]
    [Arguments("/", "", "")]
    [Arguments("/dirs/g", "/dirs/g", "dirs/g")]
    [Arguments("/dirs/g/files/shared$details", "/dirs/g/files/shared$details", "dirs/g/files/shared")]
    [Arguments("/dirs/g/files/shared/meta", "/dirs/g/files/shared/meta", "dirs/g/files/shared/meta")]
    [Arguments("/dirs/g/files/shared/versions/v1$details", "/dirs/g/files/shared/versions/v1$details", "dirs/g/files/shared/versions/v1")]
    public async Task ProducerApiSelfIsStableAcrossNativeMetadataChangesAndInlineViews(
        string route, string suffix, string inlinePath)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        var expected = "https://bridge.example/registry" + suffix;
        using var before = await client.GetAsync("/registry" + (route == "/" ? "" : route));
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(before)).GetProperty("self").GetString()).IsEqualTo(expected);

        var changedEntities = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        source.Override = async (request, _) =>
        {
            var read = await source.ReadDefault(request);
            if (request.Operation != FederationOperation.Entity) { return read; }
            var body = JsonNode.Parse(read.Metadata.GetRawText())!.AsObject();
            var entity = body["entity"]!.AsObject();
            entity["self"] = "https://changed.example" + request.Target;
            entity["epoch"] = 2;
            changedEntities.TryAdd(request.Target, 0);
            return FederationReadResult.FromMetadata(read.SelectedXid, read.Context,
                RegistryJson.Parse(body.ToJsonString()).RootElement);
        };
        using var after = await client.GetAsync("/registry" + (route == "/" ? "" : route));
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(after)).GetProperty("self").GetString()).IsEqualTo(expected);
        if (route != "/")
        {
            await Assert.That(changedEntities.ContainsKey("/" + inlinePath)).IsTrue();
        }

        using var expanded = await client.GetAsync("/registry?inline=*");
        await Assert.That(expanded.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var inlined = await BridgeFixture.Json(expanded);
        foreach (var segment in inlinePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            inlined = inlined.GetProperty(segment);
        }
        await Assert.That(inlined.GetProperty("self").GetString()).IsEqualTo(expected);
    }

    [Test]
    public async Task DocumentViewUsesResponseLocalPointersWithoutDefaultVersionDuplication()
    {
        var local = new ControlledSource("local", "v1", ["shared"]);
        var remote = new ControlledSource("remote", "v2", ["remote"]);
        await using var app = await BridgeFixture.StartAsync([local.Registration(), remote.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/$doc?inline=dirs.files.versions.file,dirs.files.meta");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var root = await BridgeFixture.Json(response);
        await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(root.GetProperty("dirsurl").GetString()).IsEqualTo("#/dirs");
        await Assert.That(root.GetProperty("dirscount").GetInt32()).IsEqualTo(1);
        var resource = root.GetProperty("dirs").GetProperty("g").GetProperty("files").GetProperty("shared");
        var group = root.GetProperty("dirs").GetProperty("g");
        await Assert.That(group.GetProperty("dirid").GetString()).IsEqualTo("g");
        await Assert.That(group.GetProperty("self").GetString()).IsEqualTo("#/dirs/g");
        await Assert.That(group.GetProperty("xid").GetString()).IsEqualTo("/dirs/g");
        await Assert.That(group.GetProperty("epoch").GetInt32()).IsEqualTo(1);
        await Assert.That(group.GetProperty("createdat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(group.GetProperty("modifiedat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(group.GetProperty("filesurl").GetString()).IsEqualTo("#/dirs/g/files");
        await Assert.That(group.GetProperty("filescount").GetInt32()).IsEqualTo(2);
        await Assert.That(group.TryGetProperty("notes", out _)).IsFalse();
        await Assert.That(resource.GetProperty("versionsurl").GetString()).IsEqualTo("#/dirs/g/files/shared/versions");
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(resource.GetProperty("self").GetString()).IsEqualTo("#/dirs/g/files/shared");
        await Assert.That(resource.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("epoch", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("filebase64", out _)).IsFalse();
        await Assert.That(resource.GetProperty("meta").GetProperty("fileid").GetString()).IsEqualTo("shared");
        await Assert.That(resource.GetProperty("meta").GetProperty("xid").GetString()).IsEqualTo("/dirs/g/files/shared/meta");
        await Assert.That(resource.GetProperty("meta").TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(resource.GetProperty("meta").GetProperty("createdat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(resource.GetProperty("meta").GetProperty("modifiedat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(resource.GetProperty("meta").GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(resource.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("#/dirs/g/files/shared/versions/v1");
        var version = resource.GetProperty("versions").GetProperty("v1");
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(version.GetProperty("fileid").GetString()).IsEqualTo("shared");
        await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo("/dirs/g/files/shared/versions/v1");
        await Assert.That(version.GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(version.GetProperty("createdat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(version.GetProperty("modifiedat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(version.TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(version.GetProperty("filebase64").GetString()).IsEqualTo("AP8NCkE=");
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("#/dirs/g/files/shared/versions/v1");
        await Assert.That(version.GetProperty("domain").GetProperty("self").GetString()).IsEqualTo("https://local.example/opaque");
        await Assert.That(root.TryGetProperty("model", out _)).IsFalse();
        await Assert.That(root.TryGetProperty("modelsource", out _)).IsFalse();

        using var directMeta = await client.GetAsync("/registry/dirs/g/files/shared/meta$doc");
        await Assert.That(directMeta.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(directMeta)).GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1$doc");
    }

    [Test]
    public async Task DocumentViewIncludesSelectedEmptyCollectionsAsRelativeMaps()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/$doc?inline=dirs.notes");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var root = await BridgeFixture.Json(response);
        var group = root.GetProperty("dirs").GetProperty("g");
        await Assert.That(group.GetProperty("notes").EnumerateObject().Any()).IsFalse();
        await Assert.That(group.GetProperty("notescount").GetInt32()).IsEqualTo(0);
        await Assert.That(group.GetProperty("notesurl").GetString()).IsEqualTo("#/dirs/g/notes");
    }

    [Test]
    public async Task DocumentAliasStaysUnresolvedAndAliasVersionViewsHaveSpecificCoreError()
    {
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string> { ["alias"] = "/dirs/g/files/real" });
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/alias$doc?inline=*");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var alias = await BridgeFixture.Json(response);
        await Assert.That(alias.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(alias.GetProperty("meta").GetProperty("self").GetString()).IsEqualTo("#/meta");
        await Assert.That(alias.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo("/dirs/g/files/real");
        await Assert.That(alias.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(alias.GetProperty("meta").TryGetProperty("epoch", out _)).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Target.StartsWith("/dirs/g/files/real", StringComparison.Ordinal))).IsFalse();
        using var versions = await client.GetAsync("/registry/dirs/g/files/alias/versions$doc");
        await Assert.That(versions.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(versions)).GetProperty("code").GetString()).IsEqualTo("cannot_doc_xref");
    }

    [Test]
    [Arguments("/dirs$doc?inline=files.meta,files.versions", "g", "#/g")]
    [Arguments("/dirs/g$doc?inline=files.meta,files.versions", "files/shared", "#/files/shared")]
    [Arguments("/dirs/g/files$doc?inline=meta,versions", "shared", "#/shared")]
    [Arguments("/dirs/g/files/shared$doc?inline=meta,versions", "", "#")]
    [Arguments("/dirs/g/files/shared/meta$doc", "", "#")]
    [Arguments("/dirs/g/files/shared/versions$doc", "v1", "#/v1")]
    [Arguments("/dirs/g/files/shared/versions/v1$doc", "", "#")]
    public async Task EveryEntityAndCollectionUsesItsActualResponseRoot(string path, string location, string expected)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry" + path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var value = await BridgeFixture.Json(response);
        foreach (var segment in location.Split('/', StringSplitOptions.RemoveEmptyEntries)) { value = value.GetProperty(segment); }
        await Assert.That(value.GetProperty("self").GetString()).IsEqualTo(expected);
        if (path.StartsWith("/dirs/g/files/shared/meta", StringComparison.Ordinal))
        {
            await Assert.That(value.GetProperty("defaultversionurl").GetString())
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1$doc");
        }
    }

    [Test]
    public async Task DocumentLinksAreRelativeOnlyWhenTheirTargetsAreIncluded()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);

        using var apiRootResponse = await client.GetAsync("/registry");
        var apiRoot = await BridgeFixture.Json(apiRootResponse);
        using var docRootResponse = await client.GetAsync("/registry/$doc");
        var docRoot = await BridgeFixture.Json(docRootResponse);
        await Assert.That(docRoot.GetProperty("dirsurl").GetString()).IsEqualTo(apiRoot.GetProperty("dirsurl").GetString() + "$doc");
        using var inlineRootResponse = await client.GetAsync("/registry/$doc?inline=dirs");
        var inlineRoot = await BridgeFixture.Json(inlineRootResponse);
        await Assert.That(inlineRoot.GetProperty("dirsurl").GetString()).IsEqualTo("#/dirs");

        using var apiResourceResponse = await client.GetAsync("/registry/dirs/g/files/shared$details?inline=meta,versions");
        var apiResource = await BridgeFixture.Json(apiResourceResponse);
        using var docResourceResponse = await client.GetAsync("/registry/dirs/g/files/shared$doc");
        var docResource = await BridgeFixture.Json(docResourceResponse);
        await Assert.That(docResource.GetProperty("metaurl").GetString()).IsEqualTo(apiResource.GetProperty("metaurl").GetString());
        await Assert.That(docResource.GetProperty("versionsurl").GetString()).IsEqualTo(apiResource.GetProperty("versionsurl").GetString() + "$doc");

        using var metaInlineResponse = await client.GetAsync("/registry/dirs/g/files/shared$doc?inline=meta");
        var metaInline = await BridgeFixture.Json(metaInlineResponse);
        await Assert.That(metaInline.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(metaInline.GetProperty("versionsurl").GetString()).IsEqualTo(apiResource.GetProperty("versionsurl").GetString() + "$doc");
        await Assert.That(metaInline.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1$doc");

        using var fullyInlineResponse = await client.GetAsync("/registry/dirs/g/files/shared$doc?inline=meta,versions");
        var fullyInline = await BridgeFixture.Json(fullyInlineResponse);
        await Assert.That(fullyInline.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(fullyInline.GetProperty("versionsurl").GetString()).IsEqualTo("#/versions");
        await Assert.That(fullyInline.GetProperty("meta").GetProperty("defaultversionurl").GetString()).IsEqualTo("#/versions/v1");
    }

    [Test]
    public async Task BareViewKeepsDomainValuesAndOnlyExposesTheTopIdentityInHeaders()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g$bare?inline=files.versions");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var group = await BridgeFixture.Json(response);
        await Assert.That(group.TryGetProperty("xid", out _)).IsFalse();
        await Assert.That(group.TryGetProperty("filescount", out _)).IsFalse();
        var version = group.GetProperty("files").GetProperty("shared").GetProperty("versions").GetProperty("v1");
        await Assert.That(version.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(version.GetProperty("contenttype").GetString()).IsEqualTo("application/octet-stream");
        await Assert.That(response.Headers.GetValues("xRegistry-self").Single()).IsEqualTo("https://bridge.example/registry/dirs/g$bare");
        await Assert.That(response.Headers.Contains("xRegistry-fileid")).IsFalse();
    }

    [Test]
    public async Task CollectionsViewOmitsOnlyTheTopEntityAndKeepsNestedMetadataAndPointers()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g$doc?collections");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var value = await BridgeFixture.Json(response);
        await Assert.That(string.Join(",", value.EnumerateObject().Select(property => property.Name))).IsEqualTo("files,notes");
        var resource = value.GetProperty("files").GetProperty("shared");
        await Assert.That(resource.GetProperty("fileid").GetString()).IsEqualTo("shared");
        await Assert.That(resource.GetProperty("meta").GetProperty("self").GetString()).IsEqualTo("#/files/shared/meta");
        await Assert.That(resource.GetProperty("versions").GetProperty("v1").GetProperty("filebase64").GetString()).IsEqualTo("AP8NCkE=");
        await Assert.That(resource.TryGetProperty("versionid", out _)).IsFalse();
    }

    [Test]
    public async Task ApiInlineKeepsItsDefaultProjectionAndAbsoluteModelAwareMetadataLinks()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/shared$details?inline=meta,versions");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var value = await BridgeFixture.Json(response);
        await Assert.That(value.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files/shared$details");
        await Assert.That(value.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions");
        await Assert.That(value.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(string.Join(",", value.GetProperty("versions").EnumerateObject().Select(property => property.Name))).IsEqualTo("v1");
        await Assert.That(value.GetProperty("meta").GetProperty("fileid").GetString()).IsEqualTo("shared");
        await Assert.That(value.GetProperty("meta").GetProperty("xid").GetString()).IsEqualTo("/dirs/g/files/shared/meta");
        await Assert.That(value.GetProperty("meta").TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(value.GetProperty("meta").GetProperty("createdat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(value.GetProperty("meta").GetProperty("modifiedat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(value.GetProperty("meta").GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(value.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1$details");
        var version = value.GetProperty("versions").GetProperty("v1");
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(version.GetProperty("fileid").GetString()).IsEqualTo("shared");
        await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo("/dirs/g/files/shared/versions/v1");
        await Assert.That(version.GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(version.GetProperty("createdat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(version.GetProperty("modifiedat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(version.TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(version.GetProperty("self").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1$details");

        using var rootResponse = await client.GetAsync("/registry?inline=*");
        var root = await BridgeFixture.Json(rootResponse);
        await Assert.That(root.GetProperty("dirsurl").GetString()).IsEqualTo("https://bridge.example/registry/dirs");
        await Assert.That(root.GetProperty("dirscount").GetInt32()).IsEqualTo(1);
        var group = root.GetProperty("dirs").GetProperty("g");
        await Assert.That(group.GetProperty("dirid").GetString()).IsEqualTo("g");
        await Assert.That(group.GetProperty("self").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g");
        await Assert.That(group.GetProperty("xid").GetString()).IsEqualTo("/dirs/g");
        await Assert.That(group.GetProperty("epoch").GetInt32()).IsEqualTo(1);
        await Assert.That(group.GetProperty("createdat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(group.GetProperty("modifiedat").GetString()).IsEqualTo("2026-09-04T00:00:00Z");
        await Assert.That(group.GetProperty("filesurl").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files");
        await Assert.That(group.GetProperty("filescount").GetInt32()).IsEqualTo(1);
        var resource = group.GetProperty("files").GetProperty("shared");
        await Assert.That(resource.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions");
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(string.Join(",", resource.GetProperty("versions").EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("v1");

        using var unexpandedResponse = await client.GetAsync("/registry/dirs/g/files/shared$details");
        var unexpanded = await BridgeFixture.Json(unexpandedResponse);
        await Assert.That(unexpanded.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(unexpanded.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions");
        await Assert.That(unexpanded.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        var collectionUrl = new Uri(unexpanded.GetProperty("versionsurl").GetString()!);
        using var collectionResponse = await client.GetAsync(collectionUrl.PathAndQuery);
        var collection = await BridgeFixture.Json(collectionResponse);
        await Assert.That(string.Join(",", collection.EnumerateObject().Select(property => property.Name))).IsEqualTo("v1");
    }

    [Test]
    public async Task BinaryChangesOnlyRequestedDocumentEncodingAndJsonDomainValuesRemainUntouched()
    {
        var source = DocumentSource(Encoding.UTF8.GetBytes("{\"x\":1}\n"), "application/json");
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var json = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1$doc?inline=file");
        var first = await BridgeFixture.Json(json);
        await Assert.That(json.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(first.GetProperty("file").GetProperty("x").GetInt32()).IsEqualTo(1);
        await Assert.That(first.TryGetProperty("filebase64", out _)).IsFalse();
        using var binary = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1$doc?inline=file&binary");
        var second = await BridgeFixture.Json(binary);
        await Assert.That(second.GetProperty("filebase64").GetString()).IsEqualTo("eyJ4IjoxfQo=");
        await Assert.That(second.TryGetProperty("file", out _)).IsFalse();
        using var noInline = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1$details?binary");
        var third = await BridgeFixture.Json(noInline);
        await Assert.That(third.TryGetProperty("file", out _)).IsFalse();
        await Assert.That(third.TryGetProperty("filebase64", out _)).IsFalse();
        var opaque = DocumentSource(Encoding.UTF8.GetBytes("{\"self\":\"https://domain.example/keep\"}"), "application/json");
        await using var otherApp = await BridgeFixture.StartAsync([opaque.Registration()]);
        using var otherClient = BridgeFixture.Client(otherApp);
        using var document = await otherClient.GetAsync("/registry/dirs/g/files/shared/versions/v1$doc?inline=file");
        await Assert.That((await BridgeFixture.Json(document)).GetProperty("file").GetProperty("self").GetString())
            .IsEqualTo("https://domain.example/keep");
    }

    [Test]
    [Arguments("", "")]
    [Arguments("7B", "ew==")]
    [Arguments("00FF", "AP8=")]
    public async Task EmptyAndInvalidJsonDocumentsUseExactBase64Fallback(string hex, string expected)
    {
        var source = DocumentSource(Convert.FromHexString(hex), "application/json");
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1$doc?inline=file");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = await BridgeFixture.Json(response);
        await Assert.That(metadata.GetProperty("filebase64").GetString()).IsEqualTo(expected);
        await Assert.That(metadata.TryGetProperty("file", out _)).IsFalse();
    }

    [Test]
    public async Task InvalidInlineAndCollectionsInputsFailBeforeAnySourceAcquisition()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        foreach (var path in new[]
        {
            "/registry?inline=dirs.g.files", "/registry?inline=dirs.*.files",
            "/registry?inline=dirs.foo*", "/registry?inline=*.dirs",
            "/registry/dirs/g/files/shared?inline=filebase64", "/registry/dirs/g/files/shared?collections",
            "/registry/$doc$bare", "/registry?inline=site"
        })
        {
            using var response = await client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("/registry?inline=dir")]
    [Arguments("/registry?inline=DIRS")]
    public async Task InlineCollectionNamesRequireExactPluralCase(string path)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);

        using var response = await client.GetAsync(path);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("bad_inline");
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task UnknownInlineAttributeUsesBadInlineError()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);

        using var response = await client.GetAsync("/registry?inline=unknownattribute");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("bad_inline");
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task ModeledExternalInlineUrlIsRetainedWithoutAcquiringDescriptor()
    {
        const string url = "https://documents.example/item?sig=%41+%2B";
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = async (request, _) =>
        {
            if (request.Operation == FederationOperation.Document)
            {
                return FederationReadResult.FromExternalDocument("/dirs/g/files/shared/versions/v1", source.Context,
                    RegistryJson.Parse("""{"kind":"external","uri":"https://documents.example/item?sig=%41+%2B"}""").RootElement);
            }
            var result = await source.ReadDefault(request);
            if (request.Operation != FederationOperation.Entity ||
                request.Target != "/dirs/g/files/shared/versions/v1")
            {
                return result;
            }
            var envelope = JsonNode.Parse(result.Metadata.GetRawText())!.AsObject();
            envelope["entity"]!["fileurl"] = url;
            return FederationReadResult.FromMetadata(result.SelectedXid, result.Context,
                RegistryJson.Parse(envelope.ToJsonString()).RootElement);
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        const string version = "/registry/dirs/g/files/shared/versions/v1";
        foreach (var suffix in new[] { "$details", "$doc?inline=file&binary" })
        {
            using var response = await client.GetAsync(version + suffix);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var metadata = await BridgeFixture.Json(response);
            await Assert.That(metadata.GetProperty("fileurl").GetString()).IsEqualTo(url);
            await Assert.That(metadata.TryGetProperty("file", out _)).IsFalse();
            await Assert.That(metadata.TryGetProperty("filebase64", out _)).IsFalse();
        }
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        using var redirect = await client.GetAsync(version);
        await Assert.That(redirect.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
    }

    [Test]
    [Arguments("/registry/dirs/g/files/shared/versions/v1$doc?inline=file&binary", 501, "source_unsupportedoperation")]
    [Arguments("/registry/dirs/g/files/shared/versions/v1$details?filter=file", 502, "query_source_incomplete")]
    public async Task UnmodeledExternalDescriptorCannotProduceInlineOrQueryFacts(
        string path, int status, string code)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = (request, _) => request.Operation == FederationOperation.Document
            ? ValueTask.FromResult(FederationReadResult.FromExternalDocument("/dirs/g/files/shared/versions/v1", source.Context,
                RegistryJson.Parse("""{"kind":"external","uri":"https://documents.example/item"}""").RootElement))
            : source.ReadDefault(request);
        var later = new ControlledSource("later", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()]);
        using var client = BridgeFixture.Client(app);

        using var response = await client.GetAsync(path);

        await Assert.That((int)response.StatusCode).IsEqualTo(status);
        var problem = await BridgeFixture.Json(response);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo(code);
        await Assert.That(problem.TryGetProperty("fileurl", out _)).IsFalse();
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await later.AssertOnlySiblingChecksAsync();
    }

    private static ControlledSource DocumentSource(byte[] bytes, string contentType)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = async (request, _) =>
        {
            if (request.Operation == FederationOperation.Document)
            {
                return FederationReadResult.FromDocument("/dirs/g/files/shared/versions/v1", source.Context, new FederationDocument(bytes, contentType));
            }
            var read = await source.ReadDefault(request);
            var value = JsonNode.Parse(read.Metadata.GetRawText())!.AsObject();
            if (value["entity"] is JsonObject entity && entity.ContainsKey("contenttype")) { entity["contenttype"] = contentType; }
            if (value["entities"] is JsonObject entities)
            {
                foreach (var item in entities)
                {
                    if (item.Value is JsonObject member && member.ContainsKey("contenttype")) { member["contenttype"] = contentType; }
                }
            }
            return FederationReadResult.FromMetadata(read.SelectedXid, read.Context, RegistryJson.Parse(value.ToJsonString()).RootElement);
        };
        return source;
    }
}
