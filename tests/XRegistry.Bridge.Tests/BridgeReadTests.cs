// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.File;
using XRegistry.Federation;
using XRegistry.Http;
using XRegistry.Samples.Bridge;

namespace XRegistry.Bridge.Tests;

public class BridgeReadTests
{
    [Test]
    public async Task SourceFailureExposesOnlyTheOutcomeAndStatusToTheBridgeLogger()
    {
        var source = new ControlledSource("upstream", "v1", [])
        {
            Override = (_, _) => throw new FederationException(FederationErrorCode.Unavailable,
                "private-marker", "private-marker", new IOException("private-marker"))
            {
                HttpStatusCode = 404,
                HttpTransactionId = "private-marker",
                HttpProblemDetails = RegistryJson.Parse("""{"detail":"private-marker"}""").RootElement
            }
        };
        await using var bridge = await BridgeFixture.StartAsync([source.Registration()]);
        var logger = new FailureLogger();
        bridge.Services.GetRequiredService<ILoggerFactory>().AddProvider(logger);
        using var client = BridgeFixture.Client(bridge);
        using var response = await client.GetAsync("/registry");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That((await response.Content.ReadAsStringAsync()).Contains("private-marker", StringComparison.Ordinal)).IsFalse();
        await Assert.That(response.Headers.ToString().Contains("private-marker", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logger.Message).Contains("Unavailable");
        await Assert.That(logger.Message).Contains("404");
        await Assert.That(logger.Message!.Contains("private-marker", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logger.Exception).IsNull();
    }

    private sealed class FailureLogger : ILoggerProvider, ILogger
    {
        internal string? Message { get; private set; }
        internal Exception? Exception { get; private set; }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name != "BridgeReadFailure") { return; }
            Message = formatter(state, exception);
            Exception = exception;
        }
        public void Dispose() { }
    }

    [Test]
    public async Task TransformedRegistryMetadataDoesNotReuseTheUpstreamStrongValidator()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("{}"));
        var root = BridgeFixture.Common("/", "registryid", "upstream", "https://origin.example");
        root["specversion"] = "1.0-rc4";
        var bytes = Encoding.UTF8.GetBytes(root.ToJsonString());
        await using var upstream = await BridgeFixture.StartAsync([new ControlledSource("unused", "v1", []).Registration()],
            configure: app =>
            {
                app.MapGet("/origin/", (HttpContext http) =>
                {
                    http.Response.Headers.ETag = "\"upstream-exact\"";
                    return Results.Bytes(bytes, "application/json");
                });
                app.MapGet("/origin/model", () => Results.Text(model.EffectiveModel.RootElement.GetRawText(), "application/json"));
                app.MapGet("/origin/capabilities", () => Results.Text(
                    """{"available":{"entities":{"mutable":false},"model":{"mutable":false}},"flags":[],"pagination":false}""",
                    "application/json"));
            });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(upstream.Urls.Single()), "/origin/"),
            new() { AllowLoopbackHttp = true });
        var registration = new FederationSourceRegistration("upstream", FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(source, static () => ValueTask.CompletedTask)));
        await using var bridge = await BridgeFixture.StartAsync([registration], BridgeFixture.Options with { Model = source.Model });
        using var client = BridgeFixture.Client(bridge);
        using var response = await client.GetAsync("/registry");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await response.Content.ReadAsStringAsync());
        await Assert.That(source.Observations.Last(item => item.SelectedXid == "/").ETag).IsEqualTo("\"upstream-exact\"");
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("registryid").GetString()).IsEqualTo("bridge");
        await Assert.That(response.Headers.Contains("ETag")).IsFalse();
    }

    [Test]
    public async Task RootAndGroupCollectionsComposeOrderedResourceUnits()
    {
        var local = new ControlledSource("local", "local-v", ["shared", "local"]);
        var remote = new ControlledSource("remote", "remote-v", ["shared", "remote"]);
        await using var app = await BridgeFixture.StartAsync([local.Registration(), remote.Registration()]);
        using var client = BridgeFixture.Client(app);

        using var root = await client.GetAsync("/registry");
        await Assert.That(root.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var rootJson = await BridgeFixture.Json(root);
        await Assert.That(rootJson.GetProperty("registryid").GetString()).IsEqualTo("bridge");
        await Assert.That(rootJson.GetProperty("dirscount").GetInt32()).IsEqualTo(1);
        await Assert.That(rootJson.GetProperty("dirsurl").GetString()).IsEqualTo("https://bridge.example/registry/dirs");
        await Assert.That(rootJson.TryGetProperty("capabilities", out _)).IsFalse();
        await Assert.That(rootJson.TryGetProperty("model", out _)).IsFalse();
        await Assert.That(rootJson.TryGetProperty("modelsource", out _)).IsFalse();
        await Assert.That(rootJson.GetProperty("site").GetString()).IsEqualTo("https://local.example/domain");
        await Assert.That(rootJson.TryGetProperty("origin", out _)).IsFalse();

        using var configuration = await client.GetAsync("/registry?inline=capabilities,model,modelsource");
        await Assert.That(configuration.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var configured = await BridgeFixture.Json(configuration);
        await Assert.That(configured.GetProperty("capabilities").GetProperty("federation").GetProperty("resolution").GetString()).IsEqualTo("producer");
        await Assert.That(configured.GetProperty("model").GetProperty("attributes").GetProperty("registryid").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(configured.GetProperty("modelsource").GetProperty("attributes").GetProperty("site").GetProperty("type").GetString()).IsEqualTo("url");

        using var group = await client.GetAsync("/registry/dirs/g");
        var groupJson = await BridgeFixture.Json(group);
        await Assert.That(group.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(groupJson.GetProperty("filescount").GetInt32()).IsEqualTo(3);
        await Assert.That(groupJson.GetProperty("filesurl").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files");
        var groupOrigin = RegistryJson.Parse(group.Headers.GetValues("X-Bridge-Origins").Single()).RootElement.EnumerateObject().Single();
        await Assert.That(groupOrigin.Name).IsEqualTo("/dirs/g");
        await Assert.That(groupOrigin.Value.GetProperty("source").GetString()).IsEqualTo("local");

        using var resources = await client.GetAsync("/registry/dirs/g/files");
        var resourceJson = await BridgeFixture.Json(resources);
        await Assert.That(resources.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", resourceJson.EnumerateObject().Select(item => item.Name)))
            .IsEqualTo("local,remote,shared");
        await Assert.That(resourceJson.GetProperty("shared").GetProperty("versionid").GetString()).IsEqualTo("local-v");
        await Assert.That(resourceJson.GetProperty("shared").GetProperty("self").GetString())
            .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared$details");
        await Assert.That(resourceJson.GetProperty("remote").GetProperty("versionid").GetString()).IsEqualTo("remote-v");
    }

    [Test]
    public async Task ResourceShadowOwnsEveryVersionAndDocumentAfterSiblingChecks()
    {
        var local = new ControlledSource("local", "v1", ["shared"]);
        var remote = new ControlledSource("remote", "v2", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([local.Registration(), remote.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var document = await client.GetAsync("/registry/dirs/g/files/shared");
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF0D0A41");
        await Assert.That(document.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("v1");
        await Assert.That(document.Content.Headers.ContentLocation).IsNull();
        using var missingVersion = await client.GetAsync("/registry/dirs/g/files/shared/versions/v2$details");
        await Assert.That(missingVersion.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using var versions = await client.GetAsync("/registry/dirs/g/files/shared/versions");
        await Assert.That(string.Join(",", (await BridgeFixture.Json(versions)).EnumerateObject().Select(item => item.Name))).IsEqualTo("v1");
        await remote.AssertOnlySiblingChecksAsync();
        await Assert.That(local.Opens).IsEqualTo(local.Closes);
    }

    [Test]
    [Arguments("GET", false)]
    [Arguments("HEAD", false)]
    [Arguments("GET", true)]
    [Arguments("HEAD", true)]
    public async Task DocumentHeadersDistinguishResourceAndVersionIdentity(string method, bool exactVersion)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        var xid = "/dirs/g/files/shared" + (exactVersion ? "/versions/v1" : "");
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry" + xid);
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("xRegistry-xid").Single()).IsEqualTo(xid);
        await Assert.That(response.Headers.GetValues("xRegistry-self").Single())
            .IsEqualTo("https://bridge.example/registry" + xid);
        await Assert.That(response.Headers.GetValues("xRegistry-detailsurl").Single())
            .IsEqualTo("https://bridge.example/registry" + xid + "$details");
        await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("v1");
        await Assert.That(response.Content.Headers.ContentDisposition!.DispositionType).IsEqualTo("attachment");
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("shared");
        if (exactVersion)
        {
            await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1");
            await Assert.That(response.Headers.Contains("xRegistry-metaurl")).IsFalse();
            await Assert.That(response.Headers.Contains("xRegistry-versionsurl")).IsFalse();
            await Assert.That(response.Headers.Contains("xRegistry-versionscount")).IsFalse();
        }
        else
        {
            await Assert.That(response.Content.Headers.ContentLocation).IsNull();
            await Assert.That(response.Headers.GetValues("xRegistry-metaurl").Single())
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/meta");
            await Assert.That(response.Headers.GetValues("xRegistry-versionsurl").Single())
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions");
            await Assert.That(response.Headers.GetValues("xRegistry-versionscount").Single()).IsEqualTo("1");
        }
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(method == "GET" ? "00FF0D0A41" : "");
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET", "false")]
    [Arguments("HEAD", "false")]
    [Arguments("GET", "missing")]
    [Arguments("GET", "\"TRUE\"")]
    public async Task ResourceDocumentRejectsInconsistentDefaultBeforeReturningContent(string method, string marker)
    {
        var source = SourceWithMetadata(BridgeFixture.Model, entity =>
        {
            if (marker == "missing") { entity.Remove("isdefault"); }
            else { entity["isdefault"] = JsonNode.Parse(marker); }
        });
        var later = new ControlledSource("later", "v2", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry/dirs/g/files/shared");
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        if (method == "GET")
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo(marker == "\"TRUE\"" ? "source_invalidpackage" : "source_inconsistentsnapshot");
        }
        await Assert.That(response.Content.Headers.ContentLocation).IsNull();
        await Assert.That(response.Content.Headers.ContentDisposition).IsNull();
        await Assert.That(response.Headers.Contains("xRegistry-xid")).IsFalse();
        await later.AssertOnlySiblingChecksAsync();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task ResourceDocumentRejectsAnIncompleteVersionCollection()
    {
        var source = new ControlledSource("local", "v1", ["shared"]) { Complete = false };
        var later = new ControlledSource("later", "v2", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/shared");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
            .IsEqualTo("source_inconsistentsnapshot");
        await Assert.That(response.Content.Headers.ContentLocation).IsNull();
        await later.AssertOnlySiblingChecksAsync();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task BridgeEncodesColonMapKeysInDocumentResponse()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = async (request, _) =>
        {
            var read = await source.ReadDefault(request);
            if (request.Operation != FederationOperation.Entity ||
                request.Target is not ("/dirs/g/files/shared" or "/dirs/g/files/shared/versions/v1"))
            {
                return read;
            }

            var captured = JsonNode.Parse(read.Metadata.GetRawText())!.AsObject();
            captured["entity"]!["labels"] = new JsonObject { ["org:team"] = "ops", ["a.b"] = "dot" };
            return FederationReadResult.FromMetadata(read.SelectedXid, read.Context,
                RegistryJson.Parse(captured.ToJsonString()).RootElement);
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var document = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(document.Headers.GetValues("xRegistry-labels.org%3Ateam").Single()).IsEqualTo("ops");
        await Assert.That(document.Headers.GetValues("xRegistry-labels.a.b").Single()).IsEqualTo("dot");

        var metadata = RegistryHeaderMetadata.Decode(
            document.Headers.NonValidated.Concat(document.Content.Headers.NonValidated)
                .Select(static header => new KeyValuePair<string, IEnumerable<string?>>(header.Key, header.Value)),
            BridgeFixture.Model.Groups["dirs"].Resources["files"], RegistryHeaderMetadataDirection.Response);
        await Assert.That(metadata.RootElement.GetProperty("labels").GetProperty("org:team").GetString()).IsEqualTo("ops");
        await Assert.That(metadata.RootElement.GetProperty("labels").GetProperty("a.b").GetString()).IsEqualTo("dot");
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF0D0A41");
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET")]
    [Arguments("HEAD")]
    public async Task AggregateDocumentContentTypeRetainsNativeHorizontalTabs(string method)
    {
        const string contentType = "application/octet-stream;\tprofile=\"a\tb\"";
        var source = SourceWithMetadata(BridgeFixture.Model, entity => entity["contenttype"] = contentType);
        var readSource = source.Override!;
        source.Override = async (request, token) =>
        {
            var read = await readSource(request, token);
            return request.Operation == FederationOperation.Document
                ? FederationReadResult.FromDocument(read.SelectedXid, read.Context,
                    new FederationDocument([0, 255, 13, 10, 65], contentType))
                : read;
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry/dirs/g/files/shared/versions/v1");
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var rawContentType = response.Content.Headers.NonValidated
            .Single(field => field.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase));
        await Assert.That(rawContentType.Value.ToString()).IsEqualTo(contentType);
        await Assert.That(DecodeMetadata(response, BridgeFixture.Model).RootElement.GetProperty("contenttype").GetString())
            .IsEqualTo(contentType);
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(method == "GET" ? "00FF0D0A41" : "");
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET")]
    [Arguments("HEAD")]
    public async Task AggregateDocumentEncodesCommasInScalarMetadata(string method)
    {
        var source = SourceWithMetadata(BridgeFixture.Model, entity => entity["name"] = "source,domain");
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry/dirs/g/files/shared/versions/v1");
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(response.Headers.GetValues("xRegistry-name").Single()).IsEqualTo("source%2Cdomain");
        await Assert.That(DecodeMetadata(response, BridgeFixture.Model).RootElement.GetProperty("name").GetString())
            .IsEqualTo("source,domain");
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(method == "GET" ? "00FF0D0A41" : "");
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("/registry/dirs/g/files/shared")]
    [Arguments("/registry/dirs/g/files/shared/versions/v1")]
    public async Task DocumentHeadersUseConditionalMapsBeforeWildcardDefinitions(string path)
    {
        var model = ModelWithAttributes("""
            {"kind":{"type":"string","ifvalues":{"counter":{"siblingattributes":{
              "readings":{"type":"map","item":{"type":"uinteger"}}}}}},"*":{"type":"string"}}
            """);
        var source = SourceWithMetadata(model, entity =>
        {
            entity["kind"] = "counter";
            entity["readings"] = JsonNode.Parse("""{"org:team":184467440737095516160001,"a.b":0}""");
        });
        await using var app = await BridgeFixture.StartAsync([source.Registration()], BridgeFixture.Options with { Model = model });
        using var client = BridgeFixture.Client(app);

        using var document = await client.GetAsync(path);
        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(document.Headers.GetValues("xRegistry-readings.org%3Ateam").Single())
            .IsEqualTo("184467440737095516160001");
        await Assert.That(document.Headers.GetValues("xRegistry-readings.a.b").Single()).IsEqualTo("0");
        var metadata = DecodeMetadata(document, model);
        await Assert.That(metadata.RootElement.GetProperty("readings").GetProperty("org:team").GetRawText())
            .IsEqualTo("184467440737095516160001");
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF0D0A41");

        using var request = new HttpRequestMessage(HttpMethod.Head, path);
        using var head = await client.SendAsync(request);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(head.Headers.GetValues("xRegistry-readings.org%3Ateam").Single())
            .IsEqualTo("184467440737095516160001");
        await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task DocumentHeadersProjectWildcardMapsBeyondTheCodecDefaultFieldCount()
    {
        var model = ModelWithAttributes("""{"*":{"type":"map","item":{"type":"string"}}}""");
        var source = SourceWithMetadata(model, entity =>
        {
            var extension = new JsonObject { ["org:team"] = "ops" };
            for (var index = 0; index < 130; index++) { extension["k" + index] = "v" + index; }
            entity["extension"] = extension;
        });
        await using var app = await BridgeFixture.StartAsync([source.Registration()], BridgeFixture.Options with { Model = model });
        using var client = BridgeFixture.Client(app);
        using var document = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");

        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(document.Headers.GetValues("xRegistry-extension.org%3Ateam").Single()).IsEqualTo("ops");
        await Assert.That(document.Headers.GetValues("xRegistry-extension.k129").Single()).IsEqualTo("v129");
        var extension = DecodeMetadata(document, model).RootElement.GetProperty("extension");
        await Assert.That(extension.EnumerateObject().Count()).IsEqualTo(131);
        await Assert.That(extension.GetProperty("org:team").GetString()).IsEqualTo("ops");
        await Assert.That(Convert.ToHexString(await document.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF0D0A41");
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("declared")]
    [Arguments("conditional")]
    [Arguments("wildcard")]
    public async Task UnrepresentableScalarItemMapsRejectDocumentResponsesWithoutPartialHeaders(string definition)
    {
        var attributes = definition switch
        {
            "declared" => """{"extra":{"type":"map","item":{"type":"any"}}}""",
            "conditional" => """
                {"kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{
                  "extra":{"type":"map","item":{"type":"any"}}}}}}}
                """,
            "wildcard" => """{"*":{"type":"map","item":{"type":"any"}}}""",
            _ => throw new ArgumentOutOfRangeException(nameof(definition))
        };
        var model = ModelWithAttributes(attributes);
        var source = SourceWithMetadata(model, entity =>
        {
            if (definition == "conditional") { entity["kind"] = "on"; }
            entity["extra"] = JsonNode.Parse("""{"good":"value","nested":{"x":1}}""");
        });
        await using var app = await BridgeFixture.StartAsync([source.Registration()], BridgeFixture.Options with { Model = model });
        using var client = BridgeFixture.Client(app);
        using var document = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");

        await Assert.That(document.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That((await BridgeFixture.Json(document)).GetProperty("code").GetString()).IsEqualTo("header_representation");
        await Assert.That(document.Headers.Contains("xRegistry-extra.good")).IsFalse();
        await Assert.That(document.Headers.Contains("X-Bridge-Sources")).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task DocumentHeadersEnforceTheExactCombinedByteBudget()
    {
        var model = ModelWithAttributes("""{"extra":{"type":"map","item":{"type":"string"}}}""");
        var source = SourceWithMetadata(model, entity =>
            entity["extra"] = new JsonObject { ["value"] = new string('a', 1100) });
        var options = BridgeFixture.Options with { Model = model, MaxHeaderBytes = 4096 };
        int exactBytes;
        await using (var probe = await BridgeFixture.StartAsync([source.Registration()], options))
        {
            using var client = BridgeFixture.Client(probe);
            using var response = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            exactBytes = response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
                .Where(static header => !header.Key.Equals("Date", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Server", StringComparison.OrdinalIgnoreCase) &&
                    !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Sum(static header => header.Key.Length + header.Value.ToString().Length + 4);
        }
        await Assert.That(exactBytes).IsGreaterThan(1024);
        await using (var atLimit = await BridgeFixture.StartAsync([source.Registration()], options with { MaxHeaderBytes = exactBytes }))
        {
            using var client = BridgeFixture.Client(atLimit);
            using var response = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Headers.GetValues("xRegistry-extra.value").Single()).IsEqualTo(new string('a', 1100));
        }
        await using (var belowLimit = await BridgeFixture.StartAsync([source.Registration()], options with { MaxHeaderBytes = exactBytes - 1 }))
        {
            using var client = BridgeFixture.Client(belowLimit);
            using var response = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("too_large");
            await Assert.That(response.Headers.Contains("xRegistry-extra.value")).IsFalse();
        }
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task AnIndividuallyOversizedDocumentHeaderReportsTheByteLimit()
    {
        var model = ModelWithAttributes("""{"extra":{"type":"map","item":{"type":"string"}}}""");
        var source = SourceWithMetadata(model, entity =>
            entity["extra"] = new JsonObject { ["value"] = new string('a', 1025) });
        await using var app = await BridgeFixture.StartAsync([source.Registration()],
            BridgeFixture.Options with { Model = model, MaxHeaderBytes = 1024 });
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(response.Headers.Contains("xRegistry-extra.value")).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task DocumentHeaderProjectionUsesTheSameCumulativeReadWorkBudget()
    {
        var model = ModelWithAttributes("""
            {"kind":{"type":"string","ifvalues":{"on":{"siblingattributes":{
              "extra":{"type":"map","item":{"type":"string"}}}}}},"*":{"type":"string"}}
            """);
        var source = SourceWithMetadata(model, entity =>
        {
            entity["kind"] = "on";
            entity["extra"] = new JsonObject { ["first"] = new string('a', 100), ["second"] = "value" };
        });
        FederationReadBudget? currentBudget = null;
        long workAtDocument = -1;
        var readSource = source.Override!;
        source.Override = async (request, token) =>
        {
            var read = await readSource(request, token);
            if (request.Operation == FederationOperation.Document) { workAtDocument = currentBudget!.Work; }
            return read;
        };
        var inner = source.Registration();
        var registration = new FederationSourceRegistration(inner.Name, inner.Representation, (budget, token) =>
        {
            currentBudget = budget;
            return inner.Open(budget, token);
        });

        async Task<(HttpStatusCode Status, long BeforeProjection, long Total, string? Code, bool HasHeader)> Read(long maximumWork)
        {
            currentBudget = null;
            workAtDocument = -1;
            await using var app = await BridgeFixture.StartAsync([registration], BridgeFixture.Options with
            {
                Model = model,
                ReadLimits = new FederationReadLimits(maxWork: maximumWork)
            });
            using var client = BridgeFixture.Client(app);
            using var response = await client.GetAsync("/registry/dirs/g/files/shared/versions/v1");
            var code = response.IsSuccessStatusCode ? null : (await BridgeFixture.Json(response)).GetProperty("code").GetString();
            return (response.StatusCode, workAtDocument, currentBudget?.Work ?? -1, code,
                response.Headers.Contains("xRegistry-extra.first"));
        }

        var baseline = await Read(200_000);
        await Assert.That(baseline.Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(baseline.BeforeProjection).IsGreaterThan(0L);
        await Assert.That(baseline.Total).IsGreaterThan(baseline.BeforeProjection);
        await Assert.That(baseline.HasHeader).IsTrue();

        var exact = await Read(baseline.Total);
        await Assert.That(exact.Status).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(exact.BeforeProjection).IsEqualTo(baseline.BeforeProjection);
        await Assert.That(exact.Total).IsEqualTo(baseline.Total);
        await Assert.That(exact.HasHeader).IsTrue();

        var below = await Read(baseline.Total - 1);
        await Assert.That(below.Status).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(below.BeforeProjection).IsEqualTo(baseline.BeforeProjection);
        await Assert.That(below.HasHeader).IsFalse();

        var exhausted = await Read(baseline.BeforeProjection);
        await Assert.That(exhausted.Status).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(exhausted.BeforeProjection).IsEqualTo(baseline.BeforeProjection);
        await Assert.That(exhausted.Code).IsEqualTo("source_limitexceeded");
        await Assert.That(exhausted.HasHeader).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task OpaqueDomainValuesArePreservedWhileOnlyModeledNavigationIsRebased()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/registry/dirs/g/files/shared$details");
        request.Headers.Host = "untrusted.example";
        using var response = await client.SendAsync(request);
        var value = await BridgeFixture.Json(response);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files/shared$details");
        await Assert.That(value.GetProperty("metaurl").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/meta");
        await Assert.That(value.GetProperty("versionsurl").GetString()).IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions");
        await Assert.That(value.GetProperty("domain").GetProperty("self").GetString()).IsEqualTo("https://local.example/opaque");
        await Assert.That(value.GetProperty("domain").GetProperty("uri").GetString()).IsEqualTo("https://domain.example/document");
        await Assert.That(value.TryGetProperty("source", out _)).IsFalse();
        await Assert.That(response.Headers.GetValues("X-Bridge-Sources").Single()).IsEqualTo("local");
    }

    [Test]
    public async Task ProducerViewReadsOnlySelectedResourceAndGroupWithoutOpeningOtherSources()
    {
        var producer = new ControlledSource("producer", "v1", ["shared"]) { Producer = true };
        var forbidden = new ControlledSource("catalog", "v2", ["other"]);
        await using var app = await BridgeFixture.StartAsync([producer.Registration(), forbidden.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/shared$details");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(producer.Reads.Select(static read => read.Operation + ":" + read.Target).ToArray())
            .IsEquivalentTo(["Entity:/dirs/g/files/shared", "Entity:/dirs/g"], StringComparer.Ordinal);
        await Assert.That(forbidden.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task NativeProducerProjectsItsCapturedDefaultUsingOnlyItsResourceAndGroup()
    {
        var producer = new ControlledSource("producer", "v1", ["shared"]) { Producer = true };
        producer.Override = (request, _) =>
        {
            var owner = "/dirs/g/files/shared";
            if (request.Operation != FederationOperation.Entity || request.Target != owner)
            {
                return producer.ReadDefault(request);
            }
            var resource = new JsonObject
            {
                ["fileid"] = "shared",
                ["xid"] = owner,
                ["self"] = "#/entity",
                ["metaurl"] = "#/entity/meta",
                ["meta"] = producer.Entity(owner + "/meta"),
                ["versionsurl"] = "#/entity/versions",
                ["versionscount"] = 1,
                ["versions"] = new JsonObject { ["v1"] = producer.Entity(owner + "/versions/v1") }
            };
            return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, producer.Context,
                RegistryJson.Parse(new JsonObject { ["entity"] = resource }.ToJsonString()).RootElement));
        };
        var registration = new FederationSourceRegistration("producer", FederationRepresentation.DocumentView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(producer, static () => ValueTask.CompletedTask)));
        await using var app = await BridgeFixture.StartAsync([registration]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files/shared$details");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(producer.Reads.Select(static read => read.Operation + ":" + read.Target).ToArray())
            .IsEquivalentTo(["Entity:/dirs/g/files/shared", "Entity:/dirs/g"], StringComparer.Ordinal);
    }

    [Test]
    public async Task IncompleteCollectionsAndIncompatibleModelsNeverProducePartialSuccess()
    {
        var source = new ControlledSource("local", "v1", ["shared"]) { Complete = false };
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("source_inconsistentsnapshot");
        source.Complete = true;
        source.Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{"other":{"singular":"other"}}}"""));
        using var mismatch = await client.GetAsync("/registry/dirs/g/files/shared$details");
        await Assert.That(mismatch.StatusCode).IsEqualTo(HttpStatusCode.NotImplemented);
        await Assert.That((await BridgeFixture.Json(mismatch)).GetProperty("code").GetString()).IsEqualTo("source_unsupportedoperation");
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task UnknownTypesAndAggregateWritesNeverOpenSources()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var unknown = await client.GetAsync("/registry/unknown/id");
        using var write = await client.PutAsync("/registry/dirs/g/files/shared", new ByteArrayContent([1]));
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(write.StatusCode).IsEqualTo(HttpStatusCode.MethodNotAllowed);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task AggregateIgnoresUnknownAndDisabledFlagsWithoutChangingReadOrSourceRequests()
    {
        var source = new ControlledSource("local", "v1", ["a", "b"]);
        var calls = new List<FederationReadRequest>();
        source.Override = (request, _) =>
        {
            lock (calls) { calls.Add(request); }
            return source.ReadDefault(request);
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()]);
        using var client = BridgeFixture.Client(app);
        using var baseline = await client.GetAsync("/registry/dirs/g/files$doc?sort=fileid%3Ddesc");
        await Assert.That(baseline.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var expectedBody = await baseline.Content.ReadAsByteArrayAsync();
        var expectedCalls = calls.Select(request => (request.Operation, request.Target, request.Selector, request.Representation)).ToArray();

        using var response = await client.GetAsync("/registry/dirs/g/files$doc?native=oci&epoch=bad&sort=fileid%3Ddesc&limit=0&future=%41%2B&limit=invalid&future=second");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(expectedBody));
        await Assert.That(string.Join(",", (await BridgeFixture.Json(response)).EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("b,a");
        await Assert.That(expectedCalls.Length > 0).IsTrue();
        await Assert.That(calls.Skip(expectedCalls.Length)
            .Select(request => (request.Operation, request.Target, request.Selector, request.Representation))
            .SequenceEqual(expectedCalls)).IsTrue();
        await Assert.That(source.Opens).IsEqualTo(2);
        await Assert.That(source.Closes).IsEqualTo(2);
    }

    [Test]
    public async Task IgnoredParametersStillObeyAggregateQueryBudgets()
    {
        var source = new ControlledSource("local", "v1", ["a"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()],
            BridgeFixture.Options with { MaxQueryCharacters = 512 });
        using var client = BridgeFixture.Client(app);
        using var tooLong = await client.GetAsync("/registry?" + new string('x', 513));
        await Assert.That(tooLong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(tooLong)).GetProperty("code").GetString()).IsEqualTo("bad_flag");
        using var tooMany = await client.GetAsync("/registry?" + string.Join("&", Enumerable.Repeat("x=1", 65)));
        await Assert.That(tooMany.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That((await BridgeFixture.Json(tooMany)).GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task CallerSourcePolicyRunsBeforeAcquisitionAndCachesAreRequestScoped()
    {
        var denied = new ControlledSource("denied", "v1", ["shared"]);
        var eligible = new ControlledSource("allowed", "v2", ["shared"]);
        var options = BridgeFixture.Options with { AuthorizeSource = static (_, name, _) => ValueTask.FromResult(name == "allowed") };
        await using var app = await BridgeFixture.StartAsync([denied.Registration(), eligible.Registration()], options);
        using var client = BridgeFixture.Client(app);
        for (var index = 0; index < 2; index++)
        {
            using var response = await client.GetAsync("/registry/dirs/g/files/shared$details");
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("versionid").GetString()).IsEqualTo("v2");
        }
        await Assert.That(denied.Opens).IsEqualTo(0);
        await Assert.That(eligible.Opens).IsEqualTo(2);
        await Assert.That(eligible.Closes).IsEqualTo(2);
    }

    [Test]
    public async Task EmptyDocumentsAndAuthorizedExternalDescriptorsAreDistinct()
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        var external = false;
        const string externalUrl = "https://documents.example/item.bin";
        source.Override = async (request, _) =>
        {
            if (request.Operation != FederationOperation.Document)
            {
                return await ReadWithDocumentUrl(source, request, external ? externalUrl : null);
            }
            return external
                ? ExternalDocument(source, externalUrl)
                : FederationReadResult.FromDocument("/dirs/g/files/shared/versions/v1", source.Context,
                    new FederationDocument([], "application/octet-stream"));
        };
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var empty = await client.GetAsync("/registry/dirs/g/files/shared");
        await Assert.That(empty.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await empty.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        external = true;
        using var location = await client.GetAsync("/registry/dirs/g/files/shared");
        await Assert.That(location.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(location.Headers.Location!.OriginalString).IsEqualTo(externalUrl);
        await Assert.That(RegistryHeaderEncoding.Decode(location.Headers.GetValues("xRegistry-fileurl").Single()))
            .IsEqualTo(externalUrl);
        await Assert.That((await location.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", false)]
    [Arguments("HEAD", false)]
    [Arguments("GET", true)]
    [Arguments("HEAD", true)]
    public async Task AuthorizedRedirectPreservesExactSelectedVersionUrl(string method, bool exactVersion)
    {
        const string url = "https://documents.example/item?sig=%41+%2B";
        var source = ExternalSource(url, url);
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method),
            "/registry/dirs/g/files/shared" + (exactVersion ? "/versions/v1" : ""));
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(response.Headers.Location!.OriginalString).IsEqualTo(url);
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-fileurl").Single()))
            .IsEqualTo(url);
        await Assert.That(response.Content.Headers.ContentDisposition!.DispositionType).IsEqualTo("attachment");
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("shared");
        if (exactVersion)
        {
            await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1");
        }
        else { await Assert.That(response.Content.Headers.ContentLocation).IsNull(); }
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET", false, false)]
    [Arguments("HEAD", false, false)]
    [Arguments("GET", true, false)]
    [Arguments("HEAD", true, false)]
    [Arguments("GET", false, true)]
    [Arguments("HEAD", false, true)]
    [Arguments("GET", true, true)]
    [Arguments("HEAD", true, true)]
    public async Task CapturedBytesWithAnAuthorizedVersionUrlRedirectWithoutReturningTheBytes(
        string method, bool exactVersion, bool producerOwned)
    {
        const string url = "https://documents.example/item?sig=%41+%2B";
        var source = new ControlledSource("local", "v1", ["shared"]) { Producer = producerOwned };
        source.Override = async (request, _) => await ReadWithDocumentUrl(source, request, url);
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method),
            "/registry/dirs/g/files/shared" + (exactVersion ? "/versions/v1" : ""));
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
        await Assert.That(response.Headers.Location!.OriginalString).IsEqualTo(url);
        await Assert.That(RegistryHeaderEncoding.Decode(response.Headers.GetValues("xRegistry-fileurl").Single()))
            .IsEqualTo(url);
        await Assert.That(response.Content.Headers.ContentDisposition!.FileName!.Trim('"')).IsEqualTo("shared");
        if (exactVersion)
        {
            await Assert.That(response.Content.Headers.ContentLocation!.AbsoluteUri)
                .IsEqualTo("https://bridge.example/registry/dirs/g/files/shared/versions/v1");
        }
        else { await Assert.That(response.Content.Headers.ContentLocation).IsNull(); }
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsTrue();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET", false)]
    [Arguments("HEAD", false)]
    [Arguments("GET", true)]
    [Arguments("HEAD", true)]
    public async Task CapturedBytesDoNotBypassTheVersionUrlOriginPolicy(string method, bool exactVersion)
    {
        const string url = "https://documents.example/item";
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = async (request, _) => await ReadWithDocumentUrl(source, request, url);
        var later = new ControlledSource("later", "v2", ["shared"]);
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://other.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method),
            "/registry/dirs/g/files/shared" + (exactVersion ? "/versions/v1" : ""));
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        if (method == "GET")
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo("external_document_denied");
        }
        await Assert.That(response.Headers.Location).IsNull();
        await Assert.That(response.Content.Headers.ContentDisposition).IsNull();
        await Assert.That(response.Headers.Contains("xRegistry-fileurl")).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsTrue();
        await later.AssertOnlySiblingChecksAsync();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET", false)]
    [Arguments("HEAD", false)]
    [Arguments("GET", true)]
    [Arguments("HEAD", true)]
    public async Task CapturedBytesWithAVersionUrlStillRequireMatchingContentType(string method, bool exactVersion)
    {
        const string url = "https://documents.example/item";
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = async (request, _) =>
        {
            var read = await ReadWithDocumentUrl(source, request, url);
            return request.Operation == FederationOperation.Document
                ? FederationReadResult.FromDocument(read.SelectedXid, source.Context,
                    new FederationDocument([65], "text/plain"))
                : read;
        };
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method),
            "/registry/dirs/g/files/shared" + (exactVersion ? "/versions/v1" : ""));
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        if (method == "GET")
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo("inconsistent_document");
        }
        await Assert.That(response.Headers.Location).IsNull();
        await Assert.That(response.Headers.Contains("xRegistry-fileurl")).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET", false, "missing")]
    [Arguments("HEAD", false, "missing")]
    [Arguments("GET", true, "missing")]
    [Arguments("HEAD", true, "missing")]
    [Arguments("GET", false, "different")]
    [Arguments("HEAD", false, "different")]
    [Arguments("GET", true, "different")]
    [Arguments("HEAD", true, "different")]
    public async Task AuthorizedRedirectRejectsMissingOrDifferentVersionUrl(
        string method, bool exactVersion, string discrepancy)
    {
        const string url = "https://documents.example/item?sig=%41+%2B";
        var source = ExternalSource(discrepancy == "missing" ? null : "https://documents.example/item?sig=A+%2B", url);
        var later = new ControlledSource("later", "v2", ["shared"]);
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration(), later.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method),
            "/registry/dirs/g/files/shared" + (exactVersion ? "/versions/v1" : ""));
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        if (method == "GET")
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo("inconsistent_document");
        }
        await Assert.That(response.Headers.Location).IsNull();
        await Assert.That(response.Headers.Contains("xRegistry-fileurl")).IsFalse();
        await later.AssertOnlySiblingChecksAsync();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    [Arguments("GET")]
    [Arguments("HEAD")]
    public async Task ExternalRedirectRejectsAnUnencodedSpaceBeforeUriNormalization(string method)
    {
        var source = ExternalSource("https://documents.example/my%20file", "https://documents.example/my file");
        var options = BridgeFixture.Options with { ExternalDocumentOrigins = [new Uri("https://documents.example/")] };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registry/dirs/g/files/shared/versions/v1");
        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(response.Headers.Location).IsNull();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task FrozenFileCompositionReturnsExactBytesThroughTheSamePublicSourceInterface()
    {
        var repository = BridgeFixture.Repository;
        var directory = Path.Combine(repository, "tests", "Conformance", "Sources", "workingdrafts", "bindings", "samples", "mapping");
        var endpoint = new Uri(directory + Path.DirectorySeparatorChar);
        await using var bootstrap = await FileRegistrySource.OpenAsync(endpoint, FileRegistryLayout.DocumentTree, authorizedRoot: endpoint);
        var model = bootstrap.Model;
        var empty = new ControlledSource("empty", "v1", []) { Model = model };
        empty.Override = (request, _) => request.Operation == FederationOperation.Collection && request.Target == "/documents"
            ? ValueTask.FromResult(FederationReadResult.FromMetadata("/documents", empty.Context,
                RegistryJson.Parse("""{"kind":"collection","xid":"/documents","complete":true,"entities":{}}""").RootElement))
            : empty.ReadDefault(request);
        var file = new FederationSourceRegistration("frozen", FederationRepresentation.DocumentView, async (budget, token) =>
        {
            var opened = await FileRegistrySource.OpenAsync(endpoint, FileRegistryLayout.DocumentTree,
                authorizedRoot: endpoint, budget: budget, cancellationToken: token);
            return new FederationSourceLease(opened, opened.DisposeAsync);
        });
        await using var app = await BridgeFixture.StartAsync([empty.Registration(), file], BridgeFixture.Options with { Model = model });
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/documents/main/assets/item");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync())).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
        await Assert.That(response.Headers.GetValues("X-Bridge-Sources").Single()).IsEqualTo("empty,frozen");
        await Assert.That(response.Headers.GetValues("X-Bridge-Binding").Single()).IsEqualTo("file");
        await Assert.That(response.Headers.GetValues("X-Bridge-Root-Sha256").Single())
            .IsEqualTo("7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf");
    }

    private static RegistryModel ModelWithAttributes(string attributes)
    {
        var node = JsonNode.Parse(BridgeFixture.ModelText)!;
        var target = node["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!.AsObject();
        foreach (var attribute in JsonNode.Parse(attributes)!.AsObject())
        {
            target[attribute.Key] = attribute.Value?.DeepClone();
        }
        return RegistryModel.Compile(RegistryJson.Parse(node.ToJsonString()));
    }

    private static ControlledSource SourceWithMetadata(RegistryModel model, Action<JsonObject> populate)
    {
        var source = new ControlledSource("local", "v1", ["shared"]) { Model = model };
        source.Override = async (request, _) =>
        {
            var read = await source.ReadDefault(request);
            if (request.Operation != FederationOperation.Entity ||
                request.Target is not ("/dirs/g/files/shared" or "/dirs/g/files/shared/versions/v1"))
            {
                return read;
            }

            var captured = JsonNode.Parse(read.Metadata.GetRawText())!.AsObject();
            populate(captured["entity"]!.AsObject());
            return FederationReadResult.FromMetadata(read.SelectedXid, read.Context,
                RegistryJson.Parse(captured.ToJsonString()).RootElement);
        };
        return source;
    }

    private static ControlledSource ExternalSource(string? recordedUrl, string descriptorUrl)
    {
        var source = new ControlledSource("local", "v1", ["shared"]);
        source.Override = async (request, _) => request.Operation == FederationOperation.Document
            ? ExternalDocument(source, descriptorUrl)
            : await ReadWithDocumentUrl(source, request, recordedUrl);
        return source;
    }

    private static FederationReadResult ExternalDocument(ControlledSource source, string url) =>
        FederationReadResult.FromExternalDocument("/dirs/g/files/shared/versions/v1", source.Context,
            RegistryJson.Parse(new JsonObject { ["kind"] = "external", ["uri"] = url }.ToJsonString()).RootElement);

    private static async ValueTask<FederationReadResult> ReadWithDocumentUrl(
        ControlledSource source, FederationReadRequest request, string? url)
    {
        var read = await source.ReadDefault(request);
        var entity = request.Operation == FederationOperation.Entity &&
            request.Target is ("/dirs/g/files/shared" or "/dirs/g/files/shared/versions/v1");
        var collection = request.Operation == FederationOperation.Collection &&
            request.Target == "/dirs/g/files/shared/versions";
        if (url is null || !entity && !collection) { return read; }
        var captured = JsonNode.Parse(read.Metadata.GetRawText())!.AsObject();
        if (entity) { captured["entity"]!["fileurl"] = url; }
        else
        {
            foreach (var member in captured["entities"]!.AsObject())
            {
                member.Value!["fileurl"] = url;
            }
        }
        return FederationReadResult.FromMetadata(read.SelectedXid, read.Context,
            RegistryJson.Parse(captured.ToJsonString()).RootElement);
    }

    private static RegistryJson DecodeMetadata(HttpResponseMessage response, RegistryModel model) =>
        RegistryHeaderMetadata.Decode(
            response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
                .Select(static header => new KeyValuePair<string, IEnumerable<string?>>(header.Key, header.Value)),
            model.Groups["dirs"].Resources["files"], RegistryHeaderMetadataDirection.Response,
            new() { MaxHeaderBytes = 16 * 1024, MaxHeaderCount = 16 * 1024 });
}

internal static class BridgeFixture
{
    internal const string ModelText = """
        {"attributes":{"site":{"type":"url"}},"groups":{"dirs":{"singular":"dir","resources":{
        "files":{"singular":"file","attributes":{"domain":{"type":"any"}}},
        "notes":{"singular":"note","hasdocument":false,"attributes":{"message":{"type":"string"}}}}}}}
        """;
    internal static RegistryModel Model { get; } = RegistryModel.Compile(RegistryJson.Parse(ModelText));
    internal static string Repository
    {
        get
        {
            if (Environment.GetEnvironmentVariable("XREGISTRY_BRIDGE_TEST_ROOT") is { } repository)
            {
                if (!Path.IsPathFullyQualified(repository) || !File.Exists(Path.Combine(repository, "XRegistry.slnx")) ||
                    !Directory.Exists(Path.Combine(repository, "tests", "Conformance", "Sources")))
                {
                    throw new InvalidOperationException("XREGISTRY_BRIDGE_TEST_ROOT must identify the xRegistry checkout.");
                }
                return repository;
            }
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            {
                if (Directory.Exists(Path.Combine(folder.FullName, "tests", "Conformance", "Sources"))) { return folder.FullName; }
            }
            throw new InvalidOperationException("Set XREGISTRY_BRIDGE_TEST_ROOT or use repository-contained artifacts.");
        }
    }

    internal static BridgeHostOptions Options => new()
    {
        Model = Model,
        PublicRoot = new Uri("https://bridge.example/registry"),
        RegistryId = "bridge",
        AuthorizeSource = static (_, _, _) => ValueTask.FromResult(true),
        AuthorizeMount = static (_, _, _, _) => ValueTask.FromResult(true)
    };

    internal static async Task<WebApplication> StartAsync(
        IReadOnlyList<FederationSourceRegistration> sources, BridgeHostOptions? options = null,
        IReadOnlyList<BridgeWriteMount>? mounts = null, Action<WebApplication>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "controlled"), new Claim(ClaimTypes.Role, "admin")], "test"));
            return next(context);
        });
        configure?.Invoke(app);
        BridgeApplication.Map(app, options ?? Options, sources, mounts ?? []);
        try { await app.StartAsync(); return app; }
        catch { await app.DisposeAsync(); throw; }
    }

    internal static HttpClient Client(WebApplication app) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false
    })
    { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(10) };

    internal static async Task<JsonElement> Json(HttpResponseMessage response) =>
        RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;

    internal static JsonObject Common(string xid, string idName, string id, string origin) => new()
    {
        ["xid"] = xid,
        [idName] = id,
        ["self"] = origin + (xid == "/" ? "" : xid),
        ["epoch"] = 1,
        ["createdat"] = "2026-09-04T00:00:00Z",
        ["modifiedat"] = "2026-09-04T00:00:00Z"
    };
}

internal sealed class ControlledSource : IFederationReadSource
{
    private readonly string version;
    private readonly string[] resources;
    internal readonly List<(FederationOperation Operation, string Target)> Reads = [];
    internal int Opens;
    internal int Closes;

    internal async Task AssertOnlySiblingChecksAsync(bool expected = true)
    {
        if (!expected)
        {
            await Assert.That(Opens).IsEqualTo(0);
            await Assert.That(Reads).IsEmpty();
            return;
        }
        await Assert.That(Opens).IsGreaterThan(0);
        await Assert.That(Closes).IsEqualTo(Opens);
        await Assert.That(Reads.Any(read => read.Target == "/dirs")).IsTrue();
        await Assert.That(Reads.All(read => read.Operation == FederationOperation.Collection &&
            read.Target is "/dirs" or "/dirs/g/files")).IsTrue();
    }
    internal string Name { get; }
    internal bool Complete { get; set; } = true;
    internal bool Producer { get; set; }
    internal Func<FederationReadRequest, CancellationToken, ValueTask<FederationReadResult>>? Override { get; set; }

    internal ControlledSource(string name, string version, string[] resources)
    {
        Name = name;
        this.version = version;
        this.resources = resources;
        Context = new NativeRegistryContext("http", $"https://{name}.example/root");
    }

    public NativeRegistryContext Context { get; }
    public RegistryModel Model { get; set; } = BridgeFixture.Model;
    public JsonElement Capabilities => RegistryJson.Parse(Producer
        ? """{"federation":{"resolution":"producer"}}""" : "{}").RootElement;

    internal FederationSourceRegistration Registration() => new(Name, FederationRepresentation.ApiView, (_, _) =>
    {
        Interlocked.Increment(ref Opens);
        return ValueTask.FromResult(new FederationSourceLease(this, () =>
        {
            Interlocked.Increment(ref Closes);
            return ValueTask.CompletedTask;
        }));
    });

    public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Reads) { Reads.Add((request.Operation, request.Target)); }
        if (Override is not null) { return Override(request, cancellationToken); }
        return ReadDefault(request);
    }

    internal ValueTask<FederationReadResult> ReadDefault(FederationReadRequest request)
    {
        var parts = request.Target.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (request.Operation == FederationOperation.Document && parts.Length >= 4 && resources.Contains(parts[3], StringComparer.Ordinal))
        {
            if (parts.Length == 6 && parts[5] != version) { throw Missing(); }
            return ValueTask.FromResult(FederationReadResult.FromDocument(
                $"/dirs/g/files/{parts[3]}/versions/{version}", Context,
                new FederationDocument([0, 255, 13, 10, 65], "application/octet-stream")));
        }
        if (request.Operation == FederationOperation.Collection)
        {
            var entries = new JsonObject();
            if (request.Target == "/dirs") { entries["g"] = Entity("/dirs/g"); }
            else if (request.Target == "/dirs/g/files")
            {
                foreach (var id in resources) { entries[id] = Entity("/dirs/g/files/" + id); }
            }
            else if (request.Target == "/dirs/g/notes") { }
            else if (parts.Length == 5 && resources.Contains(parts[3], StringComparer.Ordinal))
            {
                entries[version] = Entity(request.Target + "/" + version);
            }
            else { throw Missing(); }
            return ValueTask.FromResult(Metadata(request.Target, new JsonObject
            {
                ["kind"] = "collection",
                ["xid"] = request.Target,
                ["complete"] = Complete,
                ["entities"] = entries
            }));
        }
        return ValueTask.FromResult(Metadata(request.Target, new JsonObject { ["entity"] = Entity(request.Target) }));
    }

    internal JsonObject Entity(string xid)
    {
        var parts = xid.Split('/', StringSplitOptions.RemoveEmptyEntries);
        JsonObject value;
        if (xid == "/")
        {
            value = BridgeFixture.Common("/", "registryid", Name, Context.Source);
            value["specversion"] = "1.0-rc4";
            value["site"] = $"https://{Name}.example/domain";
            value["modelsource"] = JsonNode.Parse(BridgeFixture.ModelText);
            value["capabilities"] = JsonNode.Parse(Capabilities.GetRawText());
            value["dirsurl"] = Context.Source + "/dirs";
            value["dirscount"] = 1;
            return value;
        }
        if (xid == "/dirs/g")
        {
            value = BridgeFixture.Common(xid, "dirid", "g", Context.Source);
            value["filesurl"] = Context.Source + xid + "/files";
            value["filescount"] = resources.Length;
            value["notesurl"] = Context.Source + xid + "/notes";
            value["notescount"] = 0;
            return value;
        }
        if (parts.Length < 4 || parts[0] != "dirs" || parts[1] != "g" || parts[2] != "files" ||
            !resources.Contains(parts[3], StringComparer.Ordinal)) { throw Missing(); }
        var owner = "/dirs/g/files/" + parts[3];
        if (parts.Length == 5 && parts[4] == "meta")
        {
            value = BridgeFixture.Common(xid, "fileid", parts[3], Context.Source);
            value["defaultversionid"] = version;
            value["defaultversionurl"] = Context.Source + owner + "/versions/" + version;
            value["defaultversionsticky"] = false;
            value["readonly"] = false;
            return value;
        }
        if (parts.Length == 6 && parts[5] != version) { throw Missing(); }
        value = BridgeFixture.Common(xid, "versionid", version, Context.Source);
        value["fileid"] = parts[3];
        value["ancestorid"] = version;
        value["isdefault"] = true;
        value["contenttype"] = "application/octet-stream";
        value["domain"] = new JsonObject { ["self"] = $"https://{Name}.example/opaque", ["uri"] = "https://domain.example/document" };
        if (parts.Length == 4)
        {
            value["metaurl"] = Context.Source + owner + "/meta";
            value["versionsurl"] = Context.Source + owner + "/versions";
            value["versionscount"] = 1;
        }
        return value;
    }

    private FederationReadResult Metadata(string xid, JsonObject value) =>
        FederationReadResult.FromMetadata(xid, Context, RegistryJson.Parse(value.ToJsonString()).RootElement);

    private static FederationException Missing() => new(FederationErrorCode.NotFound, "Controlled source has no exact entity.");
}
