// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryScalarMetadataContractHttpTests
{
    [Test]
    [Arguments("alternative")]
    [Arguments("documentation")]
    public async Task DeprecationLinksRemainDistinctAndTheDocumentationCanBeQueried(string field)
    {
        var requests = 0;
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model, configureEndpoints: app =>
            app.MapGet("/retirement", (HttpContext http) =>
            {
                requests++;
                return Results.Text("Replacement for " + http.Request.Query["group"]);
            }));
        var replacement = new Uri(host.Client.BaseAddress!, "/gs/new").AbsoluteUri;
        var documentation = new Uri(host.Client.BaseAddress!, "/retirement?group=old").AbsoluteUri;
        var links = new JsonObject { ["alternative"] = replacement, ["documentation"] = documentation };
        var body = new JsonObject { ["deprecated"] = links };
        using var created = await host.Client.PutAsync("/gs/old", Json(body.ToJsonString()));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        links[field] = "not a URL";
        using var rejected = await host.Client.PatchAsync("/gs/old", Json(body.ToJsonString()));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var stored = RegistryJson.Parse(await host.Client.GetByteArrayAsync("/gs/old")).RootElement.GetProperty("deprecated");
        await Assert.That(stored.GetProperty("alternative").GetString()).IsEqualTo(replacement);
        await Assert.That(stored.GetProperty("documentation").GetString()).IsEqualTo(documentation);
        await Assert.That(requests).IsZero();
        await Assert.That(await host.Client.GetStringAsync(stored.GetProperty("documentation").GetString())).IsEqualTo("Replacement for old");
        await Assert.That(requests).IsEqualTo(1);
    }

    private static readonly RegistryModel s_model = RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}
        """));

    [Test]
    [Arguments("/gs/g", "name")]
    [Arguments("/gs/g", "documentation")]
    [Arguments("/gs/g", "icon")]
    [Arguments("/gs/g/rs/r", "format")]
    public async Task HttpPutRejectsEmptySystemFieldsWithoutPublication(string path, string name)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model, persistence: store);
        var before = await host.Client.GetStringAsync("/");
        using var beforeSnapshot = await store.ReadSnapshotAsync();
        using var response = await host.Client.PutAsync(path, Json("{\"" + name + "\":\"\"}"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(await host.Client.GetStringAsync("/")).IsEqualTo(before);
        using var absent = await host.Client.GetAsync(path);
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments(4085, true)]
    [Arguments(4086, false)]
    [Arguments(4096, false)]
    public async Task HttpPutEnforcesTheInclusiveScalarLimitBeforePublication(int length, bool accepted)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model, persistence: store);
        var before = await host.Client.GetStringAsync("/");
        using var beforeSnapshot = await store.ReadSnapshotAsync();
        var text = new string('x', length);
        using var response = await host.Client.PutAsync("/gs/g", Json("{\"description\":\"" + text + "\"}"));

        if (accepted)
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
            var created = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(created.GetProperty("description").GetString()).IsEqualTo(text);
            var stored = RegistryJson.Parse(await host.Client.GetStringAsync("/gs/g")).RootElement;
            await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo(text);
        }
        else
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var error = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
            await Assert.That(await host.Client.GetStringAsync("/")).IsEqualTo(before);
            using var absent = await host.Client.GetAsync("/gs/g");
            await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }

        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation + (accepted ? 1 : 0));
    }

    [Test]
    [Arguments("/", "name")]
    [Arguments("/gs/g", "documentation")]
    [Arguments("/gs/g/rs/r", "icon")]
    [Arguments("/gs/g/rs/r/versions/v1", "format")]
    public async Task HttpPatchRejectsEmptySystemFieldsWithoutChangingExistingEntities(string path, string name)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model, persistence: store);
        using var seeded = await host.Client.PutAsync(path, Text(name, "before"));
        await Assert.That(seeded.StatusCode).IsEqualTo(path == "/" ? HttpStatusCode.OK : HttpStatusCode.Created);
        var before = await host.Client.GetStringAsync(path);
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        using var rejected = await host.Client.PatchAsync(path, Text(name, ""));
        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments("/gs/g", "name")]
    [Arguments("/gs/g/rs/r", "format")]
    public async Task HttpPatchKeepsEmptyDescriptionDistinctFromSystemNullDeletion(string path, string name)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model);
        using var seeded = await host.Client.PutAsync(path, Text(name, "before"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var patched = await host.Client.PatchAsync(path, Json("{\"description\":\"\",\"" + name + "\":null}"));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var stored = RegistryJson.Parse(await host.Client.GetStringAsync(path));

        await Assert.That(stored.GetPresence("description")).IsEqualTo(JsonPresence.Value);
        await Assert.That(stored.RootElement.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(stored.GetPresence(name)).IsEqualTo(JsonPresence.Absent);
    }

    [Test]
    [Arguments("\u00e9", 2042, 1)]
    [Arguments("\u20ac", 1361, 2)]
    [Arguments("\U0001f600", 1021, 1)]
    public async Task HttpPatchCountsUtf8RatherThanUtf16AndPreservesTheAcceptedBoundary(string unit, int count, int padding)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model, persistence: store);
        var text = string.Concat(Enumerable.Repeat(unit, count)) + new string('x', padding);
        using var created = await host.Client.PutAsync("/gs/g", Text("description", text));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var before = await host.Client.GetStringAsync("/gs/g");
        await Assert.That(RegistryJson.Parse(before).RootElement.GetProperty("description").GetString()).IsEqualTo(text);
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        using var rejected = await host.Client.PatchAsync("/gs/g", Text("description", text + "x"));
        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync("/gs/g")).IsEqualTo(before);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpJsonEscapesDoNotShiftTheDecodedUtf8Boundary(bool escaped)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model);
        var prefix = new string('x', 4082);
        var member = escaped ? "descri\\u0070tion" : "description";
        var suffix = escaped ? "\\u20ac" : "\u20ac";
        using var created = await host.Client.PutAsync("/gs/g", Json("{\"" + member + "\":\"" + prefix + suffix + "\"}"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var stored = RegistryJson.Parse(await host.Client.GetStringAsync("/gs/g")).RootElement;
        await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo(prefix + "\u20ac");

        using var rejected = await host.Client.PutAsync("/gs/bad", Json("{\"" + member + "\":\"" + prefix + suffix + "x\"}"));
        await AssertInvalidAttribute(rejected);
        using var absent = await host.Client.GetAsync("/gs/bad");
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments(" ", "%20", 4085, 0)]
    [Arguments("\U0001f600", "%F0%9F%98%80", 1021, 1)]
    public async Task HttpDocumentHeadersUseDecodedScalarBytesNotPercentEncodedWireBytes(
        string unit, string encodedUnit, int count, int padding)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: DocumentModel(), persistence: store);
        var text = string.Concat(Enumerable.Repeat(unit, count)) + new string('x', padding);
        var wire = string.Concat(Enumerable.Repeat(encodedUnit, count)) + new string('x', padding);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r") { Content = new ByteArrayContent([1, 2, 3]) };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-description", wire)).IsTrue();
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(created.Headers.GetValues("xRegistry-description").Single()).IsEqualTo(wire);
        var before = await host.Client.GetStringAsync("/gs/g/rs/r$details");
        await Assert.That(RegistryJson.Parse(before).RootElement.GetProperty("description").GetString()).IsEqualTo(text);
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        using var next = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r") { Content = new ByteArrayContent([4, 5, 6]) };
        await Assert.That(next.Headers.TryAddWithoutValidation("xRegistry-description", wire + "x")).IsTrue();
        using var rejected = await host.Client.SendAsync(next);
        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r$details")).IsEqualTo(before);
        using var stored = await host.Client.GetAsync("/gs/g/rs/r");
        await Assert.That(stored.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await stored.Content.ReadAsByteArrayAsync())).IsEqualTo("010203");
        await Assert.That(stored.Headers.GetValues("xRegistry-description").Single()).IsEqualTo(wire);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments("5")]
    [Arguments("false")]
    public async Task HttpAnyScalarAndMapHeadersDefaultToStrings(string wire)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
                "value":{"type":"any"},"values":{"type":"map","item":{"type":"any"}}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        const string path = "/gs/g/rs/r";
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent([1, 2, 3]) };
        request.Headers.Add("xRegistry-value", wire);
        request.Headers.Add("xRegistry-values.member", wire);

        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var entity = RegistryJson.Parse(await host.Client.GetStringAsync(path + "$details")).RootElement;
        await Assert.That(entity.GetProperty("value").GetString()).IsEqualTo(wire);
        await Assert.That(entity.GetProperty("values").GetProperty("member").GetString()).IsEqualTo(wire);

        using var document = await host.Client.GetAsync(path);
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(document.Headers.GetValues("xRegistry-value").Single()).IsEqualTo(wire);
        await Assert.That(document.Headers.GetValues("xRegistry-values.member").Single()).IsEqualTo(wire);
    }

    [Test]
    [Arguments("a%")]
    [Arguments("a%G1")]
    [Arguments("a%C3%28")]
    public async Task HttpMapMemberHeadersRejectMalformedEncodingWithoutReplacingDocument(string invalidKey)
    {
        const string path = "/gs/g/rs/r";
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: DocumentModel(), persistence: store);
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent([1, 2, 3]) };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-labels.%61%3ab.c", "original")).IsTrue();
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        var before = await host.Client.GetStringAsync(path + "$details");
        var labels = RegistryJson.Parse(before).RootElement.GetProperty("labels");
        await Assert.That(labels.GetProperty("a:b.c").GetString()).IsEqualTo("original");
        using var beforeSnapshot = await store.ReadSnapshotAsync();

        using var next = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent([4, 5, 6]) };
        await Assert.That(next.Headers.TryAddWithoutValidation("xRegistry-labels." + invalidKey, "rejected")).IsTrue();
        using var rejected = await host.Client.SendAsync(next);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("header_error");
        await Assert.That(await host.Client.GetStringAsync(path + "$details")).IsEqualTo(before);
        using var stored = await host.Client.GetAsync(path);
        await Assert.That(stored.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(stored.Headers.GetValues("xRegistry-labels.a%3Ab.c").Single()).IsEqualTo("original");
        await Assert.That(Convert.ToHexString(await stored.Content.ReadAsByteArrayAsync())).IsEqualTo("010203");
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments("documentation", "text/plain", "fixture documentation")]
    [Arguments("icon", "image/svg+xml", """<svg xmlns="http://www.w3.org/2000/svg"/>""")]
    public async Task CorePresentationUrlsRetainThePublishedTargetAndRejectMalformedValues(
        string field, string mediaType, string content)
    {
        const string path = "/teams/g";
        const string target = "/presentation-asset";
        await using var host = await HttpTests.TestHost.StartAsync(
            configureEndpoints: app => app.MapGet(target, () => Results.Text(content, mediaType)));
        var url = new Uri(host.Client.BaseAddress!, target);
        using var created = await host.Client.PutAsync(path, Json($$"""{"{{field}}":"{{url}}"}"""));
        created.EnsureSuccessStatusCode();
        var before = await host.Client.GetStringAsync(path);
        var stored = RegistryJson.Parse(before).RootElement.GetProperty(field).GetString();
        await Assert.That(stored).IsEqualTo(url.AbsoluteUri);

        using var asset = await host.Client.GetAsync(stored);
        await Assert.That(asset.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(asset.Content.Headers.ContentType!.MediaType).IsEqualTo(mediaType);
        await Assert.That(await asset.Content.ReadAsStringAsync()).IsEqualTo(content);

        foreach (var invalid in new[] { "", "https://example.test/%ZZ" })
        {
            using var rejected = await host.Client.PatchAsync(path, Json($$"""{"{{field}}":"{{invalid}}"}"""));
            await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        }
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);
    }

    [Test]
    [Arguments("createdat", "2030-04-31T12:00:00Z")]
    [Arguments("modifiedat", "2030-04-30T12:00:00")]
    [Arguments("createdat", "2023-06-30T23:59:60Z")]
    [Arguments("modifiedat", "2024-01-01T00:59:60+01:00")]
    public async Task CoreTimestampsNormalizeOffsetsAndRejectInvalidInputWithoutUpdating(string field, string invalid)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string path = "/teams/g";
        using var created = await host.Client.PutAsync(path, Json("""
            {"createdat":"2030-04-30T12:00:00.123456789+02:00","modifiedat":"2030-04-30T12:00:00.987654321-02:00"}
            """));
        created.EnsureSuccessStatusCode();
        var before = await host.Client.GetStringAsync(path);
        var metadata = RegistryJson.Parse(before).RootElement;
        await Assert.That(metadata.GetProperty("createdat").GetString()).IsEqualTo("2030-04-30T10:00:00.123456789Z");
        await Assert.That(metadata.GetProperty("modifiedat").GetString()).IsEqualTo("2030-04-30T14:00:00.987654321Z");

        using var rejected = await host.Client.PatchAsync(path, Json($$"""{"{{field}}":"{{invalid}}","name":"not written"}"""));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);
    }

    [Test]
    [Arguments("[]")]
    [Arguments("""{"": "value"}""")]
    [Arguments("""{"owner": 1}""")]
    public async Task CoreLabelsRequireNonemptyKeysAndStringValues(string invalidLabels)
    {
        await using var host = await HttpTests.TestHost.StartAsync();
        const string path = "/teams/g";
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = Json("""{"labels":{}}""") };
        using var created = await host.Client.SendAsync(request);
        created.EnsureSuccessStatusCode();
        var empty = RegistryJson.Parse(await host.Client.GetStringAsync(path)).RootElement.GetProperty("labels");
        await Assert.That(empty.EnumerateObject().Count()).IsZero();

        using var filled = await host.Client.PatchAsync(path, Json("""{"labels":{"empty":"","owner":"team"}}"""));
        filled.EnsureSuccessStatusCode();
        var before = await host.Client.GetStringAsync(path);
        var labels = RegistryJson.Parse(before).RootElement.GetProperty("labels");
        await Assert.That(labels.GetProperty("empty").GetString()).IsEqualTo("");
        await Assert.That(labels.GetProperty("owner").GetString()).IsEqualTo("team");

        using var rejected = await host.Client.PatchAsync(path, Json("{\"labels\":" + invalidLabels + "}"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(await host.Client.GetStringAsync(path)).IsEqualTo(before);
    }

    [Test]
    [Arguments("name")]
    [Arguments("format")]
    [Arguments("documentation")]
    [Arguments("icon")]
    public async Task HttpDocumentHeadersRejectEmptySystemFieldsBeforeDocumentPublication(string name)
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: DocumentModel(), persistence: store);
        var before = await host.Client.GetStringAsync("/");
        using var beforeSnapshot = await store.ReadSnapshotAsync();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r") { Content = new ByteArrayContent([1]) };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-" + name, "\"\"")).IsTrue();

        using var rejected = await host.Client.SendAsync(request);
        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync("/")).IsEqualTo(before);
        using var absent = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpDetailsAllowsInlineDocumentsLargerThanTheScalarMetadataLimit(bool base64)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: DocumentModel());
        var text = new string('x', 8192);
        var expected = base64 ? new byte[6144] : Encoding.UTF8.GetBytes(text);
        var payload = new JsonObject
        {
            ["contenttype"] = base64 ? "application/octet-stream" : "text/plain",
            [base64 ? "rbase64" : "r"] = base64 ? Convert.ToBase64String(expected) : text
        };
        using var created = await host.Client.PutAsync("/gs/g/rs/r$details", Json(payload.ToJsonString()));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var stored = await host.Client.GetAsync("/gs/g/rs/r");

        await Assert.That(stored.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await stored.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(expected));
    }

    [Test]
    public async Task HttpDocumentlessPayloadNamedExtensionRetainsTheScalarLimit()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,
              "attributes":{"rbase64":"string"}}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        var text = new string('x', 4089);
        using var created = await host.Client.PutAsync("/gs/g/rs/r", Text("rbase64", text));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var before = await host.Client.GetStringAsync("/gs/g/rs/r");
        await Assert.That(RegistryJson.Parse(before).RootElement.GetProperty("rbase64").GetString()).IsEqualTo(text);

        using var rejected = await host.Client.PatchAsync("/gs/g/rs/r", Text("rbase64", text + "x"));
        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo(before);
    }

    [Test]
    public async Task HttpRetainedConditionalPatchStillValidatesTheActiveScalar()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","attributes":{
              "kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{"extra":"string"}}}}
            }}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var seeded = await host.Client.PutAsync("/gs/g", Json("""{"kind":"on","extra":"before"}"""));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);
        var text = new string('x', 4091);
        using var accepted = await host.Client.PatchAsync("/gs/g", Text("extra", text));
        await Assert.That(accepted.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var before = await host.Client.GetStringAsync("/gs/g");
        var metadata = RegistryJson.Parse(before).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("on");
        await Assert.That(metadata.GetProperty("extra").GetString()).IsEqualTo(text);

        using var rejected = await host.Client.PatchAsync("/gs/g", Text("extra", text + "x"));
        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync("/gs/g")).IsEqualTo(before);
    }

    [Test]
    public async Task HttpReadonlyInputAndSameNamedExtensionsKeepTheirSeparateContracts()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"documentation":"","groups":{"gs":{"singular":"g","attributes":{
              "name":{"type":"string","readonly":true,"required":true,"default":"server"},
              "format":"string","body":{"type":"object","attributes":{
                "name":"string","documentation":"url","icon":"url"}}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var created = await host.Client.PutAsync("/gs/g", Json("""
            {"name":"","format":"","description":"","body":{"name":"","documentation":"","icon":""}}
            """));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var patched = await host.Client.PatchAsync("/gs/g", Text("name", new string('x', 8192)));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var stored = RegistryJson.Parse(await host.Client.GetStringAsync("/gs/g")).RootElement;

        await Assert.That(stored.GetProperty("name").GetString()).IsEqualTo("server");
        await Assert.That(stored.GetProperty("format").GetString()).IsEqualTo("");
        await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo("");
        foreach (var name in new[] { "name", "documentation", "icon" })
        {
            await Assert.That(stored.GetProperty("body").GetProperty(name).GetString()).IsEqualTo("");
        }
    }

    [Test]
    public async Task HttpNestedCollectionScalarFailureDoesNotPublishValidSiblings()
    {
        var store = new InMemoryRegistryPersistence();
        await using var host = await HttpTests.TestHost.StartAsync(model: s_model, persistence: store);
        var before = await host.Client.GetStringAsync("/");
        using var beforeSnapshot = await store.ReadSnapshotAsync();
        using var rejected = await host.Client.PostAsync("/gs", Json(
            "{\"good\":{\"description\":\"valid\"},\"bad\":{\"description\":\"" + new string('x', 4086) + "\"}}"));

        await AssertInvalidAttribute(rejected);
        await Assert.That(await host.Client.GetStringAsync("/")).IsEqualTo(before);
        using var afterSnapshot = await store.ReadSnapshotAsync();
        await Assert.That(afterSnapshot.Generation).IsEqualTo(beforeSnapshot.Generation);
    }

    private static async Task AssertInvalidAttribute(HttpResponseMessage response)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(error.GetProperty("type").GetString())
            .IsEqualTo("https://github.com/xregistry/spec/blob/main/core/spec.md#invalid_attribute");
    }

    private static RegistryModel DocumentModel() => RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
        """));

    private static StringContent Text(string name, string text) => Json(new JsonObject { [name] = text }.ToJsonString());

    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");
}
