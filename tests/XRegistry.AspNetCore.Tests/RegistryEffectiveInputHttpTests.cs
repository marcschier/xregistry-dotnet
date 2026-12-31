// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryEffectiveInputHttpTests
{
    private static readonly RegistryModel s_multiGroupModel = RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"teams":{"singular":"team"},"projects":{"singular":"project"}}}
        """));

    [Test]
    public async Task MountedRegistryUsesTheSamePrefixAndRootLinkForAllRouteFamilies()
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            pathBase: "/proxy", httpOptions: new() { MountPath = "/catalog" });
        const string prefix = "/proxy/catalog";
        const string link = "<https://public.example/registry>;rel=xregistry-root";
        const string resource = "/teams/g/files/f";
        using var created = await host.Client.PutAsync(prefix + resource, new ByteArrayContent([42]));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        foreach (var route in new[]
        {
            "", "/export", "/capabilities", "/capabilitiesoffered", "/model", "/modelsource", "/.xregistry",
            "/teams", "/teams/g", "/teams/g/files", resource, resource + "$details",
            resource + "/meta", resource + "/versions", resource + "/versions/1", resource + "/versions/1$details"
        })
        {
            using var read = await host.Client.GetAsync(prefix + route);
            await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(route);
            await Assert.That(read.Headers.GetValues("Link").Single()).IsEqualTo(link);
        }

        using var trace = new HttpRequestMessage(HttpMethod.Trace, prefix + resource + "$details");
        using var rejected = await host.Client.SendAsync(trace);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        await Assert.That(rejected.Headers.GetValues("Link").Single()).IsEqualTo(link);
    }

    [Test]
    public async Task OptionsAdvertisesExactlyTheSupportedMethodsWithoutChangingRegistryData()
    {
        var persistence = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(persistence: persistence);
        const string resource = "/teams/g/files/f";
        using var created = await host.Client.PutAsync(resource, new ByteArrayContent([42]));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var rootBefore = await host.Client.GetStringAsync("/");
        using var before = await persistence.ReadSnapshotAsync();

        foreach (var (path, methods) in new[]
        {
            ("/", "GET, HEAD, OPTIONS, PUT, PATCH, POST"),
            ("/model", "GET, HEAD, OPTIONS"),
            ("/teams/g/files", "GET, HEAD, OPTIONS, PATCH, POST, DELETE"),
            (resource, "GET, HEAD, OPTIONS, PUT, POST, DELETE"),
            (resource + "$details", "GET, HEAD, OPTIONS, PUT, PATCH, POST, DELETE"),
            (resource + "/versions/1", "GET, HEAD, OPTIONS, PUT, DELETE"),
            (resource + "/versions/1$details", "GET, HEAD, OPTIONS, PUT, PATCH, DELETE")
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, path);
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(path);
            await Assert.That(string.Join(", ", response.Content.Headers.Allow)).IsEqualTo(methods).Because(path);
            await Assert.That(response.Headers.GetValues("Access-Control-Allow-Methods").Single())
                .IsEqualTo(methods).Because(path);
        }

        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(await host.Client.GetStringAsync("/")).IsEqualTo(rootBefore);
    }

    [Test]
    public async Task RootAndExportReturnRegistryJsonAndExportRejectsUpdates()
    {
        var persistence = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(
            persistence: persistence, httpOptions: new() { MountPath = "/registry" });
        await SeedDocumentAsync(host.Client);
        using var root = await host.Client.GetAsync("/registry");
        using var export = await host.Client.GetAsync("/registry/export");
        using var explicitView = await host.Client.GetAsync("/registry/$doc?inline=*,capabilities,modelsource");
        foreach (var response in new[] { root, export, explicitView })
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        }

        var registry = RegistryJson.Parse(await root.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(registry.GetProperty("xid").GetString()).IsEqualTo("/");
        await Assert.That(registry.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
        await Assert.That(registry.TryGetProperty("teams", out _)).IsFalse();
        var baseline = await export.Content.ReadAsStringAsync();
        await AssertFullExportAsync(RegistryJson.Parse(baseline), includeConfiguration: true);
        await Assert.That(await explicitView.Content.ReadAsStringAsync()).IsEqualTo(baseline);

        using var before = await persistence.ReadSnapshotAsync();
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Post, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, "/registry/export") { Content = Json("{}") };
            using var rejected = await host.Client.SendAsync(request);
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed).Because(method.Method);
            var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        }

        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(await host.Client.GetStringAsync("/registry/export")).IsEqualTo(baseline);
    }

    [Test]
    public async Task EntityCollectionReadsReturnOnlyImmediateMembersKeyedByTheirIds()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var seeded = await host.Client.PostAsync("/teams", Json("""
            {
              "g":{"notes":{"n":{"versions":{"first":{"name":"one"},"second":{"name":"two"}}},"other":{}}},
              "h":{}
            }
            """));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);

        foreach (var (path, idName, ids) in new (string Path, string IdName, string[] Ids)[]
        {
            ("/teams", "teamid", ["g", "h"]),
            ("/teams/g/notes", "noteid", ["n", "other"]),
            ("/teams/g/notes/n/versions", "versionid", ["first", "second"]),
            ("/teams/h/notes", "noteid", [])
        })
        {
            using var response = await host.Client.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(path);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
            var members = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(members.EnumerateObject().Select(static member => member.Name))
                .IsEquivalentTo(ids, StringComparer.Ordinal);
            foreach (var member in members.EnumerateObject())
            {
                await Assert.That(member.Value.GetProperty(idName).GetString()).IsEqualTo(member.Name);
                await Assert.That(member.Value.TryGetProperty("versions", out _)).IsFalse();
                await Assert.That(member.Value.TryGetProperty("notes", out _)).IsFalse();
            }
        }

        using var group = await host.Client.GetAsync("/teams/g");
        await Assert.That(group.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(group.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(group.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var entity = RegistryJson.Parse(await group.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(entity.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That(entity.GetProperty("xid").GetString()).IsEqualTo("/teams/g");
        await Assert.That(entity.GetProperty("notescount").GetInt32()).IsEqualTo(2);
    }

    [Test]
    [Arguments("/teams", "g", "h", """{"g":{},"h":{"epoch":999}}""", """{"g":{"epoch":0}}""")]
    [Arguments("/teams/g/notes", "n", "other", """{"n":{},"other":{"meta":{"epoch":999}}}""", """{"n":{"meta":{"epoch":0}}}""")]
    [Arguments("/teams/g/notes/n/versions", "first", "second", """{"first":{},"second":{"epoch":999}}""", """{"first":{"epoch":0}}""")]
    public async Task CollectionDeleteGuardsAreAtomicAndOnlyNamedMembersAreRemoved(
        string path, string removed, string retained, string wrongEpoch, string matchingEpoch)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var seeded = await host.Client.PostAsync("/teams", Json("""
            {
              "g":{"notes":{"n":{"versions":{"first":{"name":"one"},"second":{"name":"two"}}},"other":{}}},
              "h":{}
            }
            """));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var before = await host.Client.GetStringAsync(path);

        using var list = new HttpRequestMessage(HttpMethod.Delete, path)
        {
            Content = Json($$"""["{{removed}}","{{retained}}"]""")
        };
        using var rejectedList = await host.Client.SendAsync(list);
        await Assert.That(rejectedList.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);

        using var conflicting = new HttpRequestMessage(HttpMethod.Delete, path) { Content = Json(wrongEpoch) };
        using var rejected = await host.Client.SendAsync(conflicting);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);

        using var selected = new HttpRequestMessage(HttpMethod.Delete, path) { Content = Json(matchingEpoch) };
        using var deleted = await host.Client.SendAsync(selected);
        await Assert.That(deleted.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent).IsTrue()
            .Because(await deleted.Content.ReadAsStringAsync());
        if (deleted.StatusCode == HttpStatusCode.NoContent)
        {
            await Assert.That(await deleted.Content.ReadAsByteArrayAsync()).IsEmpty();
        }

        var members = (await GetMetadataAsync(host.Client, path)).RootElement;
        await Assert.That(members.TryGetProperty(removed, out _)).IsFalse();
        await Assert.That(members.EnumerateObject().Single().Name).IsEqualTo(retained);
    }

    [Test]
    public async Task DisabledInlineDoesNotSuppressExportDefaults()
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            allowCapabilityUpdates: true, httpOptions: new() { MountPath = "/registry" });
        await SeedDocumentAsync(host.Client);
        using var configured = await host.Client.PatchAsync("/registry/capabilities", Json("""{"flags":[]}"""));
        await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var ordinary = await GetMetadataAsync(host.Client, "/registry?inline=*");
        await Assert.That(ordinary.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
        await Assert.That(ordinary.RootElement.TryGetProperty("teams", out _)).IsFalse();
        await Assert.That(ordinary.RootElement.TryGetProperty("capabilities", out _)).IsFalse();
        await Assert.That(ordinary.RootElement.TryGetProperty("modelsource", out _)).IsFalse();

        var baseline = await GetMetadataAsync(host.Client, "/registry/export");
        await AssertFullExportAsync(baseline, includeConfiguration: true);

        var requested = await GetMetadataAsync(host.Client, "/registry/export?inline=*");
        await Assert.That(requested.RootElement.TryGetProperty("teams", out _)).IsTrue();
        await Assert.That(requested.RootElement.GetRawText()).IsEqualTo(baseline.RootElement.GetRawText());
    }

    [Test]
    [Arguments("inline")]
    [Arguments("inline=")]
    [Arguments("inline=unknown")]
    [Arguments("inline=model&inline=teams")]
    public async Task DisabledInlineVariantsAreIgnoredByOrdinaryReadsAndExport(string query)
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            allowCapabilityUpdates: true, httpOptions: new() { MountPath = "/registry" });
        await SeedDocumentAsync(host.Client);
        using var configured = await host.Client.PatchAsync("/registry/capabilities", Json("""{"flags":[]}"""));
        await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var ordinary = await GetMetadataAsync(host.Client, "/registry?" + query);
        await Assert.That(ordinary.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
        await Assert.That(ordinary.RootElement.TryGetProperty("teams", out _)).IsFalse();
        await Assert.That(ordinary.RootElement.TryGetProperty("model", out _)).IsFalse();
        await Assert.That(ordinary.RootElement.TryGetProperty("capabilities", out _)).IsFalse();
        await Assert.That(ordinary.RootElement.TryGetProperty("modelsource", out _)).IsFalse();
        await AssertFullExportAsync(await GetMetadataAsync(host.Client, "/registry/export?" + query),
            includeConfiguration: true);
    }

    [Test]
    public async Task UnknownAndDisabledQueryParametersPreserveReadAndMutationBehavior()
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            allowCapabilityUpdates: true, httpOptions: new() { MountPath = "/registry" });
        await SeedDocumentAsync(host.Client);
        using var configured = await host.Client.PatchAsync("/registry/capabilities",
            Json("""{"flags":[],"pagination":false}"""));
        await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);
        const string query = "?future=one&future=two&inline=unknown&sort=&limit=not-a-number";

        var ordinary = await GetMetadataAsync(host.Client, "/registry");
        var queried = await GetMetadataAsync(host.Client, "/registry" + query);
        await Assert.That(queried.RootElement.GetRawText()).IsEqualTo(ordinary.RootElement.GetRawText());
        var export = await GetMetadataAsync(host.Client, "/registry/export");
        var queriedExport = await GetMetadataAsync(host.Client, "/registry/export" + query);
        await Assert.That(queriedExport.RootElement.GetRawText()).IsEqualTo(export.RootElement.GetRawText());
        await AssertFullExportAsync(queriedExport, includeConfiguration: true);

        using var created = await host.Client.PutAsync("/registry/teams/g/notes/n" + query,
            Json("""{"name":"created"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var updated = await host.Client.PatchAsync("/registry/teams/g/notes/n" + query,
            Json("""{"name":"updated"}"""));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var resource = await GetMetadataAsync(host.Client, "/registry/teams/g/notes/n");
        await Assert.That(resource.RootElement.GetProperty("name").GetString()).IsEqualTo("updated");
    }

    [Test]
    public async Task PatchDeletesExplicitNullAndPreservesAbsentAndReadOnlyAttributes()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var created = await host.Client.PutAsync("/teams/g",
            Json("""{"name":"remove","description":"keep"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var changed = await host.Client.PatchAsync("/teams/g",
            Json("""{"name":null,"self":{"invalid":"ignored"}}"""));

        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(changed.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(changed.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var group = await GetMetadataAsync(host.Client, "/teams/g");
        await Assert.That(await changed.Content.ReadAsStringAsync()).IsEqualTo(group.RootElement.GetRawText());
        await Assert.That(group.RootElement.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(group.RootElement.GetProperty("description").GetString()).IsEqualTo("keep");
        await Assert.That(group.RootElement.GetProperty("self").GetString())
            .IsEqualTo("https://public.example/registry/teams/g");
    }

    [Test]
    public async Task PatchReplacesSubmittedObjectsAndMapsWithoutMergingTheirMembers()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","attributes":{"settings":{"type":"object","attributes":{
              "primary":{"type":"string"},"secondary":{"type":"string"}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        const string path = "/teams/g";
        using var created = await host.Client.PutAsync(path, Json("""
            {"name":"keep","settings":{"primary":"old","secondary":"omit"},"labels":{"primary":"old","secondary":"omit"}}
            """));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var patched = await host.Client.PatchAsync(path,
            Json("""{"settings":{"primary":"new"},"labels":{"primary":"new"}}"""));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var stored = (await GetMetadataAsync(host.Client, path)).RootElement;
        await Assert.That(stored.GetProperty("name").GetString()).IsEqualTo("keep");
        foreach (var attribute in new[] { "settings", "labels" })
        {
            var member = stored.GetProperty(attribute).EnumerateObject().Single();
            await Assert.That(member.Name).IsEqualTo("primary");
            await Assert.That(member.Value.GetString()).IsEqualTo("new");
        }
    }

    [Test]
    public async Task PutCreatesThenReplacesAttributesWithoutReplacingNestedCollections()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var created = await host.Client.PutAsync("/teams/g", Json("""
            {
              "name":"remove by omission","description":"remove by null",
              "labels":{"retained":"old","removed":"old"},
              "notes":{"existing":{"name":"keep the Resource"}}
            }
            """));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var replaced = await host.Client.PutAsync("/teams/g",
            Json("""{"description":null,"labels":{"retained":"new"}}"""));
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(replaced.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(replaced.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var group = (await GetMetadataAsync(host.Client, "/teams/g")).RootElement;
        await Assert.That(await replaced.Content.ReadAsStringAsync()).IsEqualTo(group.GetRawText());
        await Assert.That(group.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(group.TryGetProperty("description", out _)).IsFalse();
        var labels = group.GetProperty("labels");
        await Assert.That(labels.GetProperty("retained").GetString()).IsEqualTo("new");
        await Assert.That(labels.TryGetProperty("removed", out _)).IsFalse();
        var existing = (await GetMetadataAsync(host.Client, "/teams/g/notes/existing")).RootElement;
        await Assert.That(existing.GetProperty("name").GetString()).IsEqualTo("keep the Resource");
    }

    [Test]
    [Arguments(false, "null")]
    [Arguments(true, "{}")]
    public async Task RootWritesPreserveOmittedConfigurationAndApplyExplicitReplacementAndReset(bool replace, string reset)
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        var defaults = (await GetMetadataAsync(host.Client, "/capabilities")).RootElement.GetRawText();
        const string initial = """
            {"description":"original","capabilities":{"pagination":true},
             "modelsource":{"description":"original model","groups":{"teams":{"singular":"team"}}}}
            """;
        using var seeded = await host.Client.PatchAsync("/", Json(initial));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var source = (await GetMetadataAsync(host.Client, "/modelsource")).RootElement.GetRawText();
        var active = (await GetMetadataAsync(host.Client, "/capabilities")).RootElement.GetRawText();

        using var omitted = await Write("""{"name":"updated"}""");
        var root = RegistryJson.Parse(await omitted.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(root.TryGetProperty("description", out _)).IsEqualTo(!replace);
        await Assert.That((await GetMetadataAsync(host.Client, "/modelsource")).RootElement.GetRawText()).IsEqualTo(source);
        await Assert.That((await GetMetadataAsync(host.Client, "/capabilities")).RootElement.GetRawText()).IsEqualTo(active);

        using var configured = await Write("""
            {"capabilities":{"flags":["filter"],"available":{
              "capabilities":{"mutable":true},"entities":{"mutable":true},
              "model":{"mutable":false},"modelsource":{"mutable":true}}},
             "modelsource":{"description":"replacement model"}}
            """);
        var current = (await GetMetadataAsync(host.Client, "/capabilities")).RootElement;
        await Assert.That(current.GetProperty("pagination").GetBoolean()).IsEqualTo(!replace);
        var model = (await GetMetadataAsync(host.Client, "/modelsource")).RootElement;
        await Assert.That(model.GetProperty("description").GetString()).IsEqualTo("replacement model");
        await Assert.That(model.TryGetProperty("groups", out _)).IsFalse();

        using var resetResponse = await Write($$"""{"capabilities":null,"modelsource":{{reset}}}""");
        await Assert.That((await GetMetadataAsync(host.Client, "/capabilities")).RootElement.GetRawText()).IsEqualTo(defaults);
        await Assert.That((await GetMetadataAsync(host.Client, "/modelsource")).RootElement.GetRawText()).IsEqualTo("{}");

        async Task<HttpResponseMessage> Write(string body)
        {
            using var request = new HttpRequestMessage(replace ? HttpMethod.Put : HttpMethod.Patch, "/")
            {
                Content = Json(body)
            };
            var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
            return response;
        }
    }

    [Test]
    public async Task CapabilitiesGetSeparatesEnabledValuesFromOfferedChoices()
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        using var enabled = await host.Client.GetAsync("/capabilities");
        using var offered = await host.Client.GetAsync("/capabilitiesoffered");
        foreach (var response in new[] { enabled, offered })
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        }

        var enabledMap = RegistryJson.Parse(await enabled.Content.ReadAsByteArrayAsync());
        var offeredMap = RegistryJson.Parse(await offered.Content.ReadAsByteArrayAsync());
        await Assert.That(enabledMap.RootElement.GetProperty("available").GetProperty("capabilities")
            .GetProperty("mutable").GetBoolean()).IsTrue();
        await Assert.That(enabledMap.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        var choices = offeredMap.RootElement.GetProperty("pagination").GetProperty("enum").EnumerateArray()
            .Select(static value => value.GetBoolean()).ToArray();
        await Assert.That(choices is [false, true] or [true, false]).IsTrue();

        using var updated = await host.Client.PatchAsync("/capabilities", Json("""{"pagination":true}"""));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var current = await GetMetadataAsync(host.Client, "/capabilities");
        await Assert.That(current.RootElement.GetProperty("pagination").GetBoolean()).IsTrue();
        var stillOffered = await GetMetadataAsync(host.Client, "/capabilitiesoffered");
        await Assert.That(stillOffered.RootElement.GetRawText()).IsEqualTo(offeredMap.RootElement.GetRawText());
    }

    [Test]
    public async Task CapabilityUpdatesAndRetrievalAgreeAcrossRootAndStandaloneApis()
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true,
            resourceValidator: new BuiltInRegistryResourceValidator());
        var offering = (await GetMetadataAsync(host.Client, "/capabilitiesoffered")).RootElement;
        var offeredFormats = offering.GetProperty("formats").GetProperty("enum").EnumerateArray()
            .Select(static value => value.GetString()!).ToArray();
        await Assert.That(offeredFormats).IsNotEmpty();
        using var rootUpdate = await host.Client.PatchAsync("/", Json("""
            {"capabilities":{"formats":["*"],"pagination":true}}
            """));
        await Assert.That(rootUpdate.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var active = (await GetMetadataAsync(host.Client, "/capabilities")).RootElement;
        await Assert.That(active.GetProperty("formats").EnumerateArray().Select(static value => value.GetString()!))
            .IsEquivalentTo(offeredFormats, StringComparer.OrdinalIgnoreCase);
        await Assert.That(active.GetProperty("pagination").GetBoolean()).IsTrue();
        var available = active.GetProperty("available");
        await Assert.That(available.EnumerateObject().Select(static value => value.Name))
            .IsEquivalentTo(["capabilities", "capabilitiesoffered", "entities", "export", "model", "modelsource"],
                StringComparer.Ordinal);
        foreach (var item in available.EnumerateObject())
        {
            var editable = item.Value.GetProperty("mutable").GetBoolean();
            await Assert.That(editable).IsEqualTo(item.Name is "capabilities" or "entities" or "modelsource");
        }

        using var standaloneUpdate = await host.Client.PatchAsync("/capabilities", Json("""{"pagination":false}"""));
        await Assert.That(standaloneUpdate.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var inlined = (await GetMetadataAsync(host.Client, "/?inline=capabilities,model,modelsource")).RootElement;
        var current = (await GetMetadataAsync(host.Client, "/capabilities")).RootElement;
        await Assert.That(current.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(inlined.GetProperty("capabilities").GetRawText()).IsEqualTo(current.GetRawText());
        foreach (var name in new[] { "model", "modelsource" })
        {
            var separate = (await GetMetadataAsync(host.Client, "/" + name)).RootElement;
            await Assert.That(inlined.GetProperty(name).GetRawText()).IsEqualTo(separate.GetRawText());
        }

        using var invalidRoot = await host.Client.PatchAsync("/", Json("""{"capabilities":[]}"""));
        using var invalidStandalone = await host.Client.PatchAsync("/capabilities", Json("[]"));
        await Assert.That(invalidRoot.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(invalidStandalone.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await GetMetadataAsync(host.Client, "/capabilities")).RootElement.GetRawText())
            .IsEqualTo(current.GetRawText());
    }

    [Test]
    public async Task CapabilityPatchReplacesWholeMembersAndPutResetsOmittedValues()
    {
        await using var host = await HttpTests.TestHost.StartAsync(allowCapabilityUpdates: true);
        using var initial = await host.Client.PatchAsync("/capabilities",
            Json("""{"pagination":true,"flags":["filter"]}"""));
        await Assert.That(initial.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var patched = await host.Client.PatchAsync("/capabilities", Json("""{"flags":["sort"]}"""));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(patched.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(patched.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var patchResponse = RegistryJson.Parse(await patched.Content.ReadAsByteArrayAsync());
        var afterPatch = await GetMetadataAsync(host.Client, "/capabilities");
        await Assert.That(patchResponse.RootElement.GetRawText()).IsEqualTo(afterPatch.RootElement.GetRawText());
        await Assert.That(afterPatch.RootElement.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(afterPatch.RootElement.GetProperty("flags").EnumerateArray()
            .Select(static value => value.GetString()!)).IsEquivalentTo(["sort", "limit"], StringComparer.Ordinal);

        using var partial = await host.Client.PatchAsync("/capabilities",
            Json("""{"available":{"entities":{"mutable":true}}}"""));
        await Assert.That(partial.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var unchanged = await GetMetadataAsync(host.Client, "/capabilities");
        await Assert.That(unchanged.RootElement.GetRawText()).IsEqualTo(afterPatch.RootElement.GetRawText());

        using var replaced = await host.Client.PutAsync("/capabilities", Json("""{"flags":["filter"]}"""));
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(replaced.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(replaced.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var putResponse = RegistryJson.Parse(await replaced.Content.ReadAsByteArrayAsync());
        var afterPut = await GetMetadataAsync(host.Client, "/capabilities");
        await Assert.That(putResponse.RootElement.GetRawText()).IsEqualTo(afterPut.RootElement.GetRawText());
        await Assert.That(afterPut.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(afterPut.RootElement.GetProperty("flags").EnumerateArray()
            .Select(static value => value.GetString()!)).IsEquivalentTo(["filter"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupCollectionWriteReturnsOnlyProcessedGroupsAndUsesMethodSpecificReplacement(bool patch)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var seeded = await host.Client.PostAsync("/teams",
            Json("""{"obsolete":{"name":"keep this Group"},"g":{"name":"old","description":"old description"}}"""));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var request = new HttpRequestMessage(patch ? HttpMethod.Patch : HttpMethod.Post, "/teams")
        {
            Content = Json("""{"g":{"name":"updated"},"new":{"name":"created"}}""")
        };
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var result = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(result.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["g", "new"], StringComparer.Ordinal);
        var group = result.GetProperty("g");
        await Assert.That(group.GetProperty("teamid").GetString()).IsEqualTo("g");
        await Assert.That(group.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(group.TryGetProperty("description", out var description)).IsEqualTo(patch);
        if (patch)
        {
            await Assert.That(description.GetString()).IsEqualTo("old description");
        }

        await Assert.That(result.GetProperty("new").GetProperty("teamid").GetString()).IsEqualTo("new");
        var members = (await GetMetadataAsync(host.Client, "/teams")).RootElement;
        await Assert.That(members.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["g", "new", "obsolete"], StringComparer.Ordinal);
        await Assert.That(members.GetProperty("g").GetRawText()).IsEqualTo(group.GetRawText());
    }

    [Test]
    public async Task GroupPostReturnsOnlyProcessedResourceMapsAndRejectsGroupAttributes()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var seed = await host.Client.PutAsync("/teams/g", Json("""
            {
              "description":"group metadata",
              "notes":{"untouched":{"name":"untouched"},"n":{"name":"old note","description":"remove this"}}
            }
            """));
        await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var post = await host.Client.PostAsync("/teams/g", Json("""
            {"notes":{"n":{"name":"new note"}},"files":{"f":{"name":"new file"}}}
            """));
        await Assert.That(post.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await post.Content.ReadAsStringAsync());
        await Assert.That(post.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(post.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var result = RegistryJson.Parse(await post.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(result.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["notes", "files"], StringComparer.Ordinal);
        foreach (var (plural, singular, id) in new[] { ("notes", "note", "n"), ("files", "file", "f") })
        {
            var member = result.GetProperty(plural).EnumerateObject().Single();
            await Assert.That(member.Name).IsEqualTo(id);
            await Assert.That(member.Value.GetProperty(singular + "id").GetString()).IsEqualTo(id);
        }

        using var invalid = await host.Client.PostAsync("/teams/g", Json("""
            {"name":"not a Resource collection","notes":{"n":{"name":"not committed"}}}
            """));
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await invalid.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("resources_only");
        var notes = (await GetMetadataAsync(host.Client, "/teams/g/notes")).RootElement;
        await Assert.That(notes.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["n", "untouched"], StringComparer.Ordinal);
        await Assert.That(notes.GetProperty("n").GetProperty("name").GetString()).IsEqualTo("new note");
        await Assert.That(notes.GetProperty("n").TryGetProperty("description", out _)).IsFalse();
        await Assert.That((await GetMetadataAsync(host.Client, "/teams/g")).RootElement
            .GetProperty("description").GetString()).IsEqualTo("group metadata");
    }

    [Test]
    public async Task CollectionPostReplacesMembersWhileCollectionPatchKeepsOmittedAttributes()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string collection = "/teams/g/notes";
        using var seed = await host.Client.PutAsync("/teams/g", Json("""
            {
              "notes":{
                "replace":{"name":"old","description":"remove by omission"},
                "patch":{"name":"old","description":"keep by omission","labels":{"old":"remove by null"}},
                "untouched":{"name":"kept"}
              }
            }
            """));
        await Assert.That(seed.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var posted = await host.Client.PostAsync(collection,
            Json("""{"replace":{"name":"replaced"},"new":{"name":"created"}}"""));
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var replacements = RegistryJson.Parse(await posted.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(replacements.EnumerateObject().Select(static entry => entry.Name))
            .IsEquivalentTo(["replace", "new"], StringComparer.Ordinal);
        await Assert.That(replacements.GetProperty("replace").GetProperty("name").GetString()).IsEqualTo("replaced");
        await Assert.That(replacements.GetProperty("replace").TryGetProperty("description", out _)).IsFalse();
        await Assert.That(replacements.GetProperty("new").GetProperty("noteid").GetString()).IsEqualTo("new");

        using var patched = await host.Client.PatchAsync(collection,
            Json("""{"patch":{"name":"patched","labels":null}}"""));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var changes = RegistryJson.Parse(await patched.Content.ReadAsByteArrayAsync()).RootElement;
        var changed = changes.EnumerateObject().Single();
        await Assert.That(changed.Name).IsEqualTo("patch");
        await Assert.That(changed.Value.GetProperty("description").GetString()).IsEqualTo("keep by omission");
        await Assert.That(changed.Value.TryGetProperty("labels", out _)).IsFalse();
        var all = (await GetMetadataAsync(host.Client, collection)).RootElement;
        await Assert.That(all.GetProperty("patch").GetProperty("name").GetString()).IsEqualTo("patched");
        await Assert.That(all.GetProperty("untouched").GetProperty("name").GetString()).IsEqualTo("kept");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupDeleteRemovesDescendantsWithoutDeletingSiblingGroups(bool guarded)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string group = "/teams/g";
        const string resource = group + "/notes/n";
        const string version = resource + "/versions/1";
        const string sibling = "/teams/sibling";
        using var created = await host.Client.PutAsync(resource, Json("""{"name":"descendant"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var siblingCreated = await host.Client.PutAsync(sibling, Json("{}"));
        await Assert.That(siblingCreated.StatusCode).IsEqualTo(HttpStatusCode.Created);

        var current = (await GetMetadataAsync(host.Client, group)).RootElement;
        var epoch = current.GetProperty("epoch").GetInt32();
        if (guarded)
        {
            using var rejected = await host.Client.DeleteAsync(group + $"?epoch={epoch + 1}");
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
            await Assert.That(problem.GetProperty("subject").GetString()).IsEqualTo(group);
            await Assert.That((await GetMetadataAsync(host.Client, version)).RootElement.GetProperty("name").GetString())
                .IsEqualTo("descendant");
        }

        using var deleted = await host.Client.DeleteAsync(group + (guarded ? $"?epoch={epoch}" : ""));
        await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await deleted.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        foreach (var path in new[] { group, resource, version })
        {
            using var missing = await host.Client.GetAsync(path);
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
        await Assert.That((await GetMetadataAsync(host.Client, sibling)).RootElement.GetProperty("teamid").GetString())
            .IsEqualTo("sibling");

        using var recreated = await host.Client.PutAsync(group, Json("{}"));
        await Assert.That(recreated.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That((await GetMetadataAsync(host.Client, group + "/notes")).RootElement.EnumerateObject().Any()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceDeleteRemovesItsVersionsAndPreservesSiblingResources(bool guarded)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string collection = "/teams/g/files";
        const string resource = collection + "/f";
        using var seeded = await host.Client.PostAsync(collection, Json("""
            {
              "f":{"versions":{"first":{"filebase64":"AQ=="},"second":{"filebase64":"Ag=="}}},
              "sibling":{"filebase64":"Aw=="}
            }
            """));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);

        var metadata = (await GetMetadataAsync(host.Client, resource + "/meta")).RootElement;
        var epoch = metadata.GetProperty("epoch").GetUInt64();
        if (guarded)
        {
            var defaultVersion = (await GetMetadataAsync(host.Client, resource + "$details")).RootElement;
            var versionEpoch = defaultVersion.GetProperty("epoch").GetUInt64();
            if (versionEpoch == epoch)
            {
                var versionId = defaultVersion.GetProperty("versionid").GetString();
                using var changed = await host.Client.PatchAsync(resource + "/versions/" + versionId + "$details",
                    Json("""{"name":"updated default Version"}"""));
                await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
                versionEpoch = (await GetMetadataAsync(host.Client, resource + "$details")).RootElement
                    .GetProperty("epoch").GetUInt64();
            }
            await Assert.That(versionEpoch).IsNotEqualTo(epoch);
            await Assert.That((await GetMetadataAsync(host.Client, resource + "/meta")).RootElement
                .GetProperty("epoch").GetUInt64()).IsEqualTo(epoch);
            using var rejected = await host.Client.DeleteAsync(resource + "?epoch=" + versionEpoch);
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
            using var retained = await host.Client.GetAsync(resource + "/versions/first");
            await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await retained.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 1 })).IsTrue();
        }

        using var deleted = await host.Client.DeleteAsync(resource + (guarded ? "?epoch=" + epoch : ""));
        await Assert.That(deleted.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent).IsTrue()
            .Because(await deleted.Content.ReadAsStringAsync());
        if (deleted.StatusCode == HttpStatusCode.NoContent)
        {
            await Assert.That(await deleted.Content.ReadAsByteArrayAsync()).IsEmpty();
        }

        foreach (var route in new[] { "", "$details", "/meta", "/versions/first", "/versions/second" })
        {
            using var missing = await host.Client.GetAsync(resource + route);
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(route);
        }

        var members = (await GetMetadataAsync(host.Client, collection)).RootElement;
        await Assert.That(members.EnumerateObject().Single().Name).IsEqualTo("sibling");
        using var sibling = await host.Client.GetAsync(collection + "/sibling");
        await Assert.That(sibling.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await sibling.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[] { 3 })).IsTrue();
    }

    [Test]
    public async Task CollectionWritesUsePostPatchAndDeleteInsteadOfPut()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        using var seeded = await host.Client.PutAsync("/teams/g/notes/n", Json("""{"name":"original"}"""));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);

        foreach (var collection in new[] { "/teams", "/teams/g/notes", "/teams/g/notes/n/versions" })
        {
            var before = await GetMetadataAsync(host.Client, collection);
            using var rejected = await host.Client.PutAsync(collection, Json("{}"));
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
            var after = await GetMetadataAsync(host.Client, collection);
            await Assert.That(after.RootElement.GetRawText()).IsEqualTo(before.RootElement.GetRawText());
        }

        using var posted = await host.Client.PostAsync("/teams/g/notes", Json("""{"other":{"name":"second"}}"""));
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var postedMember = RegistryJson.Parse(await posted.Content.ReadAsByteArrayAsync()).RootElement.EnumerateObject().Single();
        await Assert.That(postedMember.Name).IsEqualTo("other");
        await Assert.That(postedMember.Value.GetProperty("noteid").GetString()).IsEqualTo("other");
        using var patched = await host.Client.PatchAsync("/teams/g/notes", Json("""{"third":{"name":"third"}}"""));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var patchedMember = RegistryJson.Parse(await patched.Content.ReadAsByteArrayAsync()).RootElement.EnumerateObject().Single();
        await Assert.That(patchedMember.Name).IsEqualTo("third");
        await Assert.That(patchedMember.Value.GetProperty("noteid").GetString()).IsEqualTo("third");
        using var deletion = new HttpRequestMessage(HttpMethod.Delete, "/teams/g/notes")
        {
            Content = Json("""{"other":{}}""")
        };
        using var deleted = await host.Client.SendAsync(deletion);
        await Assert.That(deleted.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent).IsTrue();
        using var collectionRead = await host.Client.GetAsync("/teams/g/notes");
        await Assert.That(collectionRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(collectionRead.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(collectionRead.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var remaining = RegistryJson.Parse(await collectionRead.Content.ReadAsByteArrayAsync());
        await Assert.That(remaining.RootElement.EnumerateObject().Select(static item => item.Name))
            .IsEquivalentTo(["n", "third"], StringComparer.Ordinal);
        foreach (var member in remaining.RootElement.EnumerateObject())
        {
            await Assert.That(member.Value.GetProperty("noteid").GetString()).IsEqualTo(member.Name);
        }
    }

    [Test]
    public async Task ResourceNavigationAndVersionAndMetaExtensionsStayInTheirOwnAttributePlanes()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,
              "attributes":{"tag":"string","versiononly":"string"},
              "metaattributes":{"tag":"string","metaonly":"string"}
            }}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        const string path = "/teams/g/notes/n";
        using var created = await host.Client.PutAsync(path,
            Json("""{"tag":"version","versiononly":"version value","meta":{"tag":"meta","metaonly":"meta value"}}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        var resource = (await GetMetadataAsync(host.Client, path + "?inline=meta")).RootElement;
        await Assert.That(resource.GetProperty("self").GetString()).IsEqualTo("https://public.example/registry" + path);
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(resource.GetProperty("tag").GetString()).IsEqualTo("version");
        await Assert.That(resource.GetProperty("versiononly").GetString()).IsEqualTo("version value");
        await Assert.That(resource.TryGetProperty("metaonly", out _)).IsFalse();
        var meta = resource.GetProperty("meta");
        await Assert.That(meta.GetProperty("tag").GetString()).IsEqualTo("meta");
        await Assert.That(meta.GetProperty("metaonly").GetString()).IsEqualTo("meta value");
        await Assert.That(meta.TryGetProperty("versiononly", out _)).IsFalse();

        var version = (await GetMetadataAsync(host.Client, path + "/versions/1")).RootElement;
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("https://public.example/registry" + path + "/versions/1");
        await Assert.That(version.GetProperty("tag").GetString()).IsEqualTo("version");
        await Assert.That(version.TryGetProperty("versionscount", out _)).IsFalse();
        await Assert.That(version.TryGetProperty("meta", out _)).IsFalse();
        await Assert.That(version.TryGetProperty("metaonly", out _)).IsFalse();
    }

    [Test]
    public async Task ResourceMetaReadsAndWritesReturnTheSelectedDefaultAndCanonicalIdentity()
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string resource = "/teams/g/files/f";
        const string meta = resource + "/meta";
        using var first = await host.Client.PutAsync(resource + "/versions/first$details", Json("""{"name":"first"}"""));
        using var second = await host.Client.PutAsync(resource + "/versions/second$details", Json("""{"name":"second"}"""));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var initial = await host.Client.GetAsync(meta);
        await AssertMetaAsync(initial, "second", sticky: false);

        using var patched = await host.Client.PatchAsync(meta, Json("""
            {"defaultversionid":"first","defaultversionsticky":true}
            """));
        await AssertMetaAsync(patched, "first", sticky: true);
        using var patchedRead = await host.Client.GetAsync(meta);
        await AssertMetaAsync(patchedRead, "first", sticky: true);

        using var rejected = await host.Client.DeleteAsync(meta);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        await Assert.That(rejected.Content.Headers.Allow.Contains("DELETE")).IsFalse();
        using var unchanged = await host.Client.GetAsync(meta);
        await AssertMetaAsync(unchanged, "first", sticky: true);
        await Assert.That(await unchanged.Content.ReadAsStringAsync()).IsEqualTo(await patchedRead.Content.ReadAsStringAsync());

        using var replaced = await host.Client.PutAsync(meta, Json("""{"defaultversionsticky":false}"""));
        await AssertMetaAsync(replaced, "second", sticky: false);
        using var replacedRead = await host.Client.GetAsync(meta);
        await AssertMetaAsync(replacedRead, "second", sticky: false);

        static async Task AssertMetaAsync(HttpResponseMessage response, string defaultVersion, bool sticky)
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
            var value = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(value.GetProperty("fileid").GetString()).IsEqualTo("f");
            await Assert.That(value.GetProperty("xid").GetString()).IsEqualTo(meta);
            await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("https://public.example/registry" + meta);
            await Assert.That(value.GetProperty("defaultversionid").GetString()).IsEqualTo(defaultVersion);
            await Assert.That(value.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
            await Assert.That(value.GetProperty("defaultversionurl").GetString())
                .IsEqualTo("https://public.example/registry" + resource + "/versions/" + defaultVersion + "$details");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task VersionCollectionReturnsExactVersionMapsAndDeletesOnlyTheNamedVersion(bool exactDelete)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string versions = "/teams/g/files/f/versions";
        using var created = await host.Client.PutAsync(versions + "/first$details",
            Json("""{"name":"first","description":"preserve on PATCH"}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var posted = await host.Client.PostAsync(versions,
            Json("""{"second":{"name":"second","description":"remove on POST"}}"""));
        await AssertVersionMapAsync(posted, ("second", "second"));
        using var patched = await host.Client.PatchAsync(versions, Json("""{"first":{"name":"updated"}}"""));
        await AssertVersionMapAsync(patched, ("first", "updated"));
        var changed = RegistryJson.Parse(await patched.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(changed.GetProperty("first").GetProperty("description").GetString()).IsEqualTo("preserve on PATCH");
        using var replaced = await host.Client.PostAsync(versions, Json("""{"second":{"name":"replaced"}}"""));
        await AssertVersionMapAsync(replaced, ("second", "replaced"));
        var replacement = RegistryJson.Parse(await replaced.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(replacement.GetProperty("second").TryGetProperty("description", out _)).IsFalse();
        using var before = await host.Client.GetAsync(versions);
        await AssertVersionMapAsync(before, ("first", "updated"), ("second", "replaced"));

        using var request = new HttpRequestMessage(HttpMethod.Delete, exactDelete ? versions + "/first" : versions);
        if (!exactDelete) { request.Content = Json("""{"first":{}}"""); }
        using var deleted = await host.Client.SendAsync(request);
        await Assert.That(deleted.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent).IsTrue();
        if (deleted.StatusCode == HttpStatusCode.NoContent)
        {
            await Assert.That(await deleted.Content.ReadAsByteArrayAsync()).IsEmpty();
        }
        using var missing = await host.Client.GetAsync(versions + "/first$details");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var after = await host.Client.GetAsync(versions);
        await AssertVersionMapAsync(after, ("second", "replaced"));

        static async Task AssertVersionMapAsync(HttpResponseMessage response, params (string Id, string Name)[] expected)
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
            await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
            await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
            var map = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(map.EnumerateObject().Select(static member => member.Name).ToArray())
                .IsEquivalentTo(expected.Select(static member => member.Id).ToArray(), StringComparer.Ordinal);
            foreach (var (id, name) in expected)
            {
                var member = map.GetProperty(id);
                await Assert.That(member.GetProperty("versionid").GetString()).IsEqualTo(id);
                await Assert.That(member.GetProperty("name").GetString()).IsEqualTo(name);
            }
        }
    }

    [Test]
    public async Task WebpageDiscoveryEncodesTitleAndPreservesTheConfiguredRoot()
    {
        var link = new RegistryDiscoveryLink(new Uri("https://registry.example/catalog/%7Eteam&tools"),
            "Schemas \"A\" <B>");
        using var writer = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        link.WriteTo(writer, System.Text.Encodings.Web.HtmlEncoder.Default);
        await Assert.That(writer.ToString()).IsEqualTo(
            """<link rel="alternative" type="application/xregistry+json" title="Schemas &quot;A&quot; &lt;B&gt;" href="https://registry.example/catalog/%7Eteam&amp;tools"/>""");
    }

    [Test]
    [Arguments("relative/path")]
    [Arguments("https://user@example.test/registry")]
    [Arguments("https://example.test/registry#fragment")]
    [Arguments("file:///registry")]
    public async Task WebpageDiscoveryRequiresAPublicHttpRegistryRoot(string address)
    {
        await Assert.That(() => new RegistryDiscoveryLink(new Uri(address, UriKind.RelativeOrAbsolute), "Registry"))
            .Throws<ArgumentException>();
    }

    [Test]
    [Arguments("relative/path")]
    [Arguments("https://fixture-user@example.test/registry")]
    [Arguments("https://@example.test/registry")]
    public async Task HostDiscoveryRejectsNonpublicAddressesAtRegistration(string address)
    {
        await using var app = WebApplication.CreateSlimBuilder(Array.Empty<string>()).Build();
        await Assert.That(() => app.MapXRegistryHostDiscovery([new(address, UriKind.RelativeOrAbsolute)]))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task OptInHostDiscoveryAdvertisesConfiguredUrlsOutsideTheRegistryMount()
    {
        var urls = new List<Uri>
        {
            new("https://public.example/registry"),
            new("https://other.example/second/%7Ecatalog")
        };
        await using var host = await HttpTests.TestHost.StartAsync(httpOptions: new() { MountPath = "/registry" },
            configureEndpoints: app => app.MapXRegistryHostDiscovery(urls));
        urls.Clear();
        using var response = await host.Client.GetAsync("/.well-known/xregistry");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.ToString()).IsEqualTo("application/json; charset=utf-8");
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        var advertised = body.GetProperty("registries");
        await Assert.That(advertised.GetArrayLength()).IsEqualTo(2);
        await Assert.That(advertised[0].GetString()).IsEqualTo("https://public.example/registry");
        await Assert.That(advertised[1].GetString()).IsEqualTo("https://other.example/second/%7Ecatalog");

        using var registry = await host.Client.GetAsync("/registry/.xregistry");
        var mounted = RegistryJson.Parse(await registry.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(mounted.GetProperty("registries").EnumerateArray().Single().GetString())
            .IsEqualTo("https://public.example/registry");
    }

    [Test]
    public async Task DiscoveryAtMountedRegistryRootReturnsItsPublicRegistryUrl()
    {
        await using var host = await HttpTests.TestHost.StartAsync(httpOptions: new() { MountPath = "/registry" });
        using var response = await host.Client.GetAsync("/registry/.xregistry");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var discovery = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        var member = discovery.EnumerateObject().Single();
        await Assert.That(member.Name).IsEqualTo("registries");
        var url = member.Value.EnumerateArray().Single();
        await Assert.That(url.GetString()).IsEqualTo("https://public.example/registry");

        using var unmounted = await host.Client.GetAsync("/.xregistry");
        await Assert.That(unmounted.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var notOptedIn = await host.Client.GetAsync("/.well-known/xregistry");
        await Assert.That(notOptedIn.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments("inline=teams", false)]
    [Arguments("inline=teams,model", true)]
    [Arguments("inline=teams&inline=model", true)]
    public async Task EnabledExplicitInlineOverridesExportDefaults(string query, bool includeModel)
    {
        await using var host = await HttpTests.TestHost.StartAsync(httpOptions: new() { MountPath = "/registry" });
        await SeedDocumentAsync(host.Client);

        var body = (await GetMetadataAsync(host.Client, "/registry/export?" + query)).RootElement;
        await Assert.That(body.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(body.GetProperty("teamsurl").GetString()).IsEqualTo("#/teams");
        await Assert.That(body.GetProperty("teams").EnumerateObject().Single().Name).IsEqualTo("g");
        var group = body.GetProperty("teams").GetProperty("g");
        await Assert.That(group.GetProperty("filescount").GetInt32()).IsEqualTo(1);
        await Assert.That(group.GetProperty("filesurl").GetString()).IsEqualTo("https://public.example/registry/teams/g/files");
        await Assert.That(group.TryGetProperty("files", out _)).IsFalse();
        await Assert.That(body.TryGetProperty("capabilities", out _)).IsFalse();
        await Assert.That(body.TryGetProperty("modelsource", out _)).IsFalse();
        await Assert.That(body.TryGetProperty("model", out _)).IsEqualTo(includeModel);
        if (includeModel)
        {
            await Assert.That(body.GetProperty("model").GetProperty("groups").GetProperty("teams")
                .GetProperty("singular").GetString()).IsEqualTo("team");
        }
    }

    [Test]
    [Arguments("inline")]
    [Arguments("inline=")]
    [Arguments("inline=*")]
    public async Task EnabledBareInlineOverridesExportConfigurationDefaults(string query)
    {
        await using var host = await HttpTests.TestHost.StartAsync(httpOptions: new() { MountPath = "/registry" });
        await SeedDocumentAsync(host.Client);

        await AssertFullExportAsync(await GetMetadataAsync(host.Client, "/registry/export?" + query),
            includeConfiguration: false);
    }

    [Test]
    public async Task RootPostProcessesMultipleGroupTypesAndRejectsOwnerMetadata()
    {
        await using var host = await StartMultiGroupHostAsync();
        using var seeded = await host.Client.PutAsync("/registry",
            Json("""{"name":"registry owner","teams":{"a":{"description":"old"},"untouched":{}}}"""));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var created = await host.Client.PostAsync("/registry",
            Json("""{"teams":{"a":{"name":"updated"}},"projects":{"p":{"name":"created"}}}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(created.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(created.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        var result = RegistryJson.Parse(await created.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(result.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["teams", "projects"], StringComparer.Ordinal);
        var team = result.GetProperty("teams").EnumerateObject().Single();
        await Assert.That(team.Name).IsEqualTo("a");
        await Assert.That(team.Value.GetProperty("teamid").GetString()).IsEqualTo("a");
        await Assert.That(team.Value.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(team.Value.TryGetProperty("description", out _)).IsFalse();
        var project = result.GetProperty("projects").EnumerateObject().Single();
        await Assert.That(project.Name).IsEqualTo("p");
        await Assert.That(project.Value.GetProperty("projectid").GetString()).IsEqualTo("p");

        using var rejected = await host.Client.PostAsync("/registry",
            Json("""{"name":"forbidden change","teams":{"a":{"name":"not committed"}}}"""));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("groups_only");
        await Assert.That(problem.GetProperty("args").GetProperty("name").GetString()).IsEqualTo("name");
        var root = (await GetMetadataAsync(host.Client, "/registry?inline=teams,projects")).RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("registry owner");
        var teams = root.GetProperty("teams");
        await Assert.That(teams.EnumerateObject().Select(static member => member.Name))
            .IsEquivalentTo(["a", "untouched"], StringComparer.Ordinal);
        await Assert.That(teams.GetProperty("a").GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(root.GetProperty("projects").GetProperty("p").GetProperty("name").GetString()).IsEqualTo("created");
    }

    [Test]
    public async Task RootPostDoesNotReinterpretIgnoredConfiguration()
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            allowCapabilityUpdates: true, httpOptions: new() { MountPath = "/registry" });
        using var configured = await host.Client.PatchAsync("/registry/capabilities", Json("""{"pagination":false}"""));
        await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        using var response = await host.Client.PostAsync("/registry?ignore=capabilities,modelsource", Json("""
            {"capabilities":false,"modelsource":42,"teams":{"g":{"name":"created"}}}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["teams"], StringComparer.Ordinal);
        await Assert.That(body.GetProperty("teams").GetProperty("g").GetProperty("name").GetString()).IsEqualTo("created");
        await Assert.That((await GetMetadataAsync(host.Client, "/registry/capabilities")).RootElement.GetRawText())
            .IsEqualTo(capabilities.RootElement.GetRawText());
        await Assert.That((await GetMetadataAsync(host.Client, "/registry/modelsource")).RootElement.GetRawText())
            .IsEqualTo(model.RootElement.GetRawText());
    }

    [Test]
    [Arguments("{}", "{}")]
    [Arguments("false", "[1]")]
    [Arguments("""{"pagination":true}""", """{"groups":{}}""")]
    public async Task RootPostReturnsOnlyProcessedGroupsAndPreservesIgnoredConfiguration(
        string capabilitiesInput, string modelInput)
    {
        await using var host = await StartMultiGroupHostAsync();
        using var seeded = await host.Client.PutAsync("/registry", Json("""
            {"name":"registry metadata","teams":{
              "old":{"name":"untouched team"},"edit":{"name":"before","description":"remove"}},
             "projects":{"old":{"name":"untouched project"}}}
            """));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await DisablePaginationAsync(host.Client);
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");
        await Assert.That(capabilities.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(model.RootElement.GetProperty("groups").EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["teams", "projects"], StringComparer.Ordinal);

        using var response = await host.Client.PostAsync("/registry?ignore=capabilities&ignore=modelsource", Json($$$$"""
            {"capabilities":{{{{capabilitiesInput}}}},"modelsource":{{{{modelInput}}}},
             "teams":{"edit":{"name":"team changed"},"new":{"name":"team new"}},
             "projects":{"new":{"name":"project new"}}}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        var body = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["teams", "projects"], StringComparer.Ordinal);
        await Assert.That(body.GetProperty("teams").EnumerateObject().Select(static property => property.Name).ToArray())
            .IsEquivalentTo(["edit", "new"], StringComparer.Ordinal);
        await Assert.That(body.GetProperty("projects").EnumerateObject().Single().Name).IsEqualTo("new");
        await Assert.That(body.GetProperty("teams").GetProperty("edit").GetProperty("name").GetString()).IsEqualTo("team changed");
        await Assert.That(body.GetProperty("teams").GetProperty("edit").TryGetProperty("description", out _)).IsFalse();
        await Assert.That(body.GetProperty("teams").GetProperty("new").GetProperty("name").GetString()).IsEqualTo("team new");
        await Assert.That(body.GetProperty("projects").GetProperty("new").GetProperty("name").GetString()).IsEqualTo("project new");
        await Assert.That((await GetMetadataAsync(host.Client, "/registry/teams/old")).RootElement.GetProperty("name").GetString())
            .IsEqualTo("untouched team");
        await Assert.That((await GetMetadataAsync(host.Client, "/registry/projects/old")).RootElement.GetProperty("name").GetString())
            .IsEqualTo("untouched project");
        var root = (await GetMetadataAsync(host.Client, "/registry")).RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("registry metadata");
        await Assert.That(root.GetProperty("teamscount").GetInt32()).IsEqualTo(3);
        await Assert.That(root.GetProperty("projectscount").GetInt32()).IsEqualTo(2);
        await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
    }

    [Test]
    [Arguments("ignore=capabilities,modelsource")]
    [Arguments("ignore=capabilities&ignore=modelsource")]
    [Arguments("ignore")]
    [Arguments("ignore=")]
    [Arguments("ignore=*")]
    public async Task RootPostWithOnlyIgnoredConfigurationReturnsEmptyMap(string query)
    {
        await using var host = await StartMultiGroupHostAsync();
        using var seeded = await host.Client.PutAsync("/registry", Json("""
            {"name":"keep root","teams":{"old":{"name":"keep group"}}}
            """));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await DisablePaginationAsync(host.Client);
        var root = await GetMetadataAsync(host.Client, "/registry");
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await host.Client.PostAsync("/registry?" + query,
                Json("""{"capabilities":null,"modelsource":false}"""));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo("{}");
            await Assert.That((await GetMetadataAsync(host.Client, "/registry")).RootElement.GetRawText())
                .IsEqualTo(root.RootElement.GetRawText());
            await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
        }
    }

    [Test]
    [Arguments("", "capabilities")]
    [Arguments("?ignore=capabilities", "modelsource")]
    [Arguments("?ignore=modelsource", "capabilities")]
    public async Task RootPostRejectsUnignoredConfigurationBeforePublication(string query, string invalidAttribute)
    {
        await using var host = await StartMultiGroupHostAsync();
        await DisablePaginationAsync(host.Client);
        var root = await GetMetadataAsync(host.Client, "/registry");
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        using var response = await host.Client.PostAsync("/registry" + query, Json("""
            {"capabilities":false,"modelsource":42,"teams":{"a":{}},"projects":{"b":{}}}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("groups_only");
        await Assert.That(error.GetProperty("args").GetProperty("name").GetString()).IsEqualTo(invalidAttribute);
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That((await GetMetadataAsync(host.Client, "/registry")).RootElement.GetRawText())
            .IsEqualTo(root.RootElement.GetRawText());
        await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
    }

    [Test]
    public async Task RootPostDoesNotApplyDisabledIgnore()
    {
        await using var host = await StartMultiGroupHostAsync();
        using var configured = await host.Client.PatchAsync("/registry/capabilities", Json("""{"flags":["inline"]}"""));
        await Assert.That(configured.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var root = await GetMetadataAsync(host.Client, "/registry");
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        using var response = await host.Client.PostAsync("/registry?ignore=capabilities,modelsource", Json("""
            {"capabilities":false,"modelsource":42,"teams":{"a":{}}}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("groups_only");
        await Assert.That((await GetMetadataAsync(host.Client, "/registry")).RootElement.GetRawText())
            .IsEqualTo(root.RootElement.GetRawText());
        await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
    }

    [Test]
    public async Task NormalizedRootPostStillAuthorizesEveryGroupBeforePublication()
    {
        await using var host = await StartMultiGroupHostAsync(policy: new DenyProjectWrites());
        await DisablePaginationAsync(host.Client);
        var root = await GetMetadataAsync(host.Client, "/registry");
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        using var response = await host.Client.PostAsync("/registry?ignore=capabilities,modelsource", Json("""
            {"capabilities":false,"modelsource":42,"teams":{"allowed":{}},"projects":{"blocked":{}}}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("forbidden");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That((await GetMetadataAsync(host.Client, "/registry")).RootElement.GetRawText())
            .IsEqualTo(root.RootElement.GetRawText());
        using var absent = await host.Client.GetAsync("/registry/teams/allowed");
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
    }

    [Test]
    public async Task OnlyIgnoredRootPostStillRequiresAuthentication()
    {
        await using var host = await StartMultiGroupHostAsync(authenticated: false);
        var root = await GetMetadataAsync(host.Client, "/registry");
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        using var response = await host.Client.PostAsync("/registry?ignore=capabilities,modelsource",
            Json("""{"capabilities":false,"modelsource":42}"""));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await GetMetadataAsync(host.Client, "/registry")).RootElement.GetRawText())
            .IsEqualTo(root.RootElement.GetRawText());
        await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
    }

    [Test]
    public async Task InvalidGroupInNormalizedRootPostStillRejectsAtomically()
    {
        await using var host = await StartMultiGroupHostAsync();
        await DisablePaginationAsync(host.Client);
        var root = await GetMetadataAsync(host.Client, "/registry");
        var capabilities = await GetMetadataAsync(host.Client, "/registry/capabilities");
        var model = await GetMetadataAsync(host.Client, "/registry/modelsource");

        using var response = await host.Client.PostAsync("/registry?ignore=capabilities,modelsource", Json("""
            {"capabilities":false,"modelsource":42,"teams":{"valid":{}},"projects":{"invalid":{"undeclared":1}}}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString())
            .IsEqualTo("unknown_attribute");
        await Assert.That(response.Headers.Contains("xRegistry-xregcorrelationid")).IsFalse();
        await Assert.That((await GetMetadataAsync(host.Client, "/registry")).RootElement.GetRawText())
            .IsEqualTo(root.RootElement.GetRawText());
        await AssertConfigurationUnchangedAsync(host.Client, capabilities, model);
    }

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private static Task<HttpTests.TestHost> StartMultiGroupHostAsync(
        IRegistryAuthorizationPolicy? policy = null, bool authenticated = true) =>
        HttpTests.TestHost.StartAsync(authenticated: authenticated, policy: policy, model: s_multiGroupModel,
            allowCapabilityUpdates: true, httpOptions: new() { MountPath = "/registry" });

    private static async Task SeedDocumentAsync(HttpClient client)
    {
        using var response = await client.PutAsync("/registry/teams/g/files/f$details", Json("""
            {"name":"stored document","contenttype":"application/octet-stream","filebase64":"AP8="}
            """));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
    }

    private static async Task DisablePaginationAsync(HttpClient client)
    {
        using var response = await client.PatchAsync("/registry/capabilities", Json("""{"pagination":false}"""));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private static async Task AssertFullExportAsync(RegistryJson metadata, bool includeConfiguration)
    {
        var root = metadata.RootElement;
        await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(root.GetProperty("teamsurl").GetString()).IsEqualTo("#/teams");
        var resource = root.GetProperty("teams").GetProperty("g").GetProperty("files").GetProperty("f");
        await Assert.That(resource.GetProperty("self").GetString()).IsEqualTo("#/teams/g/files/f");
        await Assert.That(resource.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(resource.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("#/teams/g/files/f/versions/1");
        var version = resource.GetProperty("versions").GetProperty("1");
        await Assert.That(version.GetProperty("name").GetString()).IsEqualTo("stored document");
        await Assert.That(version.GetProperty("filebase64").GetString()).IsEqualTo("AP8=");
        await Assert.That(root.TryGetProperty("capabilities", out _)).IsEqualTo(includeConfiguration);
        await Assert.That(root.TryGetProperty("modelsource", out _)).IsEqualTo(includeConfiguration);
        await Assert.That(root.TryGetProperty("model", out _)).IsFalse();
    }

    private static async Task AssertConfigurationUnchangedAsync(HttpClient client, RegistryJson capabilities, RegistryJson model)
    {
        await Assert.That((await GetMetadataAsync(client, "/registry/capabilities")).RootElement.GetRawText())
            .IsEqualTo(capabilities.RootElement.GetRawText());
        await Assert.That((await GetMetadataAsync(client, "/registry/modelsource")).RootElement.GetRawText())
            .IsEqualTo(model.RootElement.GetRawText());
    }

    private static async Task<RegistryJson> GetMetadataAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(response.Content.Headers.ContentType?.CharSet).IsEqualTo("utf-8");
        return RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync());
    }

    private sealed class DenyProjectWrites : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(access == RegistryAccess.Read || path.GroupType != "projects");
    }
}
