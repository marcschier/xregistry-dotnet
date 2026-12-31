// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.File;
using XRegistry.Federation;
using XRegistry.Http;
using XRegistry.Oci.Tests;

namespace XRegistry.Bridge.Tests;

public class BridgeAliasTests
{
    [Test]
    [Arguments(false, "")]
    [Arguments(true, "")]
    [Arguments(false, "$doc")]
    [Arguments(true, "$doc")]
    public async Task DirectAliasMetaViewsHonorLogicalSourceAuthorization(bool dangling, string query)
    {
        var source = AliasSource.Create("one", "v1",
            new Dictionary<string, string> { ["alias"] = dangling ? "/dirs/g/files/missing" : "/dirs/g/files/real" });
        var inherited = source.Override!;
        source.Override = (request, token) => request.Target == "/dirs/g/files/alias/meta"
            ? throw new FederationException(FederationErrorCode.PolicyDenied, "The logical alias Meta is not authorized.")
            : inherited(request, token);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/alias/meta" + query);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("source_policydenied");
        await Assert.That(source.Reads.Any(read => read.Target == "/dirs/g/files/alias/meta")).IsTrue();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task OneHopAliasKeepsAliasIdentityAndEveryReadInItsSelectedSource()
    {
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string>
        {
            ["alias"] = "/dirs/g/files/real"
        });
        var later = new ControlledSource("later", "v2", ["alias", "real"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var shallow = await client.GetAsync("/registry/dirs/g/files/alias$details");
        await Assert.That(shallow.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var shallowMetadata = await BridgeFixture.Json(shallow);
        await Assert.That(shallowMetadata.TryGetProperty("meta", out _)).IsFalse();
        await Assert.That(shallowMetadata.GetProperty("fileid").GetString()).IsEqualTo("alias");
        await Assert.That(shallowMetadata.GetProperty("versionid").GetString()).IsEqualTo("v1");
        using var resource = await client.GetAsync("/registry/dirs/g/files/alias$details?inline=meta");
        await Assert.That(resource.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = await BridgeFixture.Json(resource);
        await Assert.That(metadata.GetProperty("fileid").GetString()).IsEqualTo("alias");
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(metadata.GetProperty("self").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files/alias$details");
        await Assert.That(metadata.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo("/dirs/g/files/real");
        await Assert.That(metadata.GetProperty("meta").GetProperty("fileid").GetString()).IsEqualTo("alias");
        using var meta = await client.GetAsync("/registry/dirs/g/files/alias/meta");
        await Assert.That((await BridgeFixture.Json(meta)).GetProperty("defaultversionid").GetString()).IsEqualTo("v1");
        using var version = await client.GetAsync("/registry/dirs/g/files/alias/versions/v1$details");
        var versionJson = await BridgeFixture.Json(version);
        await Assert.That(versionJson.GetProperty("xid").GetString()).IsEqualTo("/dirs/g/files/alias/versions/v1");
        await Assert.That(versionJson.GetProperty("fileid").GetString()).IsEqualTo("alias");
        using var document = await client.GetAsync("/registry/dirs/g/files/alias");
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF0D0A41");
        await Assert.That(document.Headers.GetValues("xRegistry-xid").Single()).IsEqualTo("/dirs/g/files/alias");
        var origins = RegistryJson.Parse(document.Headers.GetValues("X-Bridge-Origins").Single()).RootElement;
        var supplier = origins.EnumerateObject().Single();
        await Assert.That(supplier.Name).IsEqualTo("/dirs/g/files/real/versions/v1");
        await Assert.That(supplier.Value.GetProperty("source").GetString()).IsEqualTo("local");
        await Assert.That(supplier.Value.GetProperty("revision").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Null);
        await Assert.That(document.Headers.GetValues("xRegistry-self").Single())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias");
        await Assert.That(document.Headers.GetValues("xRegistry-detailsurl").Single())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias$details");
        await Assert.That(document.Headers.GetValues("xRegistry-metaurl").Single())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias/meta");
        await Assert.That(document.Headers.GetValues("xRegistry-versionsurl").Single())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias/versions");
        await Assert.That(document.Headers.GetValues("xRegistry-versionscount").Single()).IsEqualTo("1");
        await Assert.That(document.Content.Headers.ContentLocation).IsNull();
        using var missing = await client.GetAsync("/registry/dirs/g/files/alias/versions/v2");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await later.AssertOnlySiblingChecksAsync();
    }

    [Test]
    [Arguments("GET", false)]
    [Arguments("HEAD", false)]
    [Arguments("GET", true)]
    [Arguments("HEAD", true)]
    public async Task AliasDocumentHeadersKeepLogicalResourceOrVersionIdentity(string method, bool exactVersion)
    {
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string>
        {
            ["alias"] = "/dirs/g/files/real"
        });
        var later = new ControlledSource("later", "v2", ["alias", "real"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()]);
        using var client = BridgeFixture.Client(app);
        var xid = "/dirs/g/files/alias" + (exactVersion ? "/versions/v1" : "");
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry" + xid);
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("xRegistry-xid").Single()).IsEqualTo(xid);
        await Assert.That(response.Headers.GetValues("xRegistry-self").Single())
            .IsEqualTo("https://bridge.example/registry" + xid);
        await Assert.That(response.Headers.GetValues("xRegistry-detailsurl").Single())
            .IsEqualTo("https://bridge.example/registry" + xid + "$details");
        await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("v1");
        if (exactVersion)
        {
            await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias/versions/v1");
            await Assert.That(response.Headers.Contains("xRegistry-metaurl")).IsFalse();
            await Assert.That(response.Headers.Contains("xRegistry-versionsurl")).IsFalse();
            await Assert.That(response.Headers.Contains("xRegistry-versionscount")).IsFalse();
        }
        else
        {
            await Assert.That(response.Content.Headers.ContentLocation).IsNull();
            await Assert.That(response.Headers.GetValues("xRegistry-metaurl").Single())
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias/meta");
            await Assert.That(response.Headers.GetValues("xRegistry-versionsurl").Single())
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias/versions");
            await Assert.That(response.Headers.GetValues("xRegistry-versionscount").Single()).IsEqualTo("1");
        }
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(method == "GET" ? "00FF0D0A41" : "");
        await later.AssertOnlySiblingChecksAsync();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET", false, false, false)]
    [Arguments("HEAD", false, false, false)]
    [Arguments("GET", true, false, false)]
    [Arguments("HEAD", true, false, false)]
    [Arguments("GET", false, true, false)]
    [Arguments("HEAD", false, true, false)]
    [Arguments("GET", true, true, false)]
    [Arguments("HEAD", true, true, false)]
    [Arguments("GET", false, false, true)]
    [Arguments("HEAD", false, false, true)]
    [Arguments("GET", true, false, true)]
    [Arguments("HEAD", true, false, true)]
    [Arguments("GET", false, true, true)]
    [Arguments("HEAD", false, true, true)]
    [Arguments("GET", true, true, true)]
    [Arguments("HEAD", true, true, true)]
    public async Task AliasDocumentRedirectKeepsLogicalIdentityAndSelectedSource(
        string method, bool exactVersion, bool producerOwned, bool external)
    {
        const string url = "https://documents.example/item?sig=%41+%2B";
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string>
        {
            ["alias"] = "/dirs/g/files/real"
        });
        source.Producer = producerOwned;
        var inherited = source.Override!;
        source.Override = async (request, token) =>
        {
            var read = await inherited(request, token);
            if (request.Operation == FederationOperation.Document)
            {
                return external
                    ? FederationReadResult.FromExternalDocument(read.SelectedXid, source.Context,
                        RegistryJson.Parse(new JsonObject { ["kind"] = "external", ["uri"] = url }.ToJsonString()).RootElement)
                    : read;
            }
            var entity = request.Operation == FederationOperation.Entity &&
                request.Target is ("/dirs/g/files/real" or "/dirs/g/files/real/versions/v1");
            var collection = request.Operation == FederationOperation.Collection &&
                request.Target == "/dirs/g/files/real/versions";
            if (!entity && !collection) { return read; }
            var metadata = JsonNode.Parse(read.Metadata.GetRawText())!.AsObject();
            if (entity) { metadata["entity"]!["fileurl"] = url; }
            else
            {
                foreach (var member in metadata["entities"]!.AsObject())
                {
                    member.Value!["fileurl"] = url;
                }
            }
            return FederationReadResult.FromMetadata(read.SelectedXid, read.Context,
                RegistryJson.Parse(metadata.ToJsonString()).RootElement);
        };
        var later = new ControlledSource("later", "v2", ["alias", "real"]);
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()], options);
        using var client = BridgeFixture.Client(app);
        var xid = "/dirs/g/files/alias" + (exactVersion ? "/versions/v1" : "");
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry" + xid);
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(response.Headers.Location!.OriginalString).IsEqualTo(url);
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-fileurl").Single()))
            .IsEqualTo(url);
        await Assert.That(response.Headers.GetValues("xRegistry-xid").Single()).IsEqualTo(xid);
        await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("v1");
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("alias");
        if (exactVersion)
        {
            await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/alias/versions/v1");
        }
        else { await Assert.That(response.Content.Headers.ContentLocation).IsNull(); }
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document &&
            read.Target == "/dirs/g/files/real/versions/v1")).IsTrue();
        await later.AssertOnlySiblingChecksAsync(!producerOwned);
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DanglingAndSecondHopAliasesHaveOnlyIdentityShapeAndNeverFollowAgain(bool secondHop)
    {
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string>
        {
            ["alias"] = secondHop ? "/dirs/g/files/second" : "/dirs/g/files/absent",
            ["second"] = "/dirs/g/files/real"
        });
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var resource = await client.GetAsync("/registry/dirs/g/files/alias$details");
        var value = await BridgeFixture.Json(resource);
        await Assert.That(resource.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", value.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)))
            .IsEqualTo("fileid,meta,metaurl,self,xid");
        await Assert.That(value.GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo(secondHop ? "/dirs/g/files/second" : "/dirs/g/files/absent");
        using var versions = await client.GetAsync("/registry/dirs/g/files/alias/versions");
        await Assert.That(versions.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(versions)).EnumerateObject().Count()).IsEqualTo(0);
        using var explicitVersion = await client.GetAsync("/registry/dirs/g/files/alias/versions/v1$details");
        await Assert.That(explicitVersion.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var document = await client.GetAsync("/registry/dirs/g/files/alias");
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await document.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(source.Reads.Any(read => read.Target.StartsWith("/dirs/g/files/real", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("origin", HttpStatusCode.Forbidden)]
    [Arguments("competitor", HttpStatusCode.Forbidden)]
    [Arguments("transport", HttpStatusCode.ServiceUnavailable)]
    [Arguments("occupied", HttpStatusCode.NotImplemented)]
    public async Task DanglingAliasRequiresConfirmedAbsenceAcrossSources(string scenario, HttpStatusCode expected)
    {
        const string target = "/dirs/g/files/missing";
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string> { ["alias"] = target });
        var other = new ControlledSource("remote", "v2", ["missing"]);
        if (scenario != "occupied")
        {
            var denied = scenario is "origin" or "transport" ? source : other;
            var original = denied.Override;
            denied.Override = (request, token) => request.Target == target
                ? throw new FederationException(scenario == "transport" ? FederationErrorCode.Unavailable :
                    FederationErrorCode.PolicyDenied, "Target lookup failed.")
                : original is null ? denied.ReadDefault(request) : original(request, token);
        }
        await using var app = await BridgeFixture.StartAsync([source.Registration(), other.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/alias$details");
        await Assert.That(response.StatusCode).IsEqualTo(expected);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
            .IsEqualTo(scenario switch
            {
                "occupied" => "source_unsupportedoperation",
                "transport" => "source_unavailable",
                _ => "source_policydenied"
            });
        await Assert.That(other.Reads.Any(r => r.Target == target)).IsEqualTo(scenario is "occupied" or "competitor");
    }

    [Test]
    public async Task AliasCannotBeProjectedOntoAnUnrelatedAggregateTargetShadow()
    {
        var local = new ControlledSource("local", "local-v", ["real"]);
        var remote = AliasSource.Create("remote", "v1", new Dictionary<string, string> { ["alias"] = "/dirs/g/files/real" });
        await using var app = await BridgeFixture.StartAsync([local.Registration(), remote.Registration()]);
        using var client = BridgeFixture.Client(app);
        foreach (var path in new[] { "/alias$details", "/alias/meta", "", "$doc" })
        {
            using var response = await client.GetAsync("/registry/dirs/g/files" + path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotImplemented).Because(path);
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("alias_origin_conflict");
        }
        await Assert.That(remote.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
        using var winner = await client.GetAsync("/registry/dirs/g/files/real$details");
        await Assert.That((await BridgeFixture.Json(winner)).GetProperty("versionid").GetString()).IsEqualTo("local-v");
        await using var direct = await BridgeFixture.StartAsync([remote.Registration()]);
        using var sourceClient = BridgeFixture.Client(direct);
        using var alias = await sourceClient.GetAsync("/registry/dirs/g/files/alias$details?inline=meta");
        var metadata = await BridgeFixture.Json(alias);
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(metadata.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo("/dirs/g/files/real");
    }

    [Test]
    public async Task LocalNormalResourceShadowsARemoteAliasAsOneResourceUnit()
    {
        var local = new ControlledSource("local", "local-v", ["alias"]);
        var remote = AliasSource.Create("remote", "remote-v", new Dictionary<string, string> { ["alias"] = "/dirs/g/files/real" });
        await using var app = await BridgeFixture.StartAsync([local.Registration(), remote.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/alias$details");
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("versionid").GetString()).IsEqualTo("local-v");
        await remote.AssertOnlySiblingChecksAsync();
    }

    [Test]
    public async Task StructurallyIdenticalButIndependentTypesCannotBeAliasTargets()
    {
        var document = JsonNode.Parse(BridgeFixture.ModelText)!.AsObject();
        document["groups"]!["independent"] = new JsonObject
        {
            ["singular"] = "independent",
            ["resources"] = new JsonObject { ["files"] = document["groups"]!["dirs"]!["resources"]!["files"]!.DeepClone() }
        };
        var model = RegistryModel.Compile(RegistryJson.Parse(document.ToJsonString()));
        var source = AliasSource.Create("local", "v1", new Dictionary<string, string>
        {
            ["alias"] = "/independent/g/files/real"
        });
        source.Model = model;
        await using var app = await BridgeFixture.StartAsync([source.Registration()], BridgeFixture.Options with { Model = model });
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/alias$details");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("malformed_xref");
        await Assert.That(source.Reads.Any(read => read.Target.StartsWith("/independent/", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FrozenOciImportedTypeAliasPreservesDefaultExplicitVersionAndBytes(bool producerOwned)
    {
        var directory = Path.Combine(BridgeFixture.Repository, "tests", "Conformance", "Sources",
            "workingdrafts", "federation", "samples", "oci", "layout");
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        try
        {
            foreach (var (path, bytes) in AuthoredCapture.LoadLayout(directory))
            {
                var target = Path.Combine(root.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await System.IO.File.WriteAllBytesAsync(target, bytes);
            }
            await CheckImportedAliasAsync(new Uri(root.FullName + Path.DirectorySeparatorChar), producerOwned);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckImportedAliasAsync(Uri endpoint, bool producerOwned)
    {
        await using var bootstrap = await FileRegistrySource.OpenAsync(endpoint, FileRegistryLayout.OciLayout, "offline", endpoint);
        var registration = new FederationSourceRegistration("oci-file", FederationRepresentation.DocumentView, async (budget, token) =>
        {
            var opened = await FileRegistrySource.OpenAsync(endpoint, FileRegistryLayout.OciLayout, "offline", endpoint, budget, token);
            return new FederationSourceLease(producerOwned ? new ProducerSource(opened) : opened, opened.DisposeAsync);
        });
        await using var app = await BridgeFixture.StartAsync([registration], BridgeFixture.Options with { Model = bootstrap.Model });
        using var client = BridgeFixture.Client(app);
        using var metadata = await client.GetAsync("/registry/imports/shared/files/alias$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var value = await BridgeFixture.Json(metadata);
        await Assert.That(value.GetProperty("fileid").GetString()).IsEqualTo("alias");
        await Assert.That(value.TryGetProperty("meta", out _)).IsFalse();
        using var inlined = await client.GetAsync("/registry/imports/shared/files/alias$details?inline=meta");
        await Assert.That(inlined.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(inlined)).GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo("/dirs/main/files/sample");
        using var versionMetadata = await client.GetAsync("/registry/imports/shared/files/alias/versions/v1$details");
        await Assert.That(versionMetadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(versionMetadata)).GetProperty("fileid").GetString()).IsEqualTo("alias");
        using var versions = await client.GetAsync("/registry/imports/shared/files/alias/versions");
        await Assert.That(versions.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(versions)).TryGetProperty("v1", out _)).IsTrue();
        using var document = await client.GetAsync("/registry/imports/shared/files/alias/versions/v1");
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("7B2274797065223A22737472696E67227D0A");
        await Assert.That(document.Content.Headers.ContentLocation!.AbsoluteUri)
            .IsEqualTo("https://bridge.example/registry/imports/shared/files/alias/versions/v1");
    }

    private sealed class ProducerSource(IFederationReadSource source) : IFederationReadSource
    {
        public NativeRegistryContext Context => source.Context;
        public RegistryModel? Model => source.Model;
        public System.Text.Json.JsonElement Capabilities => RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement;
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            source.ReadAsync(request, cancellationToken);
    }
}

internal static class AliasSource
{
    internal static ControlledSource Create(string name, string version, IReadOnlyDictionary<string, string> aliases)
    {
        var source = new ControlledSource(name, version, ["real", .. aliases.Keys]);
        source.Override = (request, _) =>
        {
            var parts = request.Target.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 && aliases.TryGetValue(parts[3], out var target))
            {
                if (request.Operation != FederationOperation.Entity || parts.Length > 5)
                {
                    throw new FederationException(FederationErrorCode.UnsupportedOperation, "The producer must resolve this native alias in its own source.");
                }
                var owner = "/dirs/g/files/" + parts[3];
                var meta = new JsonObject
                {
                    ["fileid"] = parts[3],
                    ["xid"] = owner + "/meta",
                    ["self"] = source.Context.Source + owner + "/meta",
                    ["xref"] = target
                };
                var entity = parts.Length == 5 ? meta : new JsonObject
                {
                    ["fileid"] = parts[3],
                    ["xid"] = owner,
                    ["self"] = source.Context.Source + owner + "$details",
                    ["metaurl"] = source.Context.Source + owner + "/meta",
                    ["meta"] = meta
                };
                return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, source.Context,
                    RegistryJson.Parse(new JsonObject { ["entity"] = entity }.ToJsonString()).RootElement));
            }
            return source.ReadDefault(request);
        };
        return source;
    }
}
