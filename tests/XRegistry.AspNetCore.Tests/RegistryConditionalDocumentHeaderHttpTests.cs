// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryConditionalDocumentHeaderHttpTests
{
    private const string ModelDefault = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
          "kind":{"type":"string","required":true,"default":"counter","ifvalues":{
            "counter":{"siblingattributes":{"reading":{"type":"integer"}}}}}
        }}}}}}
        """;

    private const string GroupDefaultModel = """
        {"groups":{"gs":{"singular":"g",
          "constraints":{"rs.kind":{"default":"counter"}},
          "resources":{"rs":{"singular":"r","maxversions":3,"attributes":{
            "kind":{"type":"string","required":true,"default":"text","ifvalues":{
              "text":{"siblingattributes":{"reading":{"type":"string"}}},
              "counter":{"siblingattributes":{"reading":{"type":"integer"}}},
              "flag":{"siblingattributes":{"reading":{"type":"boolean"}}}
            }}
          }}}}}}
        """;

    private const string DefaultMembershipModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","maxversions":3,"attributes":{
          "isdefault":{"type":"boolean","ifvalues":{
            "true":{"siblingattributes":{"reading":{"type":"integer"}}},
            "false":{"siblingattributes":{"reading":{"type":"string"}}}
          }}
        }}}}}}
        """;

    private const string NestedDefaultMembershipModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","maxversions":3,"attributes":{
          "isdefault":{"type":"boolean","ifvalues":{
            "true":{"siblingattributes":{"kind":{"type":"string","ifvalues":{
              "counter":{"siblingattributes":{"reading":{"type":"integer"}}}
            }}}},
            "false":{"siblingattributes":{"kind":{"type":"string","ifvalues":{
              "counter":{"siblingattributes":{"reading":{"type":"string"}}}
            }}}}
          }}
        }}}}}}
        """;

    private const string SemverDefaultMembershipModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{
          "singular":"r","maxversions":3,"versionmode":"semver","singleversionroot":true,"attributes":{
            "isdefault":{"type":"boolean","ifvalues":{
              "true":{"siblingattributes":{"reading":{"type":"integer"}}},
              "false":{"siblingattributes":{"reading":{"type":"string"}}}
            }}
        }}}}}}
        """;

    private const string VersionIdentityModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","maxversions":3,"setversionid":false,"attributes":{
          "versionid":{"type":"string","ifvalues":{
            "1":{"siblingattributes":{"reading":{"type":"integer"}}},
            "2":{"siblingattributes":{"reading":{"type":"string"}}}
          }}
        }}}}}}
        """;

    private const string EpochModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
          "epoch":{"type":"uinteger","ifvalues":{
            "0":{"siblingattributes":{"reading":{"type":"integer"}}},
            "1":{"siblingattributes":{"reading":{"type":"string"}}}
          }}
        }}}}}}
        """;

    private const string RequiredDefaultMembershipModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","maxversions":3,"attributes":{
          "isdefault":{"type":"boolean","ifvalues":{
            "true":{"siblingattributes":{"reading":{"type":"integer","required":true}}},
            "false":{"siblingattributes":{"reading":{"type":"integer"}}}
          }}
        }}}}}}
        """;

    private const string DefaultedMembershipModel = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","maxversions":3,"attributes":{
          "isdefault":{"type":"boolean","ifvalues":{
            "true":{"siblingattributes":{"reading":{"type":"integer","required":true,"default":7}}},
            "false":{"siblingattributes":{"reading":{"type":"integer"}}}
          }}
        }}}}}}
        """;

    private static RegistryModel MembershipModel(string mode) =>
        RegistryModel.Compile(RegistryJson.Parse(DefaultMembershipModel.Replace("\"maxversions\":3",
            $"\"maxversions\":3,\"versionmode\":\"{mode}\",\"singleversionroot\":{(mode == "manual" ? "false" : "true")}",
            StringComparison.Ordinal)));

    private static Task<HttpTests.TestHost> StartMembershipHostAsync(RegistryModel model)
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "conditional-membership-test",
            PublicRoot = new Uri("https://public.example/registry"),
            Model = model,
            AllowAnonymousReads = true,
            TimeProvider = new MembershipClock()
        }, new InMemoryRegistryPersistence(), new DenyVersionUpdates());
        return HttpTests.TestHost.StartAsync(hostBackend: engine);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentCreationUsesModelDefaultForConditionalHeader(bool explicitNull)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(ModelDefault)));
        using var request = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("document", Encoding.UTF8, "text/plain")
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        if (explicitNull)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-kind", "null")).IsTrue();
        }

        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r$details", instanceDefault: false);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("document");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MetadataCreationUsesModelDefaultForConditionalInput(bool explicitNull)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(ModelDefault)));
        var discriminator = explicitNull ? "\"kind\":null," : "";
        using var created = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            "{" + discriminator + "\"reading\":42,\"contenttype\":\"text/plain\",\"r\":\"document\"}",
            Encoding.UTF8, "application/json"));

        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r$details", instanceDefault: false);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("document");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentCreationUsesEffectiveGroupDefaultForConditionalHeader(bool instanceDefault)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        await CreateGroupWithInstanceDefaultAsync(host.Client, instanceDefault);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("document", Encoding.UTF8, "text/plain")
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", instanceDefault ? "true" : "42")).IsTrue();

        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r$details", instanceDefault);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("document");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MetadataCreationUsesEffectiveGroupDefaultForConditionalInput(bool instanceDefault)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        await CreateGroupWithInstanceDefaultAsync(host.Client, instanceDefault);
        var reading = instanceDefault ? "true" : "42";
        using var created = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            "{\"reading\":" + reading + ",\"contenttype\":\"text/plain\",\"r\":\"document\"}",
            Encoding.UTF8, "application/json"));

        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r$details", instanceDefault);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("document");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentNullResetUsesCurrentGroupDefaultAndRejectedWriteRollsBack(bool instanceDefault)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        await CreateGroupWithInstanceDefaultAsync(host.Client, instanceDefault);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            """{"kind":"text","reading":"old","contenttype":"text/plain","r":"before"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());
        using var before = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var original = RegistryJson.Parse(await before.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();

        using var invalid = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("rejected", Encoding.UTF8, "text/plain")
        };
        await Assert.That(invalid.Headers.TryAddWithoutValidation("xRegistry-kind", "null")).IsTrue();
        await Assert.That(invalid.Headers.TryAddWithoutValidation("xRegistry-reading", "invalid")).IsTrue();
        using var rejected = await host.Client.SendAsync(invalid);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var unchanged = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(unchanged.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await unchanged.Content.ReadAsByteArrayAsync()).RootElement.GetRawText()).IsEqualTo(original);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("before");

        using var reset = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(reset.Headers.TryAddWithoutValidation("xRegistry-kind", "null")).IsTrue();
        await Assert.That(reset.Headers.TryAddWithoutValidation("xRegistry-reading", instanceDefault ? "true" : "42")).IsTrue();
        using var updated = await host.Client.SendAsync(reset);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await updated.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r$details", instanceDefault);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("after");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MetadataPatchNullResetUsesCurrentGroupDefault(bool instanceDefault)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        await CreateGroupWithInstanceDefaultAsync(host.Client, instanceDefault);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            """{"kind":"text","reading":"old","contenttype":"text/plain","r":"before"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());

        var reading = instanceDefault ? "true" : "42";
        using var patched = await host.Client.PatchAsync("/gs/g/rs/r/versions/1$details", new StringContent(
            "{\"kind\":null,\"reading\":" + reading + "}", Encoding.UTF8, "application/json"));
        await Assert.That(patched.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await patched.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r/versions/1$details", instanceDefault);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("before");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DocumentPostUsesNewVersionDefaultInsteadOfRetainedDefaultVersion(
        bool instanceDefault, bool explicitVersion)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        await CreateGroupWithInstanceDefaultAsync(host.Client, instanceDefault);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            """{"kind":"text","reading":"old","contenttype":"text/plain","r":"before"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());

        using var post = new HttpRequestMessage(HttpMethod.Post, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(post.Headers.TryAddWithoutValidation("xRegistry-reading", instanceDefault ? "true" : "42")).IsTrue();
        if (explicitVersion)
        {
            await Assert.That(post.Headers.TryAddWithoutValidation("xRegistry-versionid", "v2")).IsTrue();
        }
        using var posted = await host.Client.SendAsync(post);
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await posted.Content.ReadAsStringAsync());
        var version = explicitVersion ? "v2" : "2";
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r/versions/" + version + "$details", instanceDefault);

        using var original = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(original.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var originalMetadata = RegistryJson.Parse(await original.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(originalMetadata.GetProperty("kind").GetString()).IsEqualTo("text");
        await Assert.That(originalMetadata.GetProperty("reading").GetString()).IsEqualTo("old");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("before");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/" + version)).IsEqualTo("after");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentVersionPutUsesNewVersionDefaultInsteadOfRetainedDefaultVersion(bool instanceDefault)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        await CreateGroupWithInstanceDefaultAsync(host.Client, instanceDefault);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            """{"kind":"text","reading":"old","contenttype":"text/plain","r":"before"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());

        using var put = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r/versions/v2")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(put.Headers.TryAddWithoutValidation("xRegistry-reading", instanceDefault ? "true" : "42")).IsTrue();
        using var created = await host.Client.SendAsync(put);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        await AssertDefaultBranchAsync(host.Client, "/gs/g/rs/r/versions/v2$details", instanceDefault);

        using var original = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(original.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var originalMetadata = RegistryJson.Parse(await original.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(originalMetadata.GetProperty("kind").GetString()).IsEqualTo("text");
        await Assert.That(originalMetadata.GetProperty("reading").GetString()).IsEqualTo("old");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("before");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/v2")).IsEqualTo("after");
    }

    [Test]
    [Arguments("1")]
    [Arguments("\"1\"")]
    [Arguments("\"%31\"")]
    public async Task DocumentPostUsesSpecifiedExistingVersionDiscriminator(string versionHeader)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)));
        using var first = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            """{"kind":"flag","reading":false,"contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync("/gs/g/rs/r/versions/v2$details", new StringContent(
            """{"kind":"text","reading":"default","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        using var sticky = await host.Client.PutAsync("/gs/g/rs/r/meta", new StringContent(
            """{"defaultversionid":"v2","defaultversionsticky":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(sticky.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await sticky.Content.ReadAsStringAsync());

        using var post = new HttpRequestMessage(HttpMethod.Post, "/gs/g/rs/r")
        {
            Content = new StringContent("updated", Encoding.UTF8, "text/plain")
        };
        await Assert.That(post.Headers.TryAddWithoutValidation("xRegistry-versionid", versionHeader)).IsTrue();
        await Assert.That(post.Headers.TryAddWithoutValidation("xRegistry-reading", "true")).IsTrue();
        using var updated = await host.Client.SendAsync(post);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await updated.Content.ReadAsStringAsync());

        using var target = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(target.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var targetMetadata = RegistryJson.Parse(await target.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(targetMetadata.GetProperty("kind").GetString()).IsEqualTo("flag");
        await Assert.That(targetMetadata.GetProperty("reading").GetBoolean()).IsTrue();
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("updated");

        using var current = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(current.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var currentMetadata = RegistryJson.Parse(await current.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(currentMetadata.GetProperty("versionid").GetString()).IsEqualTo("v2");
        await Assert.That(currentMetadata.GetProperty("kind").GetString()).IsEqualTo("text");
        await Assert.That(currentMetadata.GetProperty("reading").GetString()).IsEqualTo("default");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("second");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ConditionalInputUsesLogicalDefaultMembershipInsteadOfStoredOrSubmittedValue(
        bool document, bool submitReadonly)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(DefaultMembershipModel)));
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r/versions/1$details", new StringContent(
            """{"contenttype":"text/plain","r":"before"}""", Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            "/gs/g/rs/r/versions/1" + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("after", Encoding.UTF8, "text/plain")
                : new StringContent(submitReadonly ? """{"isdefault":false,"reading":42}""" : """{"reading":42}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
            if (submitReadonly)
            {
                await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-isdefault", "false")).IsTrue();
            }
        }

        using var updated = await host.Client.SendAsync(request);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await updated.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo(document ? "after" : "before");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalInputUsesNonDefaultVersionMembership(bool document)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(DefaultMembershipModel)));
        using var first = await host.Client.PutAsync("/gs/g/rs/r/versions/1$details", new StringContent(
            """{"contenttype":"text/plain","r":"first"}""", Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var sticky = await host.Client.PutAsync("/gs/g/rs/r/meta", new StringContent(
            """{"defaultversionid":"1","defaultversionsticky":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(sticky.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await sticky.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync("/gs/g/rs/r/versions/v2$details", new StringContent(
            """{"contenttype":"text/plain","r":"second"}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            "/gs/g/rs/r/versions/v2" + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("updated", Encoding.UTF8, "text/plain")
                : new StringContent("""{"reading":"42"}""", Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var updated = await host.Client.SendAsync(request);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await updated.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync("/gs/g/rs/r/versions/v2$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/v2")).IsEqualTo(document ? "updated" : "second");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("first");
    }

    [Test]
    [Arguments("manual", false)]
    [Arguments("manual", true)]
    [Arguments("createdat", false)]
    [Arguments("createdat", true)]
    public async Task NonStickyVersionsRetainConditionalMembershipWhenOrderingIsUnchanged(string mode, bool document)
    {
        await using var host = await StartMembershipHostAsync(MembershipModel(mode));
        const string resource = "/gs/g/rs/r";
        using var first = await host.Client.PutAsync(resource + "/versions/1$details", new StringContent(
            """{"createdat":"2024-01-01T00:00:00Z","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(resource + "/versions/v2$details", new StringContent(
            """{"createdat":"2025-01-01T00:00:00Z","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        foreach (var target in new[] { (Id: "1", IsDefault: false), (Id: "v2", IsDefault: true) })
        {
            var path = resource + "/versions/" + target.Id;
            using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
                path + (document ? "" : "$details"))
            {
                Content = document
                    ? new StringContent("updated", Encoding.UTF8, "text/plain")
                    : new StringContent(target.IsDefault ? """{"reading":42}""" : """{"reading":"42"}""",
                        Encoding.UTF8, "application/json")
            };
            if (document)
            {
                await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
            }

            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
                .Because(await response.Content.ReadAsStringAsync());
            using var details = await host.Client.GetAsync(path + "$details");
            await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsEqualTo(target.IsDefault);
            if (target.IsDefault)
            {
                await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
            }
            else
            {
                await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo("42");
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NestedConditionalMembershipSelectsReadingTypeAndRejectsInvalidUpdate(bool document)
    {
        await using var host = await StartMembershipHostAsync(
            RegistryModel.Compile(RegistryJson.Parse(NestedDefaultMembershipModel)));
        const string resource = "/gs/g/rs/r";
        using var first = await host.Client.PutAsync(resource + "/versions/1$details", new StringContent(
            """{"contenttype":"text/plain","r":"first"}""", Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(resource + "/versions/v2$details", new StringContent(
            """{"contenttype":"text/plain","r":"second"}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        foreach (var target in new[] { (Id: "1", IsDefault: false), (Id: "v2", IsDefault: true) })
        {
            var path = resource + "/versions/" + target.Id;
            using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
                path + (document ? "" : "$details"))
            {
                Content = document
                    ? new StringContent("updated-" + target.Id, Encoding.UTF8, "text/plain")
                    : new StringContent(target.IsDefault
                        ? """{"kind":"counter","reading":42}"""
                        : """{"kind":"counter","reading":"42"}""", Encoding.UTF8, "application/json")
            };
            if (document)
            {
                await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-kind", "counter")).IsTrue();
                await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
            }

            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
                .Because(await response.Content.ReadAsStringAsync());
            using var details = await host.Client.GetAsync(path + "$details");
            await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
            await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsEqualTo(target.IsDefault);
            await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("counter");
            if (target.IsDefault)
            {
                await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
            }
            else
            {
                await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo("42");
            }
        }

        const string otherPath = resource + "/versions/1";
        const string defaultPath = resource + "/versions/v2";
        using var otherBefore = await host.Client.GetAsync(otherPath + "$details");
        await Assert.That(otherBefore.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var originalOther = RegistryJson.Parse(await otherBefore.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();
        using var before = await host.Client.GetAsync(defaultPath + "$details");
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var original = RegistryJson.Parse(await before.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();
        using var invalid = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            defaultPath + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("must-not-write", Encoding.UTF8, "text/plain")
                : new StringContent("""{"kind":"counter","reading":"not-an-integer"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(invalid.Headers.TryAddWithoutValidation("xRegistry-kind", "counter")).IsTrue();
            await Assert.That(invalid.Headers.TryAddWithoutValidation("xRegistry-reading", "not-an-integer")).IsTrue();
        }

        using var rejected = await host.Client.SendAsync(invalid);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest)
            .Because(await rejected.Content.ReadAsStringAsync());
        using var after = await host.Client.GetAsync(defaultPath + "$details");
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await after.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(original);
        using var otherAfter = await host.Client.GetAsync(otherPath + "$details");
        await Assert.That(otherAfter.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await otherAfter.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalOther);
        await Assert.That(await host.Client.GetStringAsync(otherPath)).IsEqualTo(document ? "updated-1" : "first");
        await Assert.That(await host.Client.GetStringAsync(defaultPath)).IsEqualTo(document ? "updated-v2" : "second");
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo(document ? "updated-v2" : "second");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MultiVersionGroupWriteUsesFinalSemverMembershipAtomically(bool reverse)
    {
        await using var host = await StartMembershipHostAsync(
            RegistryModel.Compile(RegistryJson.Parse(SemverDefaultMembershipModel)));
        const string resource = "/gs/g/rs/r";
        const string firstPath = resource + "/versions/1.0.0";
        const string secondPath = resource + "/versions/2.0.0";
        var initial = reverse
            ? """
              {"rs":{"r":{"versions":{
                "2.0.0":{"reading":42,"contenttype":"text/plain","r":"second"},
                "1.0.0":{"reading":"42","contenttype":"text/plain","r":"first"}
              }}}}
              """
            : """
              {"rs":{"r":{"versions":{
                "1.0.0":{"reading":"42","contenttype":"text/plain","r":"first"},
                "2.0.0":{"reading":42,"contenttype":"text/plain","r":"second"}
              }}}}
              """;
        using var created = await host.Client.PutAsync("/gs/g",
            new StringContent(initial, Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());

        using var first = await host.Client.GetAsync(firstPath + "$details");
        using var second = await host.Client.GetAsync(secondPath + "$details");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var firstMetadata = RegistryJson.Parse(await first.Content.ReadAsByteArrayAsync()).RootElement;
        var secondMetadata = RegistryJson.Parse(await second.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(firstMetadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(firstMetadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(secondMetadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(secondMetadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        var originalFirst = firstMetadata.GetRawText();
        var originalSecond = secondMetadata.GetRawText();
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");

        using var rejected = await host.Client.PatchAsync("/gs/g", new StringContent("""
            {"rs":{"r":{"versions":{
              "1.0.0":{"reading":"updated"},
              "2.0.0":{"reading":"not-an-integer"}
            }}}}
            """, Encoding.UTF8, "application/json"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest)
            .Because(await rejected.Content.ReadAsStringAsync());
        using var firstAfter = await host.Client.GetAsync(firstPath + "$details");
        using var secondAfter = await host.Client.GetAsync(secondPath + "$details");
        await Assert.That(firstAfter.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(secondAfter.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await firstAfter.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalFirst);
        await Assert.That(RegistryJson.Parse(await secondAfter.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalSecond);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");
    }

    [Test]
    [Arguments("createdat", false)]
    [Arguments("createdat", true)]
    [Arguments("modifiedat", false)]
    [Arguments("modifiedat", true)]
    public async Task ConditionalMembershipUsesUpdatedOrderingTimestamp(string mode, bool document)
    {
        await using var host = await StartMembershipHostAsync(MembershipModel(mode));
        const string resource = "/gs/g/rs/r";
        const string firstPath = resource + "/versions/1";
        using var first = await host.Client.PutAsync(firstPath + "$details", new StringContent(
            """{"createdat":"2020-01-01T00:00:00Z","modifiedat":"2030-01-01T00:00:00Z","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(resource + "/versions/v2$details", new StringContent(
            """{"createdat":"2021-01-01T00:00:00Z","modifiedat":"2040-01-01T00:00:00Z","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        const string timestamp = "2050-01-01T00:00:00Z";
        var metadataBody = new JsonObject { [mode] = timestamp, ["reading"] = 42 };
        using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            firstPath + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("updated", Encoding.UTF8, "text/plain")
                : new StringContent(metadataBody.ToJsonString(), Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-" + mode, timestamp)).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await response.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync(firstPath + "$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(metadata.GetProperty(mode).GetString()).IsEqualTo(timestamp);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo(document ? "updated" : "first");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReadonlyOrderingInputDoesNotChangeConditionalMembership(bool document)
    {
        var source = DefaultMembershipModel
            .Replace("\"maxversions\":3", "\"maxversions\":3,\"versionmode\":\"createdat\",\"singleversionroot\":true", StringComparison.Ordinal)
            .Replace("\"attributes\":{", "\"attributes\":{\"createdat\":{\"type\":\"timestamp\",\"readonly\":true},",
                StringComparison.Ordinal);
        await using var host = await StartMembershipHostAsync(RegistryModel.Compile(RegistryJson.Parse(source)));
        const string resource = "/gs/g/rs/r";
        const string target = resource + "/versions/1";
        using var first = await host.Client.PutAsync(target + "$details",
            new StringContent("""{"contenttype":"text/plain","r":"first"}""", Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(resource + "/versions/v2$details",
            new StringContent("""{"contenttype":"text/plain","r":"second"}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            target + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("updated", Encoding.UTF8, "text/plain")
                : new StringContent("""{"createdat":"2050-01-01T00:00:00Z","reading":"42"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-createdat", "2050-01-01T00:00:00Z")).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await response.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync(target + "$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalMembershipUsesUpdatedManualAncestry(bool document)
    {
        await using var host = await StartMembershipHostAsync(MembershipModel("manual"));
        const string resource = "/gs/g/rs/r";
        using var first = await host.Client.PutAsync(resource + "/versions/1$details", new StringContent(
            """{"createdat":"2020-01-01T00:00:00Z","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(resource + "/versions/v2$details", new StringContent(
            """{"createdat":"2024-01-01T00:00:00Z","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        using var third = await host.Client.PutAsync(resource + "/versions/v3$details", new StringContent(
            """{"createdat":"2025-01-01T00:00:00Z","ancestorid":"1","contenttype":"text/plain","r":"third"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(third.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await third.Content.ReadAsStringAsync());

        const string target = resource + "/versions/v2";
        using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            target + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("updated", Encoding.UTF8, "text/plain")
                : new StringContent("""{"ancestorid":"v3","reading":42}""", Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-ancestorid", "v3")).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await response.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync(target + "$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(metadata.GetProperty("ancestorid").GetString()).IsEqualTo("v3");
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo(document ? "updated" : "second");
    }

    [Test]
    [Arguments("manual")]
    [Arguments("createdat")]
    [Arguments("modifiedat")]
    public async Task GeneratedVersionUsesCandidateConditionalMembershipOnce(string mode)
    {
        await using var host = await StartMembershipHostAsync(MembershipModel(mode));
        const string resource = "/gs/g/rs/r";
        using var first = await host.Client.PutAsync(resource + "/versions/1$details", new StringContent(
            """{"createdat":"2020-01-01T00:00:00Z","modifiedat":"2030-01-01T00:00:00Z","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(HttpMethod.Post, resource)
        {
            Content = new StringContent("second", Encoding.UTF8, "text/plain")
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-createdat", "2050-01-01T00:00:00Z")).IsTrue();
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-modifiedat", "2050-01-01T00:00:00Z")).IsTrue();
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var posted = await host.Client.SendAsync(request);
        await Assert.That(posted.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await posted.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync(resource + "/versions/2$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        using var skipped = await host.Client.GetAsync(resource + "/versions/3$details");
        await Assert.That(skipped.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");
    }

    [Test]
    [Arguments("manual", false)]
    [Arguments("manual", true)]
    [Arguments("createdat", false)]
    [Arguments("createdat", true)]
    [Arguments("modifiedat", false)]
    [Arguments("modifiedat", true)]
    public async Task ConditionalMembershipMatchesVersionRetention(string mode, bool document)
    {
        var source = DefaultMembershipModel.Replace("\"maxversions\":3",
            $"\"maxversions\":2,\"versionmode\":\"{mode}\",\"singleversionroot\":{(mode == "manual" ? "false" : "true")}",
            StringComparison.Ordinal);
        await using var host = await StartMembershipHostAsync(RegistryModel.Compile(RegistryJson.Parse(source)));
        const string resource = "/gs/g/rs/r";
        using var first = await host.Client.PutAsync(resource + "/versions/1$details", new StringContent(
            """{"createdat":"2020-01-01T00:00:00Z","modifiedat":"2030-01-01T00:00:00Z","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(resource + "/versions/2$details", new StringContent(
            """{"createdat":"2021-01-01T00:00:00Z","modifiedat":"2040-01-01T00:00:00Z","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        const string target = resource + "/versions/3";
        using var request = new HttpRequestMessage(HttpMethod.Put, target + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("third", Encoding.UTF8, "text/plain")
                : new StringContent(
                    """{"createdat":"2050-01-01T00:00:00Z","modifiedat":"2050-01-01T00:00:00Z","reading":42,"contenttype":"text/plain","r":"third"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-createdat", "2050-01-01T00:00:00Z")).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-modifiedat", "2050-01-01T00:00:00Z")).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await response.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync(target + "$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        using var evicted = await host.Client.GetAsync(resource + "/versions/1$details");
        await Assert.That(evicted.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var retained = await host.Client.GetAsync(resource + "/versions/2$details");
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("third");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalMembershipUsesDefaultAfterModifiedAtRetention(bool document)
    {
        var source = DefaultMembershipModel.Replace("\"maxversions\":3",
            "\"maxversions\":2,\"versionmode\":\"modifiedat\",\"singleversionroot\":true", StringComparison.Ordinal);
        await using var host = await StartMembershipHostAsync(RegistryModel.Compile(RegistryJson.Parse(source)));
        const string resource = "/gs/g/rs/r";
        const string firstPath = resource + "/versions/a";
        const string secondPath = resource + "/versions/b";
        const string thirdPath = resource + "/versions/c";
        using var first = await host.Client.PutAsync(firstPath + "$details", new StringContent(
            """{"modifiedat":"2010-01-01T00:00:00Z","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(secondPath + "$details", new StringContent(
            """{"modifiedat":"2020-01-01T00:00:00Z","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        using var firstBefore = await host.Client.GetAsync(firstPath + "$details");
        using var secondBefore = await host.Client.GetAsync(secondPath + "$details");
        using var resourceBefore = await host.Client.GetAsync(resource + "/meta");
        using var groupBefore = await host.Client.GetAsync("/gs/g");
        await Assert.That(firstBefore.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(secondBefore.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(resourceBefore.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(groupBefore.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var firstMetadata = RegistryJson.Parse(await firstBefore.Content.ReadAsByteArrayAsync()).RootElement;
        var originalFirst = firstMetadata.GetRawText();
        var secondMetadata = RegistryJson.Parse(await secondBefore.Content.ReadAsByteArrayAsync()).RootElement;
        var originalSecond = secondMetadata.GetRawText();
        var originalResource = RegistryJson.Parse(await resourceBefore.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();
        var originalGroup = RegistryJson.Parse(await groupBefore.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();
        var secondEpoch = secondMetadata.GetProperty("epoch").GetUInt64();
        await Assert.That(firstMetadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(firstMetadata.GetProperty("modifiedat").GetDateTimeOffset())
            .IsEqualTo(new DateTimeOffset(2010, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(secondMetadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(secondMetadata.GetProperty("ancestorid").GetString()).IsEqualTo("a");
        await Assert.That(secondMetadata.GetProperty("modifiedat").GetDateTimeOffset())
            .IsEqualTo(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));

        using var invalid = await host.Client.PutAsync(thirdPath + "$details", new StringContent(
            """{"modifiedat":"2030-01-01T00:00:00Z","reading":42,"contenttype":"text/plain","r":"rejected"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest)
            .Because(await invalid.Content.ReadAsStringAsync());
        using var firstAfterRejection = await host.Client.GetAsync(firstPath + "$details");
        using var secondAfterRejection = await host.Client.GetAsync(secondPath + "$details");
        using var thirdAfterRejection = await host.Client.GetAsync(thirdPath + "$details");
        using var resourceAfterRejection = await host.Client.GetAsync(resource + "/meta");
        using var groupAfterRejection = await host.Client.GetAsync("/gs/g");
        await Assert.That(firstAfterRejection.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(secondAfterRejection.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(thirdAfterRejection.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(resourceAfterRejection.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(groupAfterRejection.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await firstAfterRejection.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalFirst);
        await Assert.That(RegistryJson.Parse(await secondAfterRejection.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalSecond);
        await Assert.That(RegistryJson.Parse(await resourceAfterRejection.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalResource);
        await Assert.That(RegistryJson.Parse(await groupAfterRejection.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(originalGroup);
        await Assert.That(await host.Client.GetStringAsync(firstPath)).IsEqualTo("first");
        await Assert.That(await host.Client.GetStringAsync(secondPath)).IsEqualTo("second");
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");

        using var request = new HttpRequestMessage(HttpMethod.Put, thirdPath + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("third", Encoding.UTF8, "text/plain")
                : new StringContent(
                    """{"modifiedat":"2030-01-01T00:00:00Z","reading":"42","contenttype":"text/plain","r":"third"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-modifiedat", "2030-01-01T00:00:00Z")).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        using var evicted = await host.Client.GetAsync(firstPath + "$details");
        using var retained = await host.Client.GetAsync(secondPath + "$details");
        using var added = await host.Client.GetAsync(thirdPath + "$details");
        await Assert.That(evicted.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var retainedMetadata = RegistryJson.Parse(await retained.Content.ReadAsByteArrayAsync()).RootElement;
        var addedMetadata = RegistryJson.Parse(await added.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(retainedMetadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(retainedMetadata.GetProperty("ancestorid").GetString()).IsEqualTo("c");
        await Assert.That(retainedMetadata.GetProperty("modifiedat").GetDateTimeOffset())
            .IsEqualTo(new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(retainedMetadata.GetProperty("epoch").GetUInt64()).IsGreaterThan(secondEpoch);
        await Assert.That(addedMetadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(addedMetadata.GetProperty("ancestorid").GetString()).IsEqualTo("c");
        await Assert.That(addedMetadata.GetProperty("modifiedat").GetDateTimeOffset())
            .IsEqualTo(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(addedMetadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(await host.Client.GetStringAsync(secondPath)).IsEqualTo("second");
        await Assert.That(await host.Client.GetStringAsync(thirdPath)).IsEqualTo("third");
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NonStickySemverVersionsUseTheirFinalConditionalMembership(bool resourcePost)
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse(SemverDefaultMembershipModel)));
        const string resource = "/gs/g/rs/r";
        const string firstPath = resource + "/versions/1.0.0";
        const string secondPath = resource + "/versions/2.0.0";
        const string thirdPath = resource + "/versions/3.0.0";
        using var first = await host.Client.PutAsync(firstPath + "$details",
            new StringContent("""{"contenttype":"text/plain","r":"first"}""", Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(secondPath + "$details",
            new StringContent("""{"contenttype":"text/plain","r":"second"}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());

        using var older = new HttpRequestMessage(HttpMethod.Put, firstPath)
        {
            Content = new StringContent("updated", Encoding.UTF8, "text/plain")
        };
        await Assert.That(older.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var olderResult = await host.Client.SendAsync(older);
        await Assert.That(olderResult.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await olderResult.Content.ReadAsStringAsync());
        using var olderDetails = await host.Client.GetAsync(firstPath + "$details");
        var olderMetadata = RegistryJson.Parse(await olderDetails.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(olderMetadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(olderMetadata.GetProperty("reading").GetString()).IsEqualTo("42");

        using var current = await host.Client.PatchAsync(secondPath + "$details",
            new StringContent("""{"reading":42}""", Encoding.UTF8, "application/json"));
        await Assert.That(current.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await current.Content.ReadAsStringAsync());
        using var currentDetails = await host.Client.GetAsync(secondPath + "$details");
        var currentMetadata = RegistryJson.Parse(await currentDetails.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(currentMetadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(currentMetadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        using var clear = await host.Client.PatchAsync(secondPath + "$details",
            new StringContent("""{"reading":null}""", Encoding.UTF8, "application/json"));
        await Assert.That(clear.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await clear.Content.ReadAsStringAsync());

        using var publish = new HttpRequestMessage(resourcePost ? HttpMethod.Post : HttpMethod.Put,
            resourcePost ? resource : thirdPath)
        {
            Content = new StringContent("third", Encoding.UTF8, "text/plain")
        };
        if (resourcePost)
        {
            await Assert.That(publish.Headers.TryAddWithoutValidation("xRegistry-versionid", "3.0.0")).IsTrue();
        }
        await Assert.That(publish.Headers.TryAddWithoutValidation("xRegistry-reading", "99")).IsTrue();
        using var published = await host.Client.SendAsync(publish);
        await Assert.That(published.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await published.Content.ReadAsStringAsync());
        using var thirdDetails = await host.Client.GetAsync(thirdPath + "$details");
        var thirdMetadata = RegistryJson.Parse(await thirdDetails.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(thirdMetadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(thirdMetadata.GetProperty("reading").GetInt32()).IsEqualTo(99);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("third");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DefaultVersionCreationRequiresActiveConditionalAttribute(bool document)
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse(RequiredDefaultMembershipModel)));
        using var request = new HttpRequestMessage(HttpMethod.Put,
            "/gs/g/rs/r/versions/1" + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("document", Encoding.UTF8, "text/plain")
                : new StringContent("""{"contenttype":"text/plain","r":"document"}""", Encoding.UTF8, "application/json")
        };
        using var rejected = await host.Client.SendAsync(request);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest)
            .Because(await rejected.Content.ReadAsStringAsync());
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("required_attribute_missing");
        using var missingGroup = await host.Client.GetAsync("/gs/g");
        await Assert.That(missingGroup.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var missingResource = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(missingResource.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task DefaultSwitchRejectsNewlyRequiredConditionalAttributeAndRollsBack()
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse(RequiredDefaultMembershipModel)));
        using var first = await host.Client.PutAsync("/gs/g/rs/r/versions/1$details", new StringContent(
            """{"reading":42,"contenttype":"text/plain","r":"first"}""", Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var sticky = await host.Client.PutAsync("/gs/g/rs/r/meta", new StringContent(
            """{"defaultversionid":"1","defaultversionsticky":true}""", Encoding.UTF8, "application/json"));
        await Assert.That(sticky.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await sticky.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync("/gs/g/rs/r/versions/v2$details", new StringContent(
            """{"contenttype":"text/plain","r":"second"}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        using var before = await host.Client.GetAsync("/gs/g/rs/r/meta");
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var original = RegistryJson.Parse(await before.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();

        using var rejected = await host.Client.PatchAsync("/gs/g/rs/r/meta", new StringContent(
            """{"defaultversionid":"v2"}""", Encoding.UTF8, "application/json"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest)
            .Because(await rejected.Content.ReadAsStringAsync());
        var problem = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("required_attribute_missing");
        using var after = await host.Client.GetAsync("/gs/g/rs/r/meta");
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await after.Content.ReadAsByteArrayAsync()).RootElement.GetRawText()).IsEqualTo(original);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("first");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/v2")).IsEqualTo("second");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("first");
    }

    [Test]
    public async Task DefaultSwitchDoesNotInventValuesForUntouchedVersions()
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse(DefaultedMembershipModel)));
        const string resource = "/gs/g/rs/r";
        const string firstPath = resource + "/versions/1";
        const string secondPath = resource + "/versions/v2";
        using var first = await host.Client.PutAsync(firstPath + "$details",
            new StringContent("""{"contenttype":"text/plain","r":"first"}""", Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var sticky = await host.Client.PatchAsync(resource + "/meta",
            new StringContent("""{"defaultversionid":"1"}""", Encoding.UTF8, "application/json"));
        await Assert.That(sticky.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await sticky.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(secondPath + "$details",
            new StringContent("""{"contenttype":"text/plain","r":"second"}""", Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        using var before = await host.Client.GetAsync(secondPath + "$details");
        var original = RegistryJson.Parse(await before.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();

        using var rejected = await host.Client.PatchAsync(resource + "/meta",
            new StringContent("""{"defaultversionid":"v2"}""", Encoding.UTF8, "application/json"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("required_attribute_missing");
        using var unchanged = await host.Client.GetAsync(secondPath + "$details");
        await Assert.That(RegistryJson.Parse(await unchanged.Content.ReadAsByteArrayAsync()).RootElement.GetRawText())
            .IsEqualTo(original);
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("first");
        await Assert.That(await host.Client.GetStringAsync(secondPath)).IsEqualTo("second");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalInputUsesGeneratedVersionIdentityOnCreateAndPost(bool document)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(VersionIdentityModel)));
        var path = "/gs/g/rs/r" + (document ? "" : "$details");
        using var first = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = document
                ? new StringContent("first", Encoding.UTF8, "text/plain")
                : new StringContent("""{"reading":42,"contenttype":"text/plain","r":"first"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(first.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }
        using var created = await host.Client.SendAsync(first);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        using var firstDetails = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(firstDetails.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var firstMetadata = RegistryJson.Parse(await firstDetails.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(firstMetadata.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(firstMetadata.GetProperty("reading").GetInt32()).IsEqualTo(42);

        using var second = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = document
                ? new StringContent("second", Encoding.UTF8, "text/plain")
                : new StringContent("""{"reading":"42","contenttype":"text/plain","r":"second"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(second.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }
        using var posted = await host.Client.SendAsync(second);
        await Assert.That(posted.StatusCode).IsEqualTo(document ? HttpStatusCode.Created : HttpStatusCode.OK)
            .Because(await posted.Content.ReadAsStringAsync());
        using var secondDetails = await host.Client.GetAsync("/gs/g/rs/r/versions/2$details");
        await Assert.That(secondDetails.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var secondMetadata = RegistryJson.Parse(await secondDetails.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(secondMetadata.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(secondMetadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("first");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/2")).IsEqualTo("second");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalInputUsesExactVersionPathIdentityOnCreate(bool document)
    {
        var model = VersionIdentityModel.Replace("\"setversionid\":false", "\"setversionid\":true", StringComparison.Ordinal);
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(model)));
        using var request = new HttpRequestMessage(HttpMethod.Put,
            "/gs/g/rs/r/versions/2" + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("document", Encoding.UTF8, "text/plain")
                : new StringContent("""{"reading":"42","contenttype":"text/plain","r":"document"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync("/gs/g/rs/r/versions/2$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/2")).IsEqualTo("document");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConditionalInputUsesServerEpochOnVersionCreation(bool document)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(EpochModel)));
        using var request = new HttpRequestMessage(HttpMethod.Put,
            "/gs/g/rs/r/versions/1" + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("document", Encoding.UTF8, "text/plain")
                : new StringContent("""{"reading":42,"contenttype":"text/plain","r":"document"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }
        using var created = await host.Client.SendAsync(request);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo("document");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ConditionalInputUsesUpdatedEpochRatherThanRetainedOrGuardValue(bool document, bool guard)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: RegistryModel.Compile(RegistryJson.Parse(EpochModel)));
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r/versions/1$details", new StringContent(
            """{"contenttype":"text/plain","r":"before"}""", Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(document ? HttpMethod.Put : HttpMethod.Patch,
            "/gs/g/rs/r/versions/1" + (document ? "" : "$details"))
        {
            Content = document
                ? new StringContent("after", Encoding.UTF8, "text/plain")
                : new StringContent(guard ? """{"epoch":0,"reading":"42"}""" : """{"reading":"42"}""",
                    Encoding.UTF8, "application/json")
        };
        if (document)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
            if (guard)
            {
                await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-epoch", "0")).IsTrue();
            }
        }
        using var updated = await host.Client.SendAsync(request);
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await updated.Content.ReadAsStringAsync());
        using var details = await host.Client.GetAsync("/gs/g/rs/r/versions/1$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("epoch").GetInt32()).IsEqualTo(1);
        await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo("42");
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r/versions/1")).IsEqualTo(document ? "after" : "before");
    }

    [Test]
    [Arguments("counter", "1", false)]
    [Arguments("counter", "1", true)]
    [Arguments("text", "\"old\"", false)]
    [Arguments("text", "\"old\"", true)]
    public async Task DocumentWriteAuthorizesTargetVersionBeforeUsingRetainedDiscriminator(string kind, string reading, bool post)
    {
        var policy = new DenyVersionUpdates();
        await using var host = await HttpTests.TestHost.StartAsync(
            model: RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel)), policy: policy);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            "{\"kind\":\"" + kind + "\",\"reading\":" + reading + ",\"contenttype\":\"text/plain\",\"r\":\"before\"}",
            Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());
        using var before = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(before.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var original = RegistryJson.Parse(await before.Content.ReadAsByteArrayAsync()).RootElement.GetRawText();
        policy.DenyUpdates = true;

        using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("rejected", Encoding.UTF8, "text/plain")
        };
        if (post)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-versionid", "1")).IsTrue();
        }
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "not-an-integer")).IsTrue();
        using var rejected = await host.Client.SendAsync(request);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.Forbidden)
            .Because(await rejected.Content.ReadAsStringAsync());

        using var after = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(after.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(RegistryJson.Parse(await after.Content.ReadAsByteArrayAsync()).RootElement.GetRawText()).IsEqualTo(original);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("before");
    }

    [Test]
    [Arguments("thingmodel", "application/tm+json")]
    [Arguments("thingdescription", "application/td+json")]
    public async Task IncrementalPublicationIdentifiesTheStoredRevisionAndExactDocumentDigest(string kind, string type)
    {
        await using var host = await HttpTests.TestHost.StartAsync(
            model: WotRegistryProfiles.Compile(WotVersionProfile.Incremental));
        var path = $"/{kind}groups/g/{kind}s/pump";
        var bytes = Encoding.UTF8.GetBytes("""
            { "id":"urn:example:pump",
              "http://opcfoundation.org/UA/WoT-Binding/compatibilityLine":"urn:example:line:a" }
            """ + "\r\n");
        foreach (var (method, target, revision) in new[]
        {
            (HttpMethod.Put, path, "1"),
            (HttpMethod.Put, path + "/versions/1", "1"),
            (HttpMethod.Post, path, "2")
        })
        {
            using var request = new HttpRequestMessage(method, target) { Content = new ByteArrayContent(bytes) };
            request.Content.Headers.ContentType = new(type);
            request.Headers.Add("xRegistry-wotid", "urn:example:pump");
            using var response = await host.Client.SendAsync(request);
            await Assert.That(response.IsSuccessStatusCode).IsTrue().Because(await response.Content.ReadAsStringAsync());
            await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo(revision);
            var stored = await host.Client.GetByteArrayAsync(path + "/versions/" + revision);
            await Assert.That(stored.SequenceEqual(bytes)).IsTrue();
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(stored)).IsTrue();
            await Assert.That(response.Headers.GetValues("Content-Digest").Single())
                .IsEqualTo("sha-256=:" + Convert.ToBase64String(SHA256.HashData(stored)) + ":");
        }
        using var metadata = await host.Client.GetAsync(path + "$details");
        await Assert.That(metadata.Headers.Contains("Content-Digest")).IsFalse();
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer, "0.0.0-1", "1.2.3", "0.0.0-2")]
    [Arguments(WotVersionProfile.Incremental, "1", "42", "43")]
    public async Task WotConditionalHeadersUseOneDocumentDerivedAssignment(
        WotVersionProfile profile, string firstId, string authoredId, string nextId)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: WotConditionalModel(profile));
        const string path = "/thingmodelgroups/g/thingmodels/t";
        const string generated = """{"title":"Generated"}""";
        using var create = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent(generated, Encoding.UTF8, "application/tm+json")
        };
        await Assert.That(create.Headers.TryAddWithoutValidation("xRegistry-wotid", "urn:example:conditional")).IsTrue();
        await Assert.That(create.Headers.TryAddWithoutValidation("xRegistry-reading", "generated")).IsTrue();
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        await AssertWotConditionalVersionAsync(host.Client, path, firstId, "generated", "generated", generated);

        var authored = $$$"""{"id":"urn:example:conditional","version":{"model":"{{{authoredId}}}"}}""";
        using var publish = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(authored, Encoding.UTF8, "application/tm+json")
        };
        publish.Headers.Add("xRegistry-wotid", "urn:example:conditional");
        await Assert.That(publish.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var published = await host.Client.SendAsync(publish);
        await Assert.That(published.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await published.Content.ReadAsStringAsync());
        await AssertWotConditionalVersionAsync(host.Client, path, authoredId, "authored", "42", authored);

        const string next = """{"id":"urn:example:conditional","title":"Next"}""";
        using var append = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(next, Encoding.UTF8, "application/tm+json")
        };
        append.Headers.Add("xRegistry-wotid", "urn:example:conditional");
        await Assert.That(append.Headers.TryAddWithoutValidation("xRegistry-reading", "next")).IsTrue();
        using var appended = await host.Client.SendAsync(append);
        await Assert.That(appended.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await appended.Content.ReadAsStringAsync());
        await AssertWotConditionalVersionAsync(host.Client, path, nextId, "generated", "next", next);
    }

    [Test]
    [Arguments("thingdescription", "instance", "application/td+json", "application/td+json")]
    [Arguments("thingmodel", "model", "application/tm+json", "application/tm+json")]
    public async Task WotDocumentReadsPreventContentSniffing(string kind, string versionField,
        string submittedType, string expectedType)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: WotRegistryProfiles.Compile(WotVersionProfile.SemVer));
        var path = $"/{kind}groups/g/{kind}s/t";
        var document = $$$"""{"id":"urn:example:fixture","version":{"{{{versionField}}}":"1.2.3"}}""";
        using var create = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StringContent(document, Encoding.UTF8, submittedType) };
        create.Headers.Add("xRegistry-wotid", "urn:example:fixture");
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());

        foreach (var target in new[] { path, path + "/versions/1.2.3" })
        {
            using var get = await host.Client.GetAsync(target);
            await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(get.Content.Headers.ContentType?.MediaType).IsEqualTo(expectedType);
            await Assert.That(await get.Content.ReadAsStringAsync()).IsEqualTo(document);
            await Assert.That(get.Headers.TryGetValues("X-Content-Type-Options", out var getOptions)
                ? getOptions.Single() : null).IsEqualTo("nosniff");

            using var request = new HttpRequestMessage(HttpMethod.Head, target);
            using var head = await host.Client.SendAsync(request);
            await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(head.Content.Headers.ContentType?.MediaType).IsEqualTo(expectedType);
            await Assert.That(await head.Content.ReadAsByteArrayAsync()).IsEmpty();
            await Assert.That(head.Headers.TryGetValues("X-Content-Type-Options", out var headOptions)
                ? headOptions.Single() : null).IsEqualTo("nosniff");

            using var details = await host.Client.GetAsync(target + "$details");
            await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(details.Headers.Contains("X-Content-Type-Options")).IsFalse();
            var storedType = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement
                .GetProperty("contenttype").GetString()!;
            await Assert.That(System.Net.Http.Headers.MediaTypeHeaderValue.Parse(storedType).MediaType)
                .IsEqualTo(submittedType);
        }

        using var replace = new HttpRequestMessage(HttpMethod.Put, path + "/versions/1.2.3")
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(document))
        };
        replace.Headers.Add("xRegistry-wotid", "urn:example:fixture");
        using var replaced = await host.Client.SendAsync(replace);
        await Assert.That(replaced.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var raw = await host.Client.GetAsync(path);
        await Assert.That(raw.Content.Headers.ContentType?.MediaType).IsEqualTo(expectedType);
        await Assert.That(await raw.Content.ReadAsStringAsync()).IsEqualTo(document);
        var metadata = RegistryJson.Parse(await host.Client.GetByteArrayAsync(path + "/versions/1.2.3$details"));
        await Assert.That(metadata.RootElement.TryGetProperty("contenttype", out _)).IsFalse();
    }

    [Test]
    [Arguments("thingdescription", "text/html")]
    [Arguments("thingdescription", "application/xhtml+xml")]
    [Arguments("thingmodel", "image/svg+xml")]
    [Arguments("thingmodel", "application/json")]
    public async Task WotRejectsUnregisteredMediaBeforePublishing(string kind, string mediaType)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: WotRegistryProfiles.Compile(WotVersionProfile.SemVer));
        var path = $"/{kind}groups/g/{kind}s/t";
        using var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent("""{"id":"urn:example:fixture"}""", Encoding.UTF8, mediaType)
        };
        request.Headers.Add("xRegistry-wotid", "urn:example:fixture");
        using var rejected = await host.Client.SendAsync(request);
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(error.GetProperty("args").GetProperty("name").GetString()).IsEqualTo("contenttype");
        using var absent = await host.Client.GetAsync(path + "$details");
        await Assert.That(absent.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments("thingdescription", "instance", "application/td+json")]
    [Arguments("thingmodel", "model", "application/tm+json")]
    public async Task WotExactVersionPreservesAuthoredBytesInRawAndBinaryDocumentViews(
        string kind, string versionField, string mediaType)
    {
        await using var host = await HttpTests.TestHost.StartAsync(model: WotRegistryProfiles.Compile(WotVersionProfile.SemVer));
        var path = $"/{kind}groups/g/{kind}s/fixture";
        var grouping = kind == "thingdescription" ? "\"td:submodel\":{\"group\":{\"properties\":[\"reading\"]}}, " : "";
        var authored = Encoding.UTF8.GetBytes("{\r\n  " + grouping + "\"title\":\"caf\u00e9 \\u0026 lamp\", " +
            $"\"version\":{{\"{versionField}\":\"1.2.3\"}}, \"id\":\"urn:example:fixture\"\r\n}}\r\n");
        using var content = new ByteArrayContent(authored);
        content.Headers.ContentType = new(mediaType);
        using var create = new HttpRequestMessage(HttpMethod.Put, path) { Content = content };
        create.Headers.Add("xRegistry-wotid", "urn:example:fixture");
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());

        var version = path + "/versions/1.2.3";
        var raw = await host.Client.GetByteArrayAsync(version);
        await Assert.That(raw.AsSpan().SequenceEqual(authored)).IsTrue();
        using var projected = await host.Client.GetAsync($"{version}$doc?inline={kind}&binary");
        await Assert.That(projected.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await projected.Content.ReadAsStringAsync());
        var metadata = RegistryJson.Parse(await projected.Content.ReadAsByteArrayAsync()).RootElement;
        var inline = Convert.FromBase64String(metadata.GetProperty(kind + "base64").GetString()!);
        await Assert.That(inline.AsSpan().SequenceEqual(authored)).IsTrue();
    }

    [Test]
    public async Task WotDocumentSelectedVersionIsAuthorizedBeforeConditionalHeaders()
    {
        var policy = new DenyVersionUpdates();
        await using var host = await HttpTests.TestHost.StartAsync(
            model: WotConditionalModel(WotVersionProfile.SemVer), policy: policy);
        const string path = "/thingmodelgroups/g/thingmodels/t";
        const string document = """{"id":"urn:example:conditional","version":{"model":"1.2.3"}}""";
        using var create = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent(document, Encoding.UTF8, "application/tm+json")
        };
        create.Headers.Add("xRegistry-wotid", "urn:example:conditional");
        await Assert.That(create.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var created = await host.Client.SendAsync(create);
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await created.Content.ReadAsStringAsync());
        policy.DenyUpdates = true;

        using var update = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(document, Encoding.UTF8, "application/tm+json")
        };
        update.Headers.Add("xRegistry-wotid", "urn:example:conditional");
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-reading", "not-an-integer")).IsTrue();
        using var denied = await host.Client.SendAsync(update);
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Forbidden)
            .Because(await denied.Content.ReadAsStringAsync());
        await AssertWotConditionalVersionAsync(host.Client, path, "1.2.3", "authored", "42", document);
    }

    [Test]
    public async Task ObligationValidatorReceivesLogicalMembershipWithoutChangingVersions()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","maxversions":3,"attributes":{
              "link":{"type":"url","target":"/gs/rs"}
            }}}}}}
            """));
        var validator = new RecordingObligationValidator();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "membership-obligation-test",
            PublicRoot = new Uri("https://public.example/registry"),
            Model = model,
            AllowAnonymousReads = true,
            TimeProvider = new MembershipClock(),
            ObligationValidator = validator
        }, new InMemoryRegistryPersistence(), new DenyVersionUpdates());
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: engine);
        const string resource = "/gs/g/rs/r";
        const string firstPath = resource + "/versions/1";
        const string secondPath = resource + "/versions/v2";
        using var first = await host.Client.PutAsync(firstPath + "$details",
            new StringContent("""{"link":"/gs/g/rs/r","contenttype":"text/plain","r":"first"}""",
                Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var sticky = await host.Client.PatchAsync(resource + "/meta",
            new StringContent("""{"defaultversionid":"1"}""", Encoding.UTF8, "application/json"));
        await Assert.That(sticky.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await sticky.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(secondPath + "$details",
            new StringContent("""{"link":"/gs/g/rs/r","contenttype":"text/plain","r":"second"}""",
                Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        using var beforeFirst = await host.Client.GetAsync(firstPath + "$details");
        using var beforeSecond = await host.Client.GetAsync(secondPath + "$details");
        await Assert.That(beforeFirst.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(beforeSecond.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var firstMetadata = RegistryJson.Parse(await beforeFirst.Content.ReadAsByteArrayAsync()).RootElement;
        var secondMetadata = RegistryJson.Parse(await beforeSecond.Content.ReadAsByteArrayAsync()).RootElement;
        var firstEpoch = firstMetadata.GetProperty("epoch").GetUInt64();
        var secondEpoch = secondMetadata.GetProperty("epoch").GetUInt64();
        var firstModified = firstMetadata.GetProperty("modifiedat").GetString();
        var secondModified = secondMetadata.GetProperty("modifiedat").GetString();

        validator.Membership.Clear();
        using var switched = await host.Client.PatchAsync(resource + "/meta",
            new StringContent("""{"defaultversionid":"v2"}""", Encoding.UTF8, "application/json"));
        await Assert.That(switched.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await switched.Content.ReadAsStringAsync());
        await Assert.That(validator.Membership[firstPath]).IsFalse();
        await Assert.That(validator.Membership[secondPath]).IsTrue();
        using var afterFirst = await host.Client.GetAsync(firstPath + "$details");
        using var afterSecond = await host.Client.GetAsync(secondPath + "$details");
        await Assert.That(afterFirst.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(afterSecond.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var updatedFirst = RegistryJson.Parse(await afterFirst.Content.ReadAsByteArrayAsync()).RootElement;
        var updatedSecond = RegistryJson.Parse(await afterSecond.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(updatedFirst.GetProperty("epoch").GetUInt64()).IsEqualTo(firstEpoch);
        await Assert.That(updatedSecond.GetProperty("epoch").GetUInt64()).IsEqualTo(secondEpoch);
        await Assert.That(updatedFirst.GetProperty("modifiedat").GetString()).IsEqualTo(firstModified);
        await Assert.That(updatedSecond.GetProperty("modifiedat").GetString()).IsEqualTo(secondModified);
        await Assert.That(await host.Client.GetStringAsync(firstPath)).IsEqualTo("first");
        await Assert.That(await host.Client.GetStringAsync(secondPath)).IsEqualTo("second");
    }

    [Test]
    public async Task ObligationValidatorReceivesMembershipAfterModifiedAtAncestryReconciliation()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{
              "singular":"r","maxversions":3,"versionmode":"modifiedat","singleversionroot":true,"attributes":{
                "link":{"type":"url","target":"/gs/rs"}
              }
            }}}}}
            """));
        var validator = new RecordingObligationValidator();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "reconciled-membership-test",
            PublicRoot = new Uri("https://public.example/registry"),
            Model = model,
            AllowAnonymousReads = true,
            TimeProvider = new MembershipClock(),
            ObligationValidator = validator
        }, new InMemoryRegistryPersistence(), new DenyVersionUpdates());
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: engine);
        const string resource = "/gs/g/rs/r";
        const string older = resource + "/versions/a";
        const string newer = resource + "/versions/z";
        using var first = await host.Client.PutAsync(older + "$details", new StringContent(
            """{"modifiedat":"2010-01-01T00:00:00Z","link":"/gs/g/rs/r","contenttype":"text/plain","r":"first"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await first.Content.ReadAsStringAsync());
        using var second = await host.Client.PutAsync(newer + "$details", new StringContent(
            """{"modifiedat":"2020-01-01T00:00:00Z","description":"present","link":"/gs/g/rs/r","contenttype":"text/plain","r":"second"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await second.Content.ReadAsStringAsync());
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");

        validator.Membership.Clear();
        using var updated = await host.Client.PatchAsync("/gs/g", new StringContent(
            """{"constraints":{"rs.description":{"default":"added"}}}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await updated.Content.ReadAsStringAsync());
        using var olderDetails = await host.Client.GetAsync(older + "$details");
        using var newerDetails = await host.Client.GetAsync(newer + "$details");
        await Assert.That(olderDetails.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(newerDetails.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var olderMetadata = RegistryJson.Parse(await olderDetails.Content.ReadAsByteArrayAsync()).RootElement;
        var newerMetadata = RegistryJson.Parse(await newerDetails.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(olderMetadata.GetProperty("description").GetString()).IsEqualTo("added");
        await Assert.That(olderMetadata.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(newerMetadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(validator.Membership[older]).IsFalse();
        await Assert.That(validator.Membership[newer]).IsTrue();
        await Assert.That(await host.Client.GetStringAsync(resource)).IsEqualTo("second");
    }

    [Test]
    [Arguments("PUT", "/gs/g/rs/r", false)]
    [Arguments("PUT", "/gs/g/rs/r", true)]
    [Arguments("PUT", "/gs/g/rs/r/versions/v2", true)]
    [Arguments("POST", "/gs/g/rs/r", true)]
    public async Task BackendWithoutDocumentMetadataContractCannotSilentlyDiscardInput(
        string method, string path, bool includeMetadata)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel));
        var backend = new HeaderIgnoringBackend(model.Groups["gs"].Resources["rs"]);
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent("document", Encoding.UTF8, "text/plain")
        };
        if (includeMetadata)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-kind", "counter")).IsTrue();
            await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        }

        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed)
            .Because(await response.Content.ReadAsStringAsync());
        var problem = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("action_not_supported");
        await Assert.That(problem.GetProperty("detail").GetString())
            .IsEqualTo("The selected backend does not support Document metadata headers.");
        await Assert.That(response.Content.Headers.Allow.Contains("GET")).IsTrue();
        await Assert.That(response.Content.Headers.Allow.Contains("PUT")).IsFalse();
        await Assert.That(response.Content.Headers.Allow.Contains("POST")).IsFalse();
        await Assert.That(backend.ExecutionCount).IsZero();
        await Assert.That(backend.Published).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BackendWithoutDocumentMetadataContractAdvertisesOnlySupportedWrites(bool details)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel));
        var backend = new HeaderIgnoringBackend(model.Groups["gs"].Resources["rs"]);
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        using var request = new HttpRequestMessage(HttpMethod.Options, "/gs/g/rs/r" + (details ? "$details" : ""));
        using var response = await host.Client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await response.Content.ReadAsStringAsync());
        await Assert.That(response.Content.Headers.Allow.Contains("GET")).IsTrue();
        await Assert.That(response.Content.Headers.Allow.Contains("OPTIONS")).IsTrue();
        await Assert.That(response.Content.Headers.Allow.Contains("PUT")).IsEqualTo(details);
        await Assert.That(response.Content.Headers.Allow.Contains("POST")).IsEqualTo(details);
        await Assert.That(response.Content.Headers.Allow.Contains("PATCH")).IsEqualTo(details);
        var cors = response.Headers.GetValues("Access-Control-Allow-Methods").Single();
        await Assert.That(cors.Contains("PUT", StringComparison.Ordinal)).IsEqualTo(details);
        await Assert.That(cors.Contains("POST", StringComparison.Ordinal)).IsEqualTo(details);
        await Assert.That(cors.Contains("PATCH", StringComparison.Ordinal)).IsEqualTo(details);
    }

    [Test]
    [Arguments("/gs/g/rs/r")]
    [Arguments("/gs/g/rs/r/versions/v2")]
    public async Task DocumentContractCannotAdvertiseOrExecuteDocumentPatch(string path)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel));
        var backend = new DocumentAdvertisingBackend(model.Groups["gs"].Resources["rs"]);
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        using var optionsRequest = new HttpRequestMessage(HttpMethod.Options, path);
        using var options = await host.Client.SendAsync(optionsRequest);
        await Assert.That(options.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(options.Content.Headers.Allow.Contains("PUT")).IsTrue();
        await Assert.That(options.Content.Headers.Allow.Contains("PATCH")).IsFalse();
        await Assert.That(options.Headers.GetValues("Access-Control-Allow-Methods").Single()
            .Contains("PATCH", StringComparison.Ordinal)).IsFalse();

        using var rejected = await host.Client.PatchAsync(path,
            new StringContent("document", Encoding.UTF8, "text/plain"));
        await Assert.That(rejected.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        await Assert.That(RegistryJson.Parse(await rejected.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("code").GetString()).IsEqualTo("view_required");
        await Assert.That(rejected.Content.Headers.Allow.Contains("PATCH")).IsFalse();
        await Assert.That(backend.ExecutionCount).IsEqualTo(1);

        using var details = await host.Client.PatchAsync(path + "$details",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(backend.ExecutionCount).IsEqualTo(2);
    }

    [Test]
    public async Task ForwardingBackendPreservesRawHeadersForSnapshotBoundDecoding()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(GroupDefaultModel));
        var engine = new RegistryEngine(new()
        {
            RegistryId = "header-backend-test",
            PublicRoot = new Uri("https://public.example/registry"),
            Model = model,
            AllowAnonymousReads = true
        }, new InMemoryRegistryPersistence(), new DenyVersionUpdates());
        var backend = new ForwardingBackend(engine);
        await using var host = await HttpTests.TestHost.StartAsync(hostBackend: backend);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details", new StringContent(
            """{"kind":"flag","reading":false,"contenttype":"text/plain","r":"before"}""",
            Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await seeded.Content.ReadAsStringAsync());

        using var request = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-reading", "true")).IsTrue();
        using var response = await host.Client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await response.Content.ReadAsStringAsync());
        await Assert.That(backend.ReadCount).IsZero();
        await Assert.That(backend.LastDocumentOperation).IsNotNull();
        var operation = backend.LastDocumentOperation!;
        await Assert.That(operation.Metadata).IsNull();
        await Assert.That(operation.MetadataHeaders).IsNotNull();
        var headers = operation.MetadataHeaders!;
        await Assert.That(headers.Count).IsEqualTo(1);
        var header = headers[0];
        await Assert.That(header.Key.Equals("xRegistry-reading", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(header.Value.Single()).IsEqualTo("true");

        using var details = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("flag");
        await Assert.That(metadata.GetProperty("reading").GetBoolean()).IsTrue();
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("after");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentPutUsesRetainedReadonlyDiscriminatorWithoutTrustingHeader(bool includeIgnoredHeader)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
              "kind":{"type":"string","readonly":true,"required":true,"default":"counter","ifvalues":{
                "counter":{"siblingattributes":{"reading":{"type":"integer"}}}}},
              "*":{"type":"string"}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details",
            new StringContent("""{"contenttype":"text/plain","r":"before"}""", Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var update = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        if (includeIgnoredHeader)
        {
            await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-kind", "%invalid")).IsTrue();
        }
        using var updated = await host.Client.SendAsync(update);

        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var details = await host.Client.GetAsync("/gs/g/rs/r$details");
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("counter");
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
    }

    [Test]
    public async Task DocumentPutUsesResetDiscriminatorDefaultForConditionalHeader()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
              "kind":{"type":"string","required":true,"default":"counter","ifvalues":{
                "counter":{"siblingattributes":{"reading":{"type":"integer"}}}}},
              "*":{"type":"string"}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details",
            new StringContent("""{"kind":"other","contenttype":"text/plain","r":"before"}""",
                Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var update = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-kind", "null")).IsTrue();
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var updated = await host.Client.SendAsync(update);

        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var details = await host.Client.GetAsync("/gs/g/rs/r$details");
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("counter");
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
    }

    [Test]
    [Arguments("1")]
    [Arguments("\"1\"")]
    [Arguments("\"%31\"")]
    public async Task DocumentPutUsesRetainedDiscriminatorWithEncodedVersionHeader(string versionHeader)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
              "kind":{"type":"string","ifvalues":{"counter":{"siblingattributes":{"reading":{"type":"integer"}}}}},
              "*":{"type":"string"}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details",
            new StringContent("""{"kind":"counter","reading":1,"contenttype":"text/plain","r":"before"}""",
                Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var update = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-versionid", versionHeader)).IsTrue();
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var updated = await host.Client.SendAsync(update);

        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var details = await host.Client.GetAsync("/gs/g/rs/r$details");
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("counter");
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("after");
    }

    [Test]
    public async Task DocumentPutUsesTheRetainedVersionDiscriminatorForHeaderValues()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
              "kind":{"type":"string","ifvalues":{"counter":{"siblingattributes":{"reading":{"type":"integer"}}}}},
              "*":{"type":"string"}
            }}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var seeded = await host.Client.PutAsync("/gs/g/rs/r$details",
            new StringContent("""{"kind":"counter","reading":1,"contenttype":"text/plain","r":"before"}""",
                Encoding.UTF8, "application/json"));
        await Assert.That(seeded.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var update = new HttpRequestMessage(HttpMethod.Put, "/gs/g/rs/r")
        {
            Content = new StringContent("after", Encoding.UTF8, "text/plain")
        };
        await Assert.That(update.Headers.TryAddWithoutValidation("xRegistry-reading", "42")).IsTrue();
        using var updated = await host.Client.SendAsync(update);

        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var details = await host.Client.GetAsync("/gs/g/rs/r$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo("counter");
        await Assert.That(metadata.GetProperty("reading").ValueKind).IsEqualTo(JsonValueKind.Number);
        await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        await Assert.That(await host.Client.GetStringAsync("/gs/g/rs/r")).IsEqualTo("after");
    }

    private static RegistryModel WotConditionalModel(WotVersionProfile profile)
    {
        var source = WotRegistryProfiles.Compile(profile).Source.RootElement.GetRawText();
        var model = JsonNode.Parse(source)!.AsObject();
        var attributes = model["groups"]!["thingmodelgroups"]!["resources"]!["thingmodels"]!["attributes"]!;
        attributes["versionorigin"]!["ifvalues"] = JsonNode.Parse("""
            {"generated":{"siblingattributes":{"reading":{"type":"string"}}},
             "authored":{"siblingattributes":{"reading":{"type":"integer"}}}}
            """);
        return RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString()));
    }

    private static async Task AssertWotConditionalVersionAsync(HttpClient client, string resource, string version,
        string origin, string reading, string document)
    {
        var path = resource + "/versions/" + Uri.EscapeDataString(version);
        using var details = await client.GetAsync(path + "$details");
        await Assert.That(details.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await details.Content.ReadAsStringAsync());
        var metadata = RegistryJson.Parse(await details.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo(version);
        await Assert.That(metadata.GetProperty("versionorigin").GetString()).IsEqualTo(origin);
        await Assert.That(metadata.GetProperty("wotid").GetString()).IsEqualTo("urn:example:conditional");
        if (origin == "authored")
        {
            await Assert.That(metadata.GetProperty("reading").GetInt32())
                .IsEqualTo(int.Parse(reading, System.Globalization.CultureInfo.InvariantCulture));
        }
        else
        {
            await Assert.That(metadata.GetProperty("reading").GetString()).IsEqualTo(reading);
        }
        await Assert.That(await client.GetStringAsync(path)).IsEqualTo(document);
    }

    private static async Task CreateGroupWithInstanceDefaultAsync(HttpClient client, bool instanceDefault)
    {
        if (!instanceDefault)
        {
            return;
        }

        using var group = await client.PutAsync("/gs/g", new StringContent(
            """{"constraints":{"rs.kind":{"default":"flag"}}}""", Encoding.UTF8, "application/json"));
        await Assert.That(group.StatusCode).IsEqualTo(HttpStatusCode.Created)
            .Because(await group.Content.ReadAsStringAsync());
    }

    private static async Task AssertDefaultBranchAsync(HttpClient client, string path, bool instanceDefault)
    {
        using var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK)
            .Because(await response.Content.ReadAsStringAsync());
        var metadata = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(metadata.GetProperty("kind").GetString()).IsEqualTo(instanceDefault ? "flag" : "counter");
        if (instanceDefault)
        {
            await Assert.That(metadata.GetProperty("reading").ValueKind).IsEqualTo(JsonValueKind.True);
        }
        else
        {
            await Assert.That(metadata.GetProperty("reading").GetInt32()).IsEqualTo(42);
        }
    }

    private sealed class MembershipClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class DenyVersionUpdates : IRegistryAuthorizationPolicy
    {
        internal bool DenyUpdates { get; set; }

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(!DenyUpdates || access != RegistryAccess.Update || path.Kind != RegistryPathKind.Version);
    }

    private sealed class RecordingObligationValidator : IRegistryMetadataObligationValidator
    {
        internal Dictionary<string, bool> Membership { get; } = new(StringComparer.Ordinal);

        public ValueTask ValidateAsync(RegistryMetadataObligationContext context,
            CancellationToken cancellationToken = default)
        {
            if (context.Path.Kind == RegistryPathKind.Version)
            {
                Membership[context.Path.EscapedPath] = context.Metadata.RootElement.GetProperty("isdefault").GetBoolean();
            }
            return ValueTask.CompletedTask;
        }
    }

    private class HeaderIgnoringBackend(RegistryResourceDefinition resource) : IRegistryHostBackend
    {
        private static readonly RegistryAction[] s_actions =
            [RegistryAction.Read, RegistryAction.Head, RegistryAction.Options,
                RegistryAction.Replace, RegistryAction.Patch, RegistryAction.Post];
        public Uri PublicRoot { get; } = new("https://public.example/registry");
        public RegistryLimits Limits { get; } = new();
        internal int ExecutionCount { get; private set; }
        internal bool Published { get; private set; }

        public ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath,
            RegistryOperationContext context, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(RegistryPath.Parse(escapedPath));

        public ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
            RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new RegistryRouteDescription(path, "custom", resource, s_actions));

        public async ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
            CancellationToken cancellationToken = default)
        {
            ExecutionCount++;
            var result = new RegistryResult(RegistryResultKind.Success, operation.Path, RegistryJson.Parse("{}"),
                allowedActions: operation.Action == RegistryAction.Options ? s_actions : null);
            if (context.PrepareResponseAsync is { } prepare)
            {
                await prepare(result, cancellationToken);
            }

            Published = true;
            return result;
        }
    }

    private sealed class DocumentAdvertisingBackend(RegistryResourceDefinition resource) :
        HeaderIgnoringBackend(resource), IDocumentMetadataRegistryHostBackend
    {
    }

    private sealed class ForwardingBackend(RegistryEngine engine) : IDocumentMetadataRegistryHostBackend
    {
        public Uri PublicRoot => engine.PublicRoot;
        public RegistryLimits Limits => engine.Limits;
        internal int ReadCount { get; private set; }
        internal RegistryOperation? LastDocumentOperation { get; private set; }

        public ValueTask AuthorizeRequestAsync(RegistryAction action, RegistryPath path, RegistryOperationContext context,
            CancellationToken cancellationToken = default) =>
            engine.AuthorizeRequestAsync(action, path, context, cancellationToken);

        public ValueTask<RegistryPath> ResolvePathAsync(RegistryAction action, string escapedPath,
            RegistryOperationContext context, CancellationToken cancellationToken = default) =>
            engine.ResolvePathAsync(action, escapedPath, context, cancellationToken);

        public ValueTask<RegistryRouteDescription> DescribeAsync(RegistryAction action, RegistryPath path,
            RegistryOperationContext context, IReadOnlyList<KeyValuePair<string, string?>> parameters,
            CancellationToken cancellationToken = default) =>
            engine.DescribeAsync(action, path, context, parameters, cancellationToken);

        public ValueTask<RegistryResult> ExecuteAsync(RegistryOperation operation, RegistryOperationContext context,
            CancellationToken cancellationToken = default)
        {
            if (operation.Action == RegistryAction.Read)
            {
                ReadCount++;
            }
            if (operation.MetadataHeaders is not null)
            {
                LastDocumentOperation = operation;
            }
            return engine.ExecuteAsync(operation, context, cancellationToken);
        }
    }
}
