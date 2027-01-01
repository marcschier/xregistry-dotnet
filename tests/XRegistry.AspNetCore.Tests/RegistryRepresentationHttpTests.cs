// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryRepresentationHttpTests
{
    [Test]
    [Arguments("detailsurl")]
    [Arguments("txid")]
    public async Task DocumentResponseCannotOverwriteAnExtensionWithAControlHeader(string name)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file",
              "attributes":{"detailsurl":"string","txid":"string"}}}}}}
            """));
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: model, persistence: store);
        const string path = "/teams/g/files/f";
        using var before = await store.ReadSnapshotAsync();
        using var put = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StringContent("content") };
        put.Headers.Add("xRegistry-" + name, "extension");
        using var rejected = await host.Client.SendAsync(put);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("header_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        using var created = await host.Client.PutAsync(path + "$details", Json($$"""{"{{name}}":"extension","file":"content"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var details = RegistryJson.Parse(await host.Client.GetByteArrayAsync(path + "$details")).RootElement;
        await Assert.That(details.GetProperty(name).GetString()).IsEqualTo("extension");
        using var read = await host.Client.GetAsync(path);
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await read.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("header_error");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OrdinaryResourcesAlwaysExposeANonemptyVersionsCollection(bool document)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        var resource = document ? "/teams/g/files/f" : "/teams/g/notes/n";
        var metadataPath = document ? resource + "$details" : resource;
        using var created = await host.Client.PutAsync(metadataPath, Json("{}"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var response = await host.Client.GetAsync(metadataPath);
        var metadata = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("versionscount").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(metadata.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(metadata.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://public.example/registry" + resource + "/versions");

        using var standalone = await host.Client.GetAsync(resource + "/versions");
        await Assert.That(standalone.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var versions = RegistryJson.Parse(await standalone.Content.ReadAsByteArrayAsync()).RootElement;
        var createdVersion = versions.EnumerateObject().Single();
        await Assert.That(createdVersion.Value.GetProperty("isdefault").GetBoolean()).IsTrue();
        var version = resource + "/versions/" + createdVersion.Name;
        await Assert.That(createdVersion.Value.GetProperty("xid").GetString()).IsEqualTo(version);

        using var inlined = await host.Client.GetAsync(resource + "$doc?inline=versions");
        await Assert.That(inlined.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var view = RegistryJson.Parse(await inlined.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(view.GetProperty("versionsurl").GetString()).IsEqualTo("#/versions");
        await Assert.That(view.GetProperty("versions").EnumerateObject().Single().Value.GetProperty("xid").GetString())
            .IsEqualTo(version);

        using var deleted = await host.Client.DeleteAsync(version);
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        using var removedResource = await host.Client.GetAsync(metadataPath);
        using var removedVersions = await host.Client.GetAsync(resource + "/versions");
        await Assert.That(removedResource.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(removedVersions.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceProjectionKeepsItsIdentityAndWritesToTheSelectedDefault(bool documentView)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string resource = "/teams/g/files/f";
        const string root = "https://public.example/registry";
        const string defaultVersion = resource + "/versions/1";
        const string otherVersion = resource + "/versions/2";
        using var created = await host.Client.PutAsync(resource + "$details",
            Json("""{"versions":{"1":{"name":"first"},"2":{"name":"second"}}}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var sticky = await host.Client.PatchAsync(resource + "/meta",
            Json("""{"defaultversionsticky":true,"defaultversionid":"1","self":"https://ignored.invalid"}"""));
        await Assert.That(sticky.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var changed = await host.Client.PatchAsync(resource + "$details",
            Json("""{"name":"selected only","self":"https://ignored.invalid","xid":"/teams/other"}"""));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var written = RegistryJson.Parse(await changed.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(written.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(written.GetProperty("name").GetString()).IsEqualTo("selected only");
        using var versionWrite = await host.Client.PatchAsync(defaultVersion + "$details",
            Json("""{"self":"https://ignored.invalid"}"""));
        await Assert.That(versionWrite.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var view = documentView ? "$doc" : "$details";
        var value = await Get(resource + view);
        await Assert.That(value.GetProperty("fileid").GetString()).IsEqualTo("f");
        await Assert.That(value.GetProperty("xid").GetString()).IsEqualTo(resource);
        await Assert.That(value.GetProperty("self").GetString()).IsEqualTo(documentView ? "#" : root + resource + "$details");
        await Assert.That(value.TryGetProperty("versionid", out _)).IsEqualTo(!documentView);
        await Assert.That(value.TryGetProperty("name", out _)).IsEqualTo(!documentView);
        var retained = await Get(defaultVersion + view);
        await Assert.That(retained.GetProperty("xid").GetString()).IsEqualTo(defaultVersion);
        await Assert.That(retained.GetProperty("self").GetString()).IsEqualTo(documentView ? "#" : root + defaultVersion + "$details");
        await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("selected only");
        var other = await Get(otherVersion + view);
        await Assert.That(other.GetProperty("name").GetString()).IsEqualTo("second");
        await Assert.That(other.GetProperty("isdefault").GetBoolean()).IsFalse();
        var meta = await Get(resource + "/meta" + view);
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo(documentView ? "#" : root + resource + "/meta");

        async Task<System.Text.Json.JsonElement> Get(string path)
        {
            using var response = await host.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            return RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupCommonMetadataUsesCanonicalIdentityInBothViews(bool documentView)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string path = "/teams/g";
        const string canonical = "https://public.example/registry" + path;
        using var created = await host.Client.PutAsync(path, Json("""{"name":"initial"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var creation = RegistryJson.Parse(await created.Content.ReadAsByteArrayAsync()).RootElement;
        var createdAt = creation.GetProperty("createdat").GetString();
        var modifiedAt = creation.GetProperty("modifiedat").GetString();
        var originalEpoch = creation.GetProperty("epoch").GetUInt64();
        await Assert.That(DateTimeOffset.TryParse(createdAt, out _)).IsTrue();
        await Assert.That(DateTimeOffset.TryParse(modifiedAt, out _)).IsTrue();

        using var updated = await host.Client.PatchAsync(path,
            Json("""{"name":"updated","self":"https://ignored.invalid","xid":"/teams/other"}"""));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var update = RegistryJson.Parse(await updated.Content.ReadAsByteArrayAsync()).RootElement;
        using var selected = await host.Client.GetAsync(path + (documentView ? "$doc" : ""));
        await Assert.That(selected.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var group = RegistryJson.Parse(await selected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(group.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That(group.GetProperty("xid").GetString()).IsEqualTo(path);
        await Assert.That(group.GetProperty("self").GetString()).IsEqualTo(documentView ? "#" : canonical);
        await Assert.That(group.GetProperty("name").GetString()).IsEqualTo("updated");
        var epoch = group.GetProperty("epoch").GetUInt64();
        await Assert.That(epoch).IsGreaterThan(originalEpoch);
        await Assert.That(epoch).IsEqualTo(update.GetProperty("epoch").GetUInt64());
        await Assert.That(group.GetProperty("createdat").GetString()).IsEqualTo(createdAt);
        await Assert.That(group.GetProperty("modifiedat").GetString()).IsEqualTo(update.GetProperty("modifiedat").GetString());
    }

    [Test]
    [Arguments("GET", false)]
    [Arguments("GET", true)]
    [Arguments("HEAD", false)]
    [Arguments("HEAD", true)]
    [Arguments("PUT", false)]
    [Arguments("POST", false)]
    public async Task DocumentResponseUsesAttachmentFilenameAndNativeMediaType(string verb, bool exactVersion)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string path = "/teams/g/files/Pump%3A202";
        using var created = await host.Client.PutAsync(path + "$details", Json("""
            {"filebase64":"AAE=","contenttype":"application/example; profile=\"a%20b\""}
            """));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        const string mediaType = "application/example; profile=\"a%20b\"";
        using var request = new HttpRequestMessage(new HttpMethod(verb), path + (exactVersion ? "/versions/1" : ""));
        if (verb is "PUT" or "POST")
        {
            request.Content = new ByteArrayContent([0, 1]);
            request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(mediaType);
        }
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.IsSuccessStatusCode).IsTrue();
        await Assert.That(response.Content.Headers.ContentDisposition?.DispositionType).IsEqualTo("attachment");
        await Assert.That(response.Content.Headers.NonValidated["Content-Disposition"].ToString())
            .IsEqualTo("attachment; filename=\"Pump:202\"");
        await Assert.That(response.Content.Headers.ContentType?.ToString()).IsEqualTo(mediaType);
    }

    [Test]
    [Arguments("\"\" label", " label", "%20label")]
    [Arguments("label \"\"", "label ", "label%20")]
    public async Task DocumentHeadersPreserveSpacesBesideEmptyQuotedGroups(string wire, string expected, string encoded)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string path = "/teams/g/files/f/versions/1";
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new ByteArrayContent([42])
        };
        request.Headers.TryAddWithoutValidation("xRegistry-description", wire);
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var details = await host.Client.GetAsync(path + "$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("description").GetString()).IsEqualTo(expected);

        using var document = await host.Client.GetAsync(path);
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(document.Headers.GetValues("xRegistry-description").Single()).IsEqualTo(encoded);
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("2A");
    }

    [Test]
    public async Task ComplexVersionMetadataIsWritableThroughDetailsButNeverProjectedAsDocumentHeaders()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file","attributes":{
              "items":{"type":"array","item":{"type":"string"}},
              "settings":{"type":"object","attributes":{"enabled":{"type":"boolean"}}},
              "entries":{"type":"map","item":{"type":"object","attributes":{"enabled":{"type":"boolean"}}}}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        const string path = "/teams/g/files/f";
        using var created = await host.Client.PutAsync(path, new ByteArrayContent([42]));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var updated = await host.Client.PatchAsync(path + "$details",
            Json("""{"items":["first"],"settings":{"enabled":true},"entries":{"a":{"enabled":false}}}"""));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);

        foreach (var target in new[] { path, path + "/versions/1" })
        {
            using var raw = await host.Client.GetAsync(target);
            await Assert.That(raw.StatusCode).IsEqualTo(HttpStatusCode.OK);
            foreach (var header in raw.Headers)
            {
                await Assert.That(header.Key.StartsWith("xRegistry-items", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.StartsWith("xRegistry-settings", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.StartsWith("xRegistry-entries", StringComparison.OrdinalIgnoreCase)).IsFalse();
            }
            await Assert.That(Convert.ToHexString(await raw.Content.ReadAsByteArrayAsync())).IsEqualTo("2A");

            using var details = await host.Client.GetAsync(target + "$details");
            await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(metadata.GetProperty("items")[0].GetString()).IsEqualTo("first");
            await Assert.That(metadata.GetProperty("settings").GetProperty("enabled").GetBoolean()).IsTrue();
            await Assert.That(metadata.GetProperty("entries").GetProperty("a").GetProperty("enabled").GetBoolean()).IsFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentPatchRequiresDetailsAndDoesNotChangeTheDocument(bool exactVersion)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string resource = "/teams/g/files/Pump%3A202";
        using var created = await host.Client.PutAsync(resource + "$details",
            Json("""{"filebase64":"AAE=","description":"optional metadata"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var path = exactVersion ? resource + "/versions/1" : resource;
        using var rejected = await host.Client.PatchAsync(path, new ByteArrayContent([42]));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("view_required");
        await Assert.That(rejected.Content.Headers.ContentDisposition).IsNull();

        using var patched = await host.Client.PatchAsync(path + "$details", Json("""{"name":"changed metadata"}"""));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await patched.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("name").GetString()).IsEqualTo("changed metadata");
        await Assert.That(metadata.GetProperty("description").GetString()).IsEqualTo("optional metadata");
        await Assert.That(patched.Content.Headers.ContentDisposition).IsNull();
        using var replaced = await host.Client.PutAsync(path + "$details", Json("""{"name":"replacement"}"""));
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        foreach (var response in new[] { patched, replaced })
        {
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        }
        var replacement = RegistryJson.Parse(await replaced.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(replacement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(replacement.GetProperty("name").GetString()).IsEqualTo("replacement");
        await Assert.That(replacement.TryGetProperty("description", out _)).IsFalse();
        using var document = await host.Client.GetAsync(path);
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("0001");
        await Assert.That(document.Content.Headers.NonValidated["Content-Disposition"].ToString())
            .IsEqualTo("attachment; filename=\"Pump:202\"");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task VersionWriteResponseMatchesGetAndHonorsRequestedInlining(bool patch, bool inline)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var seeded = await host.Client.PutAsync("/teams/g/files/f", new ByteArrayContent([1]));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);
        const string details = "/teams/g/files/f/versions/v2$details";
        var target = details + (inline ? "?inline=file&binary" : "");

        foreach (var create in new[] { true, false })
        {
            using var request = new HttpRequestMessage(patch ? HttpMethod.Patch : HttpMethod.Put, target)
            {
                Content = Json(create ? """{"name":"new","filebase64":"AP8="}""" : """{"name":"updated"}""")
            };
            using var written = await host.Client.SendAsync(request);
            await Assert.That(written.StatusCode).IsEqualTo(create ? HttpStatusCode.Created : HttpStatusCode.OK);
            using var read = await host.Client.GetAsync(target);
            await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(written.Content.Headers.ContentType?.ToString()).IsEqualTo(read.Content.Headers.ContentType?.ToString());
            var content = await written.Content.ReadAsStringAsync();
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(content),
                JsonNode.Parse(await read.Content.ReadAsStringAsync()))).IsTrue();
            var version = RegistryJson.Parse(content).RootElement;
            await Assert.That(version.GetProperty("name").GetString()).IsEqualTo(create ? "new" : "updated");
            await Assert.That(version.TryGetProperty("file", out _)).IsFalse();
            await Assert.That(version.TryGetProperty("filebase64", out var encoded)).IsEqualTo(inline);
            if (inline)
            {
                await Assert.That(encoded.GetString()).IsEqualTo("AP8=");
            }

            var location = create ? version.GetProperty("self").GetString() : null;
            await Assert.That(written.Headers.Location?.AbsoluteUri).IsEqualTo(location);
            await Assert.That(written.Content.Headers.ContentLocation?.AbsoluteUri).IsEqualTo(location);
        }
    }

    [Test]
    [Arguments(false, "/teams/g")]
    [Arguments(true, "/teams/g")]
    [Arguments(false, "/teams/g/files/f$details")]
    [Arguments(true, "/teams/g/files/f$details")]
    public async Task MetadataCreationLocationMatchesTheEntitySelf(bool patch, string path)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        var method = patch ? HttpMethod.Patch : HttpMethod.Put;
        using var create = new HttpRequestMessage(method, path) { Content = Json("""{"name":"new"}""") };
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var self = RegistryJson.Parse(await created.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("self").GetString();
        await Assert.That(created.Headers.Location).IsNotNull();
        await Assert.That(created.Headers.Location?.AbsoluteUri).IsEqualTo(self);
        using var read = await host.Client.GetAsync(path);
        await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await read.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("self").GetString()).IsEqualTo(self);

        using var update = new HttpRequestMessage(method, path) { Content = Json("""{"name":"updated"}""") };
        using var updated = await host.Client.SendAsync(update);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(updated.Headers.Location).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelEndpointsAndInlineReturnDistinctFullAndAuthoredModels(bool replace)
    {
        const string initial = """
            {"description":"initial","groups":{"teams":{"singular":"team","resources":{
              "notes":{"singular":"note","hasdocument":false},"files":{"singular":"file"}
            }}}}
            """;
        const string replacement = """
            {"description":"replacement","groups":{"teams":{"singular":"team","resources":{
              "notes":{"singular":"note","hasdocument":false},"files":{"singular":"file"}
            }}}}
            """;
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse(initial)),
            httpOptions: new() { MountPath = "/catalog" });
        if (replace)
        {
            using var updated = await host.Client.PutAsync("/catalog/modelsource", Json(replacement));
            await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        using var sourceResponse = await host.Client.GetAsync("/catalog/modelsource");
        await Assert.That(sourceResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(sourceResponse.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(sourceResponse.Content.Headers.ContentType.CharSet).IsEqualTo("utf-8");
        var source = RegistryJson.Parse(await sourceResponse.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(source.GetRawText()),
            JsonNode.Parse(replace ? replacement : initial))).IsTrue();
        await Assert.That(source.TryGetProperty("attributes", out _)).IsFalse();

        using var modelResponse = await host.Client.GetAsync("/catalog/model");
        await Assert.That(modelResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(modelResponse.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(modelResponse.Content.Headers.ContentType.CharSet).IsEqualTo("utf-8");
        var model = RegistryJson.Parse(await modelResponse.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(model.GetProperty("description").GetString()).IsEqualTo(replace ? "replacement" : "initial");
        var registry = model.GetProperty("attributes");
        var group = model.GetProperty("groups").GetProperty("teams");
        var resources = group.GetProperty("resources");
        await Assert.That(registry.GetProperty("registryid").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(group.GetProperty("singular").GetString()).IsEqualTo("team");
        foreach (var name in new[] { "model", "modelsource" })
        {
            var definition = registry.GetProperty(name);
            await Assert.That(definition.GetProperty("type").GetString()).IsEqualTo("object");
            await Assert.That(definition.GetProperty("attributes").GetProperty("*").GetProperty("type").GetString())
                .IsEqualTo("any");
        }

        foreach (var (attributes, collection) in new[]
        {
            (registry, "teams"),
            (group.GetProperty("attributes"), "notes"),
            (group.GetProperty("attributes"), "files"),
            (resources.GetProperty("notes").GetProperty("resourceattributes"), "versions"),
            (resources.GetProperty("files").GetProperty("resourceattributes"), "versions")
        })
        {
            await Assert.That(attributes.GetProperty(collection).GetProperty("type").GetString()).IsEqualTo("map");
            await Assert.That(attributes.GetProperty(collection + "url").GetProperty("type").GetString()).IsEqualTo("url");
            await Assert.That(attributes.GetProperty(collection + "count").GetProperty("type").GetString()).IsEqualTo("uinteger");
        }

        foreach (var (plural, singular, hasDocument) in new[] { ("notes", "note", false), ("files", "file", true) })
        {
            var resource = resources.GetProperty(plural);
            var projection = resource.GetProperty("resourceattributes");
            await Assert.That(projection.GetProperty("meta").GetProperty("type").GetString()).IsEqualTo("object");
            await Assert.That(projection.GetProperty("metaurl").GetProperty("type").GetString()).IsEqualTo("url");
            var version = resource.GetProperty("attributes");
            foreach (var name in new[] { singular, singular + "url", singular + "base64" })
            {
                await Assert.That(version.TryGetProperty(name, out _)).IsEqualTo(hasDocument);
            }
        }
        var expectedModel = RegistryModel.Compile(RegistryJson.Parse(replace ? replacement : initial)).EffectiveModel.RootElement;
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(model.GetRawText()),
            JsonNode.Parse(expectedModel.GetRawText()))).IsTrue();

        using var inlineResponse = await host.Client.GetAsync("/catalog?inline=model,modelsource");
        await Assert.That(inlineResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var inline = RegistryJson.Parse(await inlineResponse.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(inline.GetProperty("model").GetRawText()),
            JsonNode.Parse(model.GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(inline.GetProperty("modelsource").GetRawText()),
            JsonNode.Parse(source.GetRawText()))).IsTrue();
    }

    [Test]
    [Arguments(false, "capabilities")]
    [Arguments(false, "model")]
    [Arguments(false, "modelsource")]
    [Arguments(true, "capabilities")]
    [Arguments(true, "model")]
    [Arguments(true, "modelsource")]
    public async Task RegistryViewsInlineOnlyTheRequestedConfiguration(bool document, string selected)
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            httpOptions: new() { MountPath = "/catalog" });
        var view = document ? "/catalog/$doc" : "/catalog";
        using var baseline = await host.Client.GetAsync(view);
        using var inline = await host.Client.GetAsync(view + "?inline=" + selected);
        using var direct = await host.Client.GetAsync("/catalog/" + selected);
        await Assert.That(baseline.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(inline.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(direct.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var baselineRoot = RegistryJson.Parse(await baseline.Content.ReadAsByteArrayAsync()).RootElement;
        var inlineRoot = RegistryJson.Parse(await inline.Content.ReadAsByteArrayAsync()).RootElement;
        foreach (var attribute in new[] { "capabilities", "model", "modelsource" })
        {
            await Assert.That(baselineRoot.TryGetProperty(attribute, out _)).IsFalse();
            await Assert.That(inlineRoot.TryGetProperty(attribute, out _)).IsEqualTo(attribute == selected);
        }

        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(inlineRoot.GetProperty(selected).GetRawText()),
            JsonNode.Parse(await direct.Content.ReadAsStringAsync()))).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryViewsIncludeTimestampsAndEmptyModeledGroupCollections(bool document)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"teams":{"singular":"team"},"projects":{"singular":"project"}}}"""));
        await using var host = await HttpTests.TestHost.StartAsync(model: model, useBoundPublicRoot: true);
        using var created = await host.Client.PutAsync("/teams/engineering", Json("{}"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        var path = document ? "/$doc?inline=teams,projects" : "/?inline=teams,projects";
        using var before = await host.Client.GetAsync(document ? "/$doc" : "/");
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var baseline = RegistryJson.Parse(await before.Content.ReadAsByteArrayAsync()).RootElement;
        var createdAt = baseline.GetProperty("createdat").GetDateTimeOffset();
        var modifiedAt = baseline.GetProperty("modifiedat").GetDateTimeOffset();
        await Assert.That(baseline.TryGetProperty("teams", out _)).IsFalse();
        await Assert.That(baseline.TryGetProperty("projects", out _)).IsFalse();
        if (!document)
        {
            await Assert.That(baseline.GetProperty("teamsurl").GetString())
                .IsEqualTo(new Uri(host.Client.BaseAddress!, "teams").AbsoluteUri);
            await Assert.That(baseline.GetProperty("projectsurl").GetString())
                .IsEqualTo(new Uri(host.Client.BaseAddress!, "projects").AbsoluteUri);
        }

        using var updated = await host.Client.PatchAsync("/", Json("""{"name":"Registry with an empty collection"}"""));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var response = await host.Client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var root = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("Registry with an empty collection");
        await Assert.That(root.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(createdAt);
        await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsGreaterThanOrEqualTo(modifiedAt);
        await Assert.That(root.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
        await Assert.That(root.GetProperty("teams").GetProperty("engineering").GetProperty("teamid").GetString())
            .IsEqualTo("engineering");
        await Assert.That(root.GetProperty("projectscount").GetInt32()).IsEqualTo(0);
        await Assert.That(root.GetProperty("projects").GetRawText()).IsEqualTo("{}");
        await Assert.That(root.GetProperty("projectsurl").GetString())
            .IsEqualTo(document ? "#/projects" : new Uri(host.Client.BaseAddress!, "projects").AbsoluteUri);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryWritesCannotReplaceTheReportedSpecificationVersionOrEffectiveModel(bool replace)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var initial = await host.Client.GetAsync("/model");
        await Assert.That(initial.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var effectiveModel = JsonNode.Parse(await initial.Content.ReadAsStringAsync());
        using var request = new HttpRequestMessage(replace ? HttpMethod.Put : HttpMethod.Patch, "/")
        {
            Content = Json("""
                {"name":"client update","specversion":"","model":{"groups":{"fake":{"singular":"fake"}}}}
                """)
        };
        using var written = await host.Client.SendAsync(request);
        await Assert.That(written.StatusCode).IsEqualTo(HttpStatusCode.OK);

        foreach (var path in new[] { "/?inline=model", "/$doc?inline=model" })
        {
            using var response = await host.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var root = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("client update");
            await Assert.That(root.GetProperty("specversion").GetString()).IsEqualTo("1.0-rc4");
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(root.GetProperty("model").GetRawText()),
                effectiveModel)).IsTrue();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientCanSubmitAuthoredOrLocallyResolvedModelSource(bool resolveLocally)
    {
        var authored = RegistryJson.Parse("""
            {"groups":{
              "templates":{"singular":"template","resources":{"notes":{"singular":"note","hasdocument":false}}},
              "teams":{"singular":"team","resources":{"notes":{"$include":"#/groups/templates/resources/notes"}}}
            }}
            """);
        var submitted = resolveLocally ? RegistryModel.Compile(authored).ResolvedSource : authored;
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse("{}")),
            httpOptions: new() { MountPath = "/catalog" });
        using var client = new XRegistryHttpClient(new Uri(host.Client.BaseAddress!, "catalog/"),
            new() { AllowLoopbackHttp = true });
        using var written = await client.SendAsync(HttpMethod.Put, "modelsource",
            Encoding.UTF8.GetBytes(submitted.RootElement.GetRawText()), "application/json");
        await Assert.That(written.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var source = await client.SendAsync(HttpMethod.Get, "modelsource");
        await Assert.That(source.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var retained = await source.ReadMetadataAsync();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(retained.RootElement.GetRawText()),
            JsonNode.Parse(submitted.RootElement.GetRawText()))).IsTrue();
        var retainedType = retained.RootElement.GetProperty("groups").GetProperty("teams")
            .GetProperty("resources").GetProperty("notes");
        await Assert.That(retainedType.TryGetProperty("$include", out _)).IsEqualTo(!resolveLocally);

        using var effective = await client.SendAsync(HttpMethod.Get, "model");
        await Assert.That(effective.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var expanded = await effective.ReadMetadataAsync();
        var resource = expanded.RootElement.GetProperty("groups").GetProperty("teams")
            .GetProperty("resources").GetProperty("notes");
        await Assert.That(resource.TryGetProperty("$include", out _)).IsFalse();
        await Assert.That(resource.GetProperty("singular").GetString()).IsEqualTo("note");
        await Assert.That(resource.GetProperty("attributes").GetProperty("versionid").GetProperty("required").GetBoolean())
            .IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedCapabilityWritesPreserveTheEnabledConfiguration(bool patch)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true, persistence: store);
        const string path = "/capabilities";
        var before = await host.Client.GetStringAsync(path);
        using var snapshot = await store.ReadSnapshotAsync();

        foreach (var (body, code) in new[]
        {
            ("""{"shortself":true,"available":{"model":{"mutable":true}}}""", "capability_error"),
            ("""{"shortself":true,"unknowncapability":true}""", "capability_unknown")
        })
        {
            using var invalid = new HttpRequestMessage(patch ? HttpMethod.Patch : HttpMethod.Put, path) { Content = Json(body) };
            using var rejected = await host.Client.SendAsync(invalid);
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo(code);
            await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);
            using var retained = await store.ReadSnapshotAsync();
            await Assert.That(retained.Generation).IsEqualTo(snapshot.Generation);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyInitialModelSourceReturnsAnObjectRatherThanAnEmptyBody(bool persistRegistry)
    {
        var modelDefinition = RegistryModel.Compile(RegistryJson.Parse("{}"));
        var store = new InMemoryRegistryPersistence();
        if (persistRegistry)
        {
            await using var writer = await HttpTests.TestHost.StartAsync(model: modelDefinition, persistence: store);
            using var patch = await writer.Client.PatchAsync("/", Json("""{"name":"persisted"}"""));
            await Assert.That(patch.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }
        await using var host = await HttpTests.TestHost.StartAsync(model: modelDefinition, persistence: store);
        if (persistRegistry)
        {
            var registry = RegistryJson.Parse(await host.Client.GetStringAsync("/")).RootElement;
            await Assert.That(registry.GetProperty("name").GetString()).IsEqualTo("persisted");
        }
        using var source = await host.Client.GetAsync("/modelsource");
        await Assert.That(source.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await source.Content.ReadAsStringAsync()).IsEqualTo("{}");
        await Assert.That(source.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        await Assert.That(source.Content.Headers.ContentType.CharSet).IsEqualTo("utf-8");

        using var modelResponse = await host.Client.GetAsync("/model");
        await Assert.That(modelResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var model = RegistryJson.Parse(await modelResponse.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(model.GetProperty("attributes").GetProperty("registryid").GetProperty("type").GetString())
            .IsEqualTo("string");
    }

    [Test]
    [Arguments("", "missing_body")]
    [Arguments("null", "bad_request")]
    [Arguments("[]", "bad_request")]
    [Arguments("42", "bad_request")]
    [Arguments("\"text\"", "bad_request")]
    [Arguments("true", "bad_request")]
    [Arguments("false", "bad_request")]
    public async Task ModelSourceRejectsEmptyOrNonObjectBodiesWithoutChangingTheModel(string body, string code)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var beforeResponse = await host.Client.GetAsync("/modelsource");
        await Assert.That(beforeResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var before = await beforeResponse.Content.ReadAsStringAsync();
        using var beforeModelResponse = await host.Client.GetAsync("/model");
        await Assert.That(beforeModelResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var beforeModel = JsonNode.Parse(await beforeModelResponse.Content.ReadAsStringAsync());

        using var rejected = await host.Client.PutAsync("/modelsource", Json(body));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo(code);

        using var afterResponse = await host.Client.GetAsync("/modelsource");
        await Assert.That(afterResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await afterResponse.Content.ReadAsStringAsync()).IsEqualTo(before);
        using var afterModelResponse = await host.Client.GetAsync("/model");
        await Assert.That(afterModelResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(JsonNode.DeepEquals(beforeModel,
            JsonNode.Parse(await afterModelResponse.Content.ReadAsStringAsync()))).IsTrue();
        using var reset = await host.Client.PutAsync("/modelsource", Json("{}"));
        await Assert.That(reset.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var empty = await host.Client.GetAsync("/modelsource");
        await Assert.That(await empty.Content.ReadAsStringAsync()).IsEqualTo("{}");
    }

    [Test]
    [Arguments("", false, false)]
    [Arguments("", true, false)]
    [Arguments("", false, true)]
    [Arguments("", true, true)]
    [Arguments("/teams/g", false, false)]
    [Arguments("/teams/g", true, false)]
    [Arguments("/teams/g", false, true)]
    [Arguments("/teams/g", true, true)]
    public async Task MappedCollectionsOnlyResponseKeepsNestedShortSelf(string path, bool shortSelf, bool doc)
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true,
            httpOptions: new() { MountPath = "/catalog" });
        using var configured = await host.Client.PatchAsync("/catalog/capabilities",
            Json(shortSelf ? """{"shortself":true}""" : """{"shortself":false}"""));
        await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var note = await host.Client.PutAsync("/catalog/teams/g/notes/n", Json("""{"name":"Nested note"}"""));
        await Assert.That(note.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var file = await host.Client.PutAsync("/catalog/teams/g/files/f$details", Json("""
            {"contenttype":"application/json","file":{"shortself":"domain short","formatvalidatedreason":"domain reason"}}
            """));
        await Assert.That(file.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var response = await host.Client.GetAsync("/catalog" + (path.Length == 0 ? "/" : path) + (doc ? "$doc" : "") + "?collections");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var top = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(top.EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(path.Length == 0 ? ["teams"] : ["notes", "files"], StringComparer.Ordinal);
        var group = path.Length == 0 ? top.GetProperty("teams").GetProperty("g") : top;
        if (path.Length == 0)
        {
            await Assert.That(group.GetProperty("teamid").GetString()).IsEqualTo("g");
            await Assert.That(group.TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        }
        var resource = group.GetProperty("notes").GetProperty("n");
        await Assert.That(resource.TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        await Assert.That(resource.GetProperty("meta").TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        var version = resource.GetProperty("versions").GetProperty("1");
        await Assert.That(version.TryGetProperty("shortself", out _)).IsEqualTo(shortSelf && !doc);
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("Nested note");
        var documentResource = group.GetProperty("files").GetProperty("f");
        var document = (doc ? documentResource.GetProperty("versions").GetProperty("1") : documentResource).GetProperty("file");
        await Assert.That(document.GetProperty("shortself").GetString()).IsEqualTo("domain short");
        await Assert.That(document.GetProperty("formatvalidatedreason").GetString()).IsEqualTo("domain reason");
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
    }

    [Test]
    [Arguments("/teams/g/files/f/versions/1", "")]
    [Arguments("/teams/g/files/f/versions", "1")]
    [Arguments("/teams/g/files/f", "versions/1")]
    [Arguments("", "teams/g/files/f/versions/1")]
    public async Task MappedDocVersionsOmitReasonsWithoutChangingApiValidation(string path, string location)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: ValidatingModel,
            httpOptions: new() { MountPath = "/catalog" });
        using var created = await host.Client.PutAsync("/catalog/teams/g/files/f$details", Json("""
            {"format":"unregistered/v1","contenttype":"application/octet-stream",
             "filebase64":"AP8=","meta":{"compatibility":"backward"}}
            """));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        const string versionPath = "/catalog/teams/g/files/f/versions/1$details";
        using var beforeResponse = await host.Client.GetAsync(versionPath);
        await Assert.That(beforeResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var before = RegistryJson.Parse(await beforeResponse.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(before.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(before.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(before.GetProperty("formatvalidatedreason").GetString()).IsNotNullOrEmpty();
        await Assert.That(before.GetProperty("compatibilityvalidatedreason").GetString()).IsNotNullOrEmpty();

        using var response = await host.Client.GetAsync("/catalog" + (path.Length == 0 ? "/" : path) + "$doc?inline=*");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
        var value = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        foreach (var part in location.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            value = value.GetProperty(part);
        }
        await Assert.That(value.TryGetProperty("formatvalidated", out _)).IsFalse();
        await Assert.That(value.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(value.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(value.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        await Assert.That(value.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(value.GetProperty("filebase64").GetString()).IsEqualTo("AP8=");
        using var afterResponse = await host.Client.GetAsync(versionPath);
        await Assert.That(RegistryJson.Parse(await afterResponse.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(before.GetRawText());
        using var bytes = await host.Client.GetAsync("/catalog/teams/g/files/f/versions/1");
        await Assert.That(bytes.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await bytes.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF");
    }

    [Test]
    public async Task MappedDocReadsStillRequireVersionAuthorization()
    {
        var policy = new VersionPolicy();
        await using var host = await HttpTests.TestHost.StartAsync(model: ValidatingModel, policy: policy);
        using var created = await host.Client.PutAsync("/teams/g/files/f$details", Json("""
            {"format":"unregistered/v1","filebase64":"AP8=","meta":{"compatibility":"backward"}}
            """));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        policy.HideVersions = true;
        using var denied = await host.Client.GetAsync("/teams/g/files/f/versions/1$doc");
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        var problem = RegistryJson.Parse(await denied.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("forbidden");
        await Assert.That(problem.TryGetProperty("formatvalidatedreason", out _)).IsFalse();
        await Assert.That(problem.TryGetProperty("filebase64", out _)).IsFalse();
    }

    [Test]
    public async Task MappedCollectionsProjectionCannotBypassTheResponseByteBudget()
    {
        var persistence = new InMemoryRegistryPersistence();
        await using (var setup = await HttpTests.TestHost.StartAsync(persistence: persistence, allowCapabilityUpdates: true))
        {
            using var configured = await setup.Client.PatchAsync("/capabilities", Json("""{"shortself":true}"""));
            await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using var created = await setup.Client.PutAsync("/teams/g/notes/n", Json("""{"name":"Retained note"}"""));
            await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        }
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence,
            allowCapabilityUpdates: true, limits: new() { MaxResponseBytes = 128 });
        using var rejected = await host.Client.GetAsync("/?collections");
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.NotAcceptable);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(problem.TryGetProperty("teams", out _)).IsFalse();
        await Assert.That(rejected.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
    }

    private static RegistryModel ValidatingModel => RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"teams":{"singular":"team","resources":{"files":{
          "singular":"file","validateformat":true,"validatecompatibility":true
        }}}}}
        """));

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private sealed class VersionPolicy : IRegistryAuthorizationPolicy
    {
        internal bool HideVersions { get; set; }
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(!HideVersions || access != RegistryAccess.Read || path.Kind != RegistryPathKind.Version);
    }
}
