// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Http;
using XRegistry.Samples.Bridge;

namespace XRegistry.Bridge.Tests;

public class BridgeWriteTests
{
    [Test]
    public async Task OneMountPreservesRawQueryMetadataHeadersBodyStatusAndIsolatesCredentials()
    {
        var hits = 0;
        var credentials = 0;
        string? seenTarget = null, seenHost = null, seenAuthorization = null, seenLabel = null, seenColonLabel = null;
        byte[]? seenBody = null;
        var sawCookie = false;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            seenTarget = http.Features.Get<IHttpRequestFeature>()!.RawTarget;
            seenHost = http.Request.Host.Value;
            seenAuthorization = http.Request.Headers.Authorization.ToString();
            seenLabel = http.Request.Headers["xRegistry-labels.note"].ToString();
            seenColonLabel = http.Request.Headers["xRegistry-labels.org%3Ateam"].ToString();
            sawCookie = http.Request.Headers.ContainsKey("Cookie") || http.Request.Headers.ContainsKey("X-Forwarded-Host");
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body);
            seenBody = body.ToArray();
            http.Response.StatusCode = 201;
            http.Response.ContentType = "application/octet-stream";
            http.Response.Headers["xRegistry-versionid"] = "new-v";
            http.Response.Headers["xRegistry-fileid"] = "item";
            http.Response.Headers["xRegistry-labels.org%3Ateam"] = "upstream";
            http.Response.Headers.Location = "/authoritative/dirs/g/files/item/versions/new-v";
            http.Response.Headers.ContentLocation = "/authoritative/dirs/g/files/item/versions/new-v";
            http.Response.Headers.Link = "</authoritative>;rel=xregistry-root";
            await http.Response.Body.WriteAsync(new byte[] { 0, 255, 66 });
        });
        var upstreamRoot = new Uri(new Uri(upstream.Urls.Single()), "/authoritative");
        var mount = new BridgeWriteMount
        {
            Name = "one",
            UpstreamRoot = upstreamRoot,
            Model = BridgeFixture.Model,
            AllowLoopbackHttp = true,
            AuthorizationProvider = (uri, _) =>
            {
                Interlocked.Increment(ref credentials);
                if (uri.Host != "127.0.0.1") { throw new InvalidOperationException("Credential destination escaped."); }
                return ValueTask.FromResult<AuthenticationHeaderValue?>(new("Bearer", "fixture-upstream-only"));
            }
        };
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(client.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/registries/one/dirs/g/files/item?epoch=7&ignore=%41+%2B&ignore=",
                new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        request.Headers.Authorization = new("Bearer", "fixture-caller-not-forwarded");
        request.Headers.Host = "spoofed-front.example";
        request.Headers.Add("Cookie", "caller=never-forward");
        request.Headers.Add("X-Forwarded-Host", "spoofed-forwarded.example");
        request.Headers.Add("xRegistry-labels.note", "a%20b");
        request.Headers.Add("xRegistry-labels.org%3Ateam", "ops");
        request.Content = new ByteArrayContent([0, 255, 13, 10, 65]);
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync())).IsEqualTo("00FF42");
        await Assert.That(response.Headers.GetValues("xRegistry-versionid").Single()).IsEqualTo("new-v");
        await Assert.That(response.Headers.GetValues("xRegistry-labels.org%3Ateam").Single()).IsEqualTo("upstream");
        await Assert.That(response.Headers.Location!.OriginalString)
            .IsEqualTo(upstreamRoot.GetLeftPart(UriPartial.Authority) + "/authoritative/dirs/g/files/item/versions/new-v");
        await Assert.That(seenTarget).IsEqualTo("/authoritative/dirs/g/files/item?epoch=7&ignore=%41+%2B&ignore=");
        await Assert.That(seenHost).IsEqualTo(upstreamRoot.Authority);
        await Assert.That(seenAuthorization).IsEqualTo("Bearer fixture-upstream-only");
        await Assert.That(seenLabel).IsEqualTo("a%20b");
        await Assert.That(seenColonLabel).IsEqualTo("ops");
        await Assert.That(Convert.ToHexString(seenBody!)).IsEqualTo("00FF0D0A41");
        await Assert.That(sawCookie).IsFalse();
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task MountPreservesGroupedScalarHeadersInBothDirections()
    {
        string? submitted = null;
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            submitted = http.Request.Headers["xRegistry-name"].ToString();
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.Headers["xRegistry-name"] = "post\" group,\t%22quoted%22 \"tail";
            await http.Response.Body.WriteAsync(new byte[] { 7 });
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([3])
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-name", "pre\" a,\tb \"tail")).IsTrue();

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(submitted).IsEqualTo("pre\" a,\tb \"tail");
        var metadata = RegistryHeaderMetadata.Decode(
            response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
                .Select(static header => new KeyValuePair<string, IEnumerable<string?>>(header.Key, header.Value)),
            BridgeFixture.Model.Groups["dirs"].Resources["files"], RegistryHeaderMetadataDirection.Response);
        await Assert.That(metadata.RootElement.GetProperty("name").GetString()).IsEqualTo("post group,\t\"quoted\" tail");
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync())).IsEqualTo("07");
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("one,two")]
    [Arguments("one,\"two\"")]
    [Arguments("broken", true)]
    [Arguments("application/*", true)]
    [Arguments("application/json; charset=utf-8; CHARSET=utf-16", true)]
    public async Task MountRejectsScalarListsBeforeCredentialsOrDispatch(string wire, bool contentType = false)
    {
        var hits = 0;
        var credentials = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            return Task.CompletedTask;
        });
        var mount = Mount("one", upstream) with
        {
            AuthorizationProvider = (_, _) =>
            {
                Interlocked.Increment(ref credentials);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([3])
        };
        var headerName = contentType ? "Content-Type" : "xRegistry-name";
        HttpHeaders headers = contentType ? request.Content.Headers : request.Headers;
        await Assert.That(headers.TryAddWithoutValidation(headerName, wire)).IsTrue();

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = await BridgeFixture.Json(response);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/json");
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("header_error");
        await Assert.That(problem.GetProperty("type").GetString())
            .IsEqualTo("https://github.com/xregistry/spec/blob/main/core/http.md#header_error");
        await Assert.That(problem.GetProperty("subject").GetString()).IsEqualTo("/registries/one/dirs/g/files/item");
        await Assert.That(problem.GetProperty("args").GetProperty("name").GetString()).IsEqualTo(headerName);
        await Assert.That(problem.GetProperty("args").GetProperty("error_detail").GetString()).IsNotNullOrEmpty();
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", "xRegistry-name", "one,two", "invalid_document_header")]
    [Arguments("PUT", "xRegistry-name", "one,two", "invalid_document_header")]
    [Arguments("GET", "Content-Type", "application/*", "header_representation")]
    [Arguments("PUT", "Content-Type", "application/json; charset=utf-8; CHARSET=utf-16", "header_representation")]
    public async Task MountRejectsInvalidUpstreamDocumentHeadersBeforeReadingBody(
        string method, string headerName, string value, string readError)
    {
        var hits = 0;
        var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.Headers[headerName] = value;
            http.Response.ContentLength = 1;
            await http.Response.StartAsync();
            await http.Response.Body.FlushAsync();
            await releaseBody.Task;
            if (!http.RequestAborted.IsCancellationRequested)
            {
                await http.Response.Body.WriteAsync(new byte[] { 7 });
            }
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (method == "PUT") { request.Content = new ByteArrayContent([3]); }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var response = await SendWhileBodyIsBlocked();
        await Assert.That(response.StatusCode).IsEqualTo(method == "PUT" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
            .IsEqualTo(method == "PUT" ? "upstream_outcome_unknown" : readError);
        await Assert.That(response.Headers.Contains("xRegistry-name")).IsFalse();
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsEqualTo(method == "PUT");
        if (method == "PUT")
        {
            await Assert.That(response.Headers.GetValues("X-Bridge-Mutation-Outcome").Single()).IsEqualTo("unknown");
        }
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);

        async Task<HttpResponseMessage> SendWhileBodyIsBlocked()
        {
            try { return await client.SendAsync(request, timeout.Token); }
            finally { releaseBody.TrySetResult(); }
        }
    }

    [Test]
    [Arguments("GET")]
    [Arguments("PUT")]
    public async Task MountClassifiesMalformedUpstreamMetadataAsAnUpstreamFailure(string method)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync("{");
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item$details");
        if (method == "PUT") { request.Content = new StringContent("{}", Encoding.UTF8, "application/json"); }
        using var response = await client.SendAsync(request);
        var mutation = method == "PUT";
        await Assert.That(response.StatusCode).IsEqualTo(mutation ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
            .IsEqualTo(mutation ? "upstream_outcome_unknown" : "invalid_representation");
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsEqualTo(mutation);
        await Assert.That(hits).IsEqualTo(1);
    }

    [Test]
    [Arguments("xRegistry-labels.a%", "one", "", "")]
    [Arguments("xRegistry-labels.a%0", "one", "", "")]
    [Arguments("xRegistry-labels.a%GG", "one", "", "")]
    [Arguments("xRegistry-labels.a%FF", "one", "", "")]
    [Arguments("xRegistry-labels.a%252Eb", "one", "", "")]
    [Arguments("xRegistry-labels.%41", "one", "", "")]
    [Arguments("xRegistry-labels.%3Astart", "one", "", "")]
    [Arguments("xRegistry-labels.a.b", "one", "xRegistry-labels.a%2Eb", "two")]
    [Arguments("xRegistry-labels.a%3Ab", "one", "xRegistry-labels.%61%3ab", "two")]
    [Arguments("xRegistry-labels", "null", "xRegistry-labels.a", "two")]
    [Arguments("xRegistry-labels.a", "one", "xRegistry-labels", "null")]
    public async Task MountRejectsInvalidOrAliasedMapHeadersBeforeOutboundWork(
        string first, string firstValue, string second, string secondValue)
    {
        var hits = 0;
        var credentials = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            http.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        var mount = Mount("one", upstream) with
        {
            AuthorizationProvider = (_, _) =>
            {
                Interlocked.Increment(ref credentials);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([1])
        };
        await Assert.That(request.Headers.TryAddWithoutValidation(first, firstValue)).IsTrue();
        if (second.Length != 0)
        {
            await Assert.That(request.Headers.TryAddWithoutValidation(second, secondValue)).IsTrue();
        }

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("header_error");
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task MountForwardsConditionalMapHeadersWithoutGuessingRetainedUpstreamMetadata()
    {
        var hits = 0;
        string? submitted = null;
        byte[]? body = null;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            submitted = http.Request.Headers["xRegistry-readings.a"].ToString();
            using var captured = new MemoryStream();
            await http.Request.Body.CopyToAsync(captured);
            body = captured.ToArray();
            http.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var modelJson = JsonNode.Parse(BridgeFixture.ModelText)!;
        modelJson["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!["kind"] = JsonNode.Parse("""
            {"type":"string","ifvalues":{"counter":{"siblingattributes":{
              "readings":{"type":"map","item":{"type":"integer"}}
            }}}}
            """);
        var model = RegistryModel.Compile(RegistryJson.Parse(modelJson.ToJsonString()));
        var mount = Mount("one", upstream) with { Model = model };
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-readings.a", "42")).IsTrue();

        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(submitted).IsEqualTo("42");
        await Assert.That(Convert.ToHexString(body!)).IsEqualTo("010203");
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MountForwardsMapHeadersForPotentialConditionalOrFallbackWildcards(bool conditionalWildcard)
    {
        var hits = 0;
        string? submitted = null;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            submitted = http.Request.Headers["xRegistry-readings.a"].ToString();
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var modelJson = JsonNode.Parse(BridgeFixture.ModelText)!;
        var attributes = modelJson["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!;
        attributes["kind"] = JsonNode.Parse(conditionalWildcard
            ? """{"type":"string","ifvalues":{"on":{"siblingattributes":{"*":{"type":"map","item":{"type":"integer"}}}}}}"""
            : """{"type":"string","ifvalues":{"on":{"siblingattributes":{"readings":{"type":"string"}}}}}""");
        if (!conditionalWildcard)
        {
            attributes["*"] = JsonNode.Parse("""{"type":"map","item":{"type":"integer"}}""");
        }

        var mount = Mount("one", upstream) with { Model = RegistryModel.Compile(RegistryJson.Parse(modelJson.ToJsonString())) };
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        await Assert.That(request.Headers.TryAddWithoutValidation("xRegistry-readings.a", "42")).IsTrue();

        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(submitted).IsEqualTo("42");
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MountRejectsMixedScalarAndMapHeadersWithConditionalCandidate(bool scalarFirst)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        var modelJson = JsonNode.Parse(BridgeFixture.ModelText)!;
        var attributes = modelJson["groups"]!["dirs"]!["resources"]!["files"]!["attributes"]!;
        attributes["kind"] = JsonNode.Parse("""
            {"type":"string","ifvalues":{"on":{"siblingattributes":{"readings":{"type":"string"}}}}}
            """);
        attributes["*"] = JsonNode.Parse("""{"type":"map","item":{"type":"integer"}}""");
        var mount = Mount("one", upstream) with { Model = RegistryModel.Compile(RegistryJson.Parse(modelJson.ToJsonString())) };
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([1])
        };
        var first = scalarFirst ? "xRegistry-readings" : "xRegistry-readings.a";
        var second = scalarFirst ? "xRegistry-readings.a" : "xRegistry-readings";
        await Assert.That(request.Headers.TryAddWithoutValidation(first, "42")).IsTrue();
        await Assert.That(request.Headers.TryAddWithoutValidation(second, "42")).IsTrue();

        using var response = await client.SendAsync(request);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("header_error");
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 200)]
    [Arguments("HEAD", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 200)]
    [Arguments("PUT", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 200)]
    [Arguments("GET", "xRegistry-labels.a%3Ab", "xRegistry-labels.%61%3ab", 200)]
    [Arguments("HEAD", "xRegistry-labels.a%3Ab", "xRegistry-labels.%61%3ab", 200)]
    [Arguments("PUT", "xRegistry-labels.a%3Ab", "xRegistry-labels.%61%3ab", 200)]
    [Arguments("GET", "xRegistry-labels.a%GG", "", 200)]
    [Arguments("HEAD", "xRegistry-labels.a%GG", "", 200)]
    [Arguments("PUT", "xRegistry-labels.a%GG", "", 200)]
    [Arguments("GET", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 204)]
    [Arguments("HEAD", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 204)]
    [Arguments("PUT", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 204)]
    [Arguments("GET", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 304)]
    [Arguments("HEAD", "xRegistry-labels.a.b", "xRegistry-labels.a%2Eb", 304)]
    [Arguments("GET", "xRegistry-labels.a%GG", "", 304)]
    [Arguments("HEAD", "xRegistry-labels.a%GG", "", 304)]
    [Arguments("GET", "xRegistry-labels.a", "xRegistry-labels.a", 200)]
    [Arguments("HEAD", "xRegistry-labels.a", "XREGISTRY-labels.a", 200)]
    [Arguments("PUT", "xRegistry-labels.a", "xRegistry-labels.a", 200)]
    [Arguments("GET", "xRegistry-labels.a", "xRegistry-labels.a", 204)]
    [Arguments("HEAD", "xRegistry-labels.a", "xRegistry-labels.a", 204)]
    [Arguments("PUT", "xRegistry-labels.a", "xRegistry-labels.a", 204)]
    [Arguments("GET", "xRegistry-labels.a", "xRegistry-labels.a", 304)]
    [Arguments("HEAD", "xRegistry-labels.a", "xRegistry-labels.a", 304)]
    [Arguments("GET", "xRegistry-name", "xRegistry-name", 200)]
    [Arguments("HEAD", "xRegistry-name", "xRegistry-name", 200)]
    [Arguments("PUT", "xRegistry-name", "xRegistry-name", 200)]
    public async Task MountRejectsInvalidDocumentResponseHeadersAndReportsUnknownMutation(
        string method, string first, string second, int upstreamStatus)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = upstreamStatus;
            http.Response.Headers.Append(first, "one");
            if (second.Length != 0)
            {
                http.Response.Headers.Append(second, "two");
            }
            if (method != "HEAD" && upstreamStatus is not (204 or 304))
            {
                http.Response.ContentType = "application/octet-stream";
                await http.Response.Body.WriteAsync(new byte[] { 1, 2 });
            }
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (upstreamStatus == 304) { request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"fixture\"")); }
        if (method == "PUT")
        {
            request.Content = new ByteArrayContent([3]);
        }

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(method == "PUT" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway);
        if (method == "HEAD")
        {
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        }
        else
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo(method == "PUT" ? "upstream_outcome_unknown" : "invalid_document_header");
        }
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsEqualTo(method == "PUT");
        if (method == "PUT")
        {
            await Assert.That(response.Headers.GetValues("X-Bridge-Mutation-Outcome").Single()).IsEqualTo("unknown");
        }
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("HEAD", 200)]
    [Arguments("PUT", 204)]
    [Arguments("GET", 304)]
    [Arguments("HEAD", 304)]
    public async Task MountPreservesValidDocumentHeadersOnBodylessResponses(string method, int upstreamStatus)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = upstreamStatus;
            http.Response.Headers["xRegistry-labels.org%3Ateam"] = "ops";
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (upstreamStatus == 304) { request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"fixture\"")); }
        if (method == "PUT")
        {
            request.Content = new ByteArrayContent([3]);
        }

        using var response = await client.SendAsync(request);
        await Assert.That((int)response.StatusCode).IsEqualTo(upstreamStatus);
        await Assert.That(response.Headers.GetValues("xRegistry-labels.org%3Ateam").Single()).IsEqualTo("ops");
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsFalse();
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", 200)]
    [Arguments("HEAD", 200)]
    [Arguments("PUT", 204)]
    [Arguments("GET", 304)]
    public async Task MountPreservesHorizontalTabsInNativeResponseHeaders(string method, int upstreamStatus)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = upstreamStatus;
            http.Response.Headers["Cache-Control"] = "max-age=0,\tno-cache";
            http.Response.Headers["Content-Disposition"] = "attachment;\tfilename=\"a\tb.txt\"";
            http.Response.Headers.Link = "</authoritative>;\trel=\"xregistry-root\";\ttitle=\"a\tb\"";
            if (method == "GET" && upstreamStatus == 200)
            {
                http.Response.ContentType = "application/octet-stream";
                await http.Response.Body.WriteAsync(new byte[] { 1, 2 });
            }
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (upstreamStatus == 304) { request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"fixture\"")); }
        if (method == "PUT") { request.Content = new ByteArrayContent([3]); }

        using var response = await client.SendAsync(request);
        await Assert.That((int)response.StatusCode).IsEqualTo(upstreamStatus);
        var cacheControl = response.Headers.NonValidated.Single(header => header.Key.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase));
        var disposition = response.Content.Headers.NonValidated.Single(header => header.Key.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase));
        var link = response.Headers.NonValidated.Single(header => header.Key.Equals("Link", StringComparison.OrdinalIgnoreCase));
        await Assert.That(cacheControl.Value.ToString()).IsEqualTo("max-age=0,\tno-cache");
        await Assert.That(disposition.Value.ToString()).IsEqualTo("attachment;\tfilename=\"a\tb.txt\"");
        await Assert.That(link.Value.ToString()).Contains("title=\"a\tb\"");
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(method == "GET" && upstreamStatus == 200 ? "0102" : "");
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsFalse();
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", "Location", " ")]
    [Arguments("GET", "Location", "\t")]
    [Arguments("GET", "Content-Location", " ")]
    [Arguments("GET", "Content-Location", "\t")]
    [Arguments("HEAD", "Location", "\t")]
    [Arguments("HEAD", "Content-Location", "\t")]
    [Arguments("PUT", "Location", " ")]
    [Arguments("PUT", "Location", "\t")]
    [Arguments("PUT", "Content-Location", " ")]
    [Arguments("PUT", "Content-Location", "\t")]
    public async Task MountRejectsWhitespaceInsideNativeUriReferences(string method, string header, string whitespace)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.Headers[header] = "/authoritative/dirs/g/files/it" + whitespace + "em";
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (method == "PUT") { request.Content = new ByteArrayContent([3]); }

        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(method == "PUT" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway);
        if (method != "HEAD")
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo(method == "PUT" ? "upstream_outcome_unknown" : "invalid_link");
        }
        await Assert.That(response.Headers.Contains("Location")).IsFalse();
        await Assert.That(response.Content.Headers.Contains("Content-Location")).IsFalse();
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsEqualTo(method == "PUT");
        if (method == "PUT")
        {
            await Assert.That(response.Headers.GetValues("X-Bridge-Mutation-Outcome").Single()).IsEqualTo("unknown");
        }
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("Location")]
    [Arguments("Content-Location")]
    public async Task MountPreservesPercentEncodedWhitespaceInNativeUriReferences(string header)
    {
        await using var upstream = await StartUpstreamAsync(http =>
        {
            http.Response.Headers[header] = "/authoritative/dirs/g/files/it%20em";
            return Task.CompletedTask;
        });
        var mount = Mount("one", upstream);
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registries/one/dirs/g/files/item");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var location = response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated)
            .Single(field => field.Key.Equals(header, StringComparison.OrdinalIgnoreCase));
        await Assert.That(location.Value.ToString()).IsEqualTo(
            mount.UpstreamRoot.GetLeftPart(UriPartial.Authority) + "/authoritative/dirs/g/files/it%20em");
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("HEAD", 200, false)]
    [Arguments("HEAD", 200, true)]
    [Arguments("GET", 304, false)]
    [Arguments("GET", 304, true)]
    [Arguments("HEAD", 304, false)]
    [Arguments("HEAD", 304, true)]
    public async Task MountPreservesBodylessRepresentationLengthWithoutInventingOne(
        string method, int upstreamStatus, bool hasLength)
    {
        var hits = 0;
        string? conditional = null;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            conditional = http.Request.Headers.IfNoneMatch.ToString();
            http.Response.StatusCode = upstreamStatus;
            if (hasLength) { http.Response.ContentLength = 1025; }
            return Task.CompletedTask;
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()],
            BridgeFixture.Options with { MaxResponseBytes = 1024 }, [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (upstreamStatus == 304) { request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"fixture\"")); }
        using var response = await client.SendAsync(request);
        await Assert.That((int)response.StatusCode).IsEqualTo(upstreamStatus);
        await Assert.That(response.Content.Headers.TryGetValues("Content-Length", out var lengths)).IsEqualTo(hasLength);
        if (hasLength) { await Assert.That(lengths!.Single()).IsEqualTo("1025"); }
        await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(conditional).IsEqualTo(upstreamStatus == 304 ? "\"fixture\"" : "");
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, 1025, "GET")]
    [Arguments(true, 1025, "GET")]
    [Arguments(true, 1024, "GET")]
    [Arguments(true, 1025, "PUT")]
    public async Task MountStillRejectsOversizedDocumentResponseBodies(bool chunked, int bytes, string method)
    {
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            await http.Request.Body.CopyToAsync(Stream.Null);
            if (chunked) { await http.Response.Body.FlushAsync(); }
            else { http.Response.ContentLength = bytes; }
            await http.Response.Body.WriteAsync(new byte[bytes]);
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()],
            BridgeFixture.Options with { MaxResponseBytes = 1024 }, [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files/item");
        if (method == "PUT") { request.Content = new ByteArrayContent([3]); }
        using var response = await client.SendAsync(request);
        if (bytes == 1024)
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(bytes);
        }
        else
        {
            var mutation = method == "PUT";
            await Assert.That(response.StatusCode).IsEqualTo(mutation ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway);
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString())
                .IsEqualTo(mutation ? "upstream_outcome_unknown" : "upstream_too_large");
            await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsEqualTo(mutation);
        }
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task AggregateUnknownAndUnsupportedMountOperationsHaveZeroOutboundWork()
    {
        var hits = 0;
        var credentials = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            http.Response.StatusCode = 500;
            return Task.CompletedTask;
        });
        var source = new ControlledSource("unused", "v1", []);
        var mount = new BridgeWriteMount
        {
            Name = "one",
            Model = BridgeFixture.Model,
            AllowLoopbackHttp = true,
            UpstreamRoot = new Uri(new Uri(upstream.Urls.Single()), "/authoritative"),
            AuthorizationProvider = (_, _) =>
            {
                Interlocked.Increment(ref credentials);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        foreach (var (method, path, expected) in new[]
        {
            ("PUT", "/registry/dirs/g/files/a", HttpStatusCode.MethodNotAllowed),
            ("PUT", "/registries/missing/dirs/g/files/a", HttpStatusCode.NotFound),
            ("TRACE", "/registries/one/dirs/g/files/a", HttpStatusCode.MethodNotAllowed),
            ("PUT", "/registries/one/modelsource", HttpStatusCode.NotImplemented),
            ("PUT", "/registries/one/dirs/g/files/a?native=oci", HttpStatusCode.NotImplemented)
        })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new ByteArrayContent([1]) };
            using var response = await client.SendAsync(request);
            await Assert.That(response.StatusCode).IsEqualTo(expected);
        }
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", "opaque=%41+%2B&empty=")]
    [Arguments("HEAD", "opaque=%41+%2B&empty=")]
    [Arguments("GET", "filter=fileid%3Da&opaque=next")]
    [Arguments("GET", "sort=fileid%3Ddesc&opaque=next")]
    [Arguments("GET", "cursor=next")]
    public async Task MountRejectsUnknownContinuationParametersBeforeOutboundWork(string method, string query)
    {
        var hits = 0;
        var credentials = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            http.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        var source = new ControlledSource("unused", "v1", []);
        var mount = new BridgeWriteMount
        {
            Name = "one",
            Model = BridgeFixture.Model,
            AllowLoopbackHttp = true,
            UpstreamRoot = new Uri(new Uri(upstream.Urls.Single()), "/authoritative"),
            AuthorizationProvider = (_, _) =>
            {
                Interlocked.Increment(ref credentials);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(new HttpMethod(method), "/registries/one/dirs/g/files?" + query);
        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotImplemented);
        if (method != "HEAD")
        {
            await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("unsupported_query");
        }
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("GET", "sort=fileid%3Ddesc", 204)]
    [Arguments("HEAD", "%73ort=fileid%3Dasc&filter=fileid%3Ditem&limit=1", 204)]
    [Arguments("GET", "sort=&sort=fileid%3Ddesc", 400)]
    public async Task MountForwardsSortAndPreservesTheUpstreamDecision(string method, string query, int upstreamStatus)
    {
        var hits = 0;
        var credentials = 0;
        string? seenTarget = null;
        string? seenMethod = null;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            seenTarget = http.Features.Get<IHttpRequestFeature>()!.RawTarget;
            seenMethod = http.Request.Method;
            http.Response.StatusCode = upstreamStatus;
            return Task.CompletedTask;
        });
        var source = new ControlledSource("unused", "v1", []);
        var mount = Mount("one", upstream) with
        {
            AuthorizationProvider = (_, _) =>
            {
                Interlocked.Increment(ref credentials);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        var uri = new Uri(client.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/registries/one/dirs/g/files?" + query,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var request = new HttpRequestMessage(new HttpMethod(method), uri);

        using var response = await client.SendAsync(request);

        await Assert.That((int)response.StatusCode).IsEqualTo(upstreamStatus);
        await Assert.That(seenTarget).IsEqualTo("/authoritative/dirs/g/files?" + query);
        await Assert.That(seenMethod).IsEqualTo(method);
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("limit=1", "1")]
    [Arguments("limit=18446744073709551615", "18446744073709551615")]
    [Arguments("%6Cimit=%31&filter=fileid%3Ditem", "1")]
    public async Task MountForwardsInitialPaginationLimitWithoutChangingTheRawQuery(string query, string limit)
    {
        var hits = 0;
        var credentials = 0;
        string? seenTarget = null;
        var metadata = new ControlledSource("upstream", "v1", ["item"]).Entity("/dirs/g/files/item");
        foreach (var name in new[] { "self", "metaurl", "versionsurl", "defaultversionurl" })
        {
            if (metadata.ContainsKey(name)) { metadata[name] = "#/"; }
        }
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["item"] = metadata }.ToJsonString());
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            seenTarget = http.Features.Get<IHttpRequestFeature>()!.RawTarget;
            http.Response.ContentType = "application/json";
            http.Response.Headers.Link = $"<?{query}>;rel=self;offset=0;limit={limit};count=1";
            await http.Response.Body.WriteAsync(body);
        });
        var source = new ControlledSource("unused", "v1", []);
        var mount = Mount("one", upstream) with
        {
            AuthorizationProvider = (_, _) =>
            {
                Interlocked.Increment(ref credentials);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        var uri = new Uri(client.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/registries/one/dirs/g/files?" + query,
            new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var response = await client.GetAsync(uri);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(body));
        var self = RegistryHttpLink.Parse(response.Headers.GetValues("Link")).Single();
        await Assert.That(self.HasRelation("self")).IsTrue();
        await Assert.That(self.Parameters["offset"]).IsEqualTo("0");
        await Assert.That(self.Parameters["limit"]).IsEqualTo(limit);
        await Assert.That(self.Parameters["count"]).IsEqualTo("1");
        await Assert.That(self.Reference).IsEqualTo(
            mount.UpstreamRoot.GetLeftPart(UriPartial.Authority) + "/authoritative/dirs/g/files?" + query);
        await Assert.That(seenTarget).IsEqualTo("/authoritative/dirs/g/files?" + query);
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
        await Assert.That(source.Opens).IsZero();
    }

    [Test]
    public async Task MountPreservesRepeatedLinkAttributesAndDropsIgnoredSingletons()
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref hits);
            http.Response.StatusCode = 204;
            http.Response.Headers.Link =
                """<?offset=1&limit=1>;rel=next;rel=prev;hreflang=en;HREFLANG=de;title="one,two";TITLE=ignored;ext;ext="";ext="a\"b";count=3;COUNT=3""";
            return Task.CompletedTask;
        });
        var source = new ControlledSource("unused", "v1", []);
        var mount = Mount("one", upstream);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registries/one/dirs/g/files?limit=1");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var link = RegistryHttpLink.Parse(response.Headers.GetValues("Link")).Single();
        await Assert.That(link.Reference).IsEqualTo(
            mount.UpstreamRoot.GetLeftPart(UriPartial.Authority) + "/authoritative/dirs/g/files?offset=1&limit=1");
        await Assert.That(link.HasRelation("next")).IsTrue();
        await Assert.That(link.HasRelation("prev")).IsFalse();
        await Assert.That(link.ParameterEntries.Count).IsEqualTo(8);
        await Assert.That(link.ParameterEntries[1].Key).IsEqualTo("hreflang");
        await Assert.That(link.ParameterEntries[1].Value).IsEqualTo("en");
        await Assert.That(link.ParameterEntries[2].Key).IsEqualTo("HREFLANG");
        await Assert.That(link.ParameterEntries[2].Value).IsEqualTo("de");
        await Assert.That(link.ParameterEntries[3].Value).IsEqualTo("one,two");
        await Assert.That(link.ParameterEntries[4].Value).IsNull();
        await Assert.That(link.ParameterEntries[5].Value).IsEqualTo("");
        await Assert.That(link.ParameterEntries[6].Value).IsEqualTo("a\"b");
        await Assert.That(link.ParameterEntries[7].Value).IsEqualTo("3");
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsZero();
    }

    [Test]
    public async Task DistinctMountsDoNotFanOutAndPreserveExactUpstreamRejections()
    {
        var firstHits = 0;
        var secondHits = 0;
        await using var first = await StartUpstreamAsync(http =>
        {
            Interlocked.Increment(ref firstHits);
            http.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        const string problem = """{"type":"urn:literal:conflict","status":409,"detail":"unchanged upstream rejection","opaque":[3,1]}""";
        await using var second = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref secondHits);
            http.Response.StatusCode = 409;
            http.Response.ContentType = "application/problem+json";
            http.Response.Headers["xRegistry-xregcorrelationid"] = "literal-upstream-correlation";
            await http.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(problem));
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts:
        [
            Mount("first", first), Mount("second", second)
        ]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.DeleteAsync("/registries/second/dirs/g/files/item");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await response.Content.ReadAsStringAsync()).IsEqualTo(problem);
        await Assert.That(response.Headers.GetValues("xRegistry-xregcorrelationid").Single()).IsEqualTo("literal-upstream-correlation");
        await Assert.That(firstHits).IsEqualTo(0);
        await Assert.That(secondHits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("truncated")]
    [Arguments("invalid-metadata")]
    [Arguments("escaping-location")]
    [Arguments("escaping-next")]
    [Arguments("invalid-header")]
    public async Task IncompleteOrInvalidSuccessfulMutationResponseIsUnknownWithoutRetry(string failure)
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = failure == "escaping-location" ? 201 : 200;
            http.Response.ContentType = failure == "invalid-metadata" ? "application/json" : "application/octet-stream";
            if (failure == "escaping-location") { http.Response.Headers.Location = "https://not-authorized.example/other"; }
            if (failure == "escaping-next") { http.Response.Headers.Link = "<https://not-authorized.example/next>;rel=NEXT"; }
            if (failure == "invalid-header") { http.Response.Headers["xRegistry-versionid"] = "%ZZ"; }
            if (failure == "truncated")
            {
                http.Response.ContentLength = 10;
                await http.Response.Body.WriteAsync(new byte[] { 1, 2 });
                await http.Response.Body.FlushAsync();
                http.Abort();
            }
            else
            {
                await http.Response.Body.WriteAsync(failure == "invalid-metadata" ? Encoding.UTF8.GetBytes("""{"not":"an entity"}""") : new byte[] { 0, 255 });
            }
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Put, failure == "invalid-metadata"
            ? "/registries/one/dirs/g/notes/item" : "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent(failure == "invalid-metadata" ? Encoding.UTF8.GetBytes("""{"message":"literal"}""") : new byte[] { 4 })
        };
        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(response.Headers.GetValues("X-Bridge-Mutation-Outcome").Single()).IsEqualTo("unknown");
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("upstream_outcome_unknown");
        await Assert.That(hits).IsEqualTo(1);
    }

    [Test]
    public async Task DeadlineAfterMutationDispatchIsUnknownWithExactlyOneUpstreamRequest()
    {
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            await Task.Delay(Timeout.Infinite, http.RequestAborted);
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()],
            BridgeFixture.Options with { RequestTimeout = TimeSpan.FromMilliseconds(300) }, [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.PutAsync("/registries/one/dirs/g/files/item", new ByteArrayContent([1, 2]));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(response.Headers.GetValues("X-Bridge-Mutation-Outcome").Single()).IsEqualTo("unknown");
        await Assert.That(hits).IsEqualTo(1);
    }

    [Test]
    public async Task CallerCancellationAfterDispatchCancelsTheOneUpstreamWithoutRetry()
    {
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            dispatched.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, http.RequestAborted); }
            catch (OperationCanceledException) { cancelled.TrySetResult(); }
        });
        await using var app = await BridgeFixture.StartAsync([new ControlledSource("unused", "v1", []).Registration()],
            mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var cancellation = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([1, 2, 3])
        };
        var pending = client.SendAsync(request, cancellation.Token);
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.That(async () => await pending).Throws<OperationCanceledException>();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(hits).IsEqualTo(1);
    }

    [Test]
    public async Task DeniedMountPolicyDoesNotResolveCredentialsOrDispatch()
    {
        var hits = 0;
        var credentials = 0;
        await using var upstream = await StartUpstreamAsync(http =>
        {
            hits++;
            http.Response.StatusCode = 204;
            return Task.CompletedTask;
        });
        var mount = Mount("one", upstream) with
        {
            AuthorizationProvider = (_, _) =>
            {
                credentials++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        await using var app = await BridgeFixture.StartAsync([new ControlledSource("unused", "v1", []).Registration()],
            BridgeFixture.Options with { AuthorizeMount = static (_, _, _, _) => ValueTask.FromResult(false) }, [mount]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.PutAsync("/registries/one/dirs/g/files/item", new ByteArrayContent([1]));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
    }

    [Test]
    public async Task RequestByteBoundaryAndUnsupportedEncodingAreCheckedBeforeCredentials()
    {
        var hits = 0;
        var credentials = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            hits++;
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.StatusCode = 204;
        });
        var mount = Mount("one", upstream) with
        {
            AuthorizationProvider = (_, _) =>
            {
                credentials++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        };
        await using var app = await BridgeFixture.StartAsync([new ControlledSource("unused", "v1", []).Registration()],
            BridgeFixture.Options with { MaxRequestBytes = 1 }, [mount]);
        using var client = BridgeFixture.Client(app);
        using var tooLarge = await client.PutAsync("/registries/one/dirs/g/files/item", new ByteArrayContent([1, 2]));
        await Assert.That(tooLarge.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        using var compressed = new HttpRequestMessage(HttpMethod.Put, "/registries/one/dirs/g/files/item")
        {
            Content = new ByteArrayContent([1])
        };
        compressed.Content.Headers.ContentEncoding.Add("gzip");
        using var unsupported = await client.SendAsync(compressed);
        await Assert.That(unsupported.StatusCode).IsEqualTo(HttpStatusCode.UnsupportedMediaType);
        await Assert.That(hits).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
        using var exact = await client.PutAsync("/registries/one/dirs/g/files/item", new ByteArrayContent([1]));
        await Assert.That(exact.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
    }

    [Test]
    public async Task RelativeNavigationKeepsTheAuthoritativeOriginAndOpaqueQuery()
    {
        await using var upstream = await StartUpstreamAsync(http =>
        {
            http.Response.StatusCode = 204;
            http.Response.Headers.Link = "<?opaque=%41+%2B&empty=>;rel=next;count=2";
            return Task.CompletedTask;
        });
        var mount = Mount("one", upstream);
        await using var app = await BridgeFixture.StartAsync([new ControlledSource("unused", "v1", []).Registration()], mounts: [mount]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.DeleteAsync("/registries/one/dirs/g/files/item");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(response.Headers.GetValues("Link").Single()).IsEqualTo(
            "<" + mount.UpstreamRoot.GetLeftPart(UriPartial.Authority) +
            "/authoritative/dirs/g/files/item?opaque=%41+%2B&empty=>;rel=\"next\";count=\"2\"");
    }

    [Test]
    [Arguments(false, "")]
    [Arguments(true, "")]
    [Arguments(false, "/meta")]
    [Arguments(true, "/meta")]
    [Arguments(false, "/versions/v:1@stable")]
    [Arguments(true, "/versions/v:1@stable")]
    public async Task EquivalentAuthoritativeXidsPreserveExactMetadataBytesWithoutRetry(bool escapedRequest, string suffix)
    {
        const string owner = "/dirs/g/files/item:1@home";
        var rawXid = owner + suffix;
        var escapedXid = rawXid.Replace(":", "%3A", StringComparison.Ordinal).Replace("@", "%40", StringComparison.Ordinal);
        var metadata = new ControlledSource("upstream", "v:1@stable", ["item:1@home"]).Entity(rawXid);
        metadata["xid"] = escapedRequest ? rawXid : escapedXid;
        foreach (var name in new[] { "self", "metaurl", "versionsurl", "defaultversionurl" })
        {
            if (metadata.ContainsKey(name)) { metadata[name] = "#/"; }
        }
        metadata["domain"] = new JsonObject { ["uri"] = "https://domain.example/%252F", ["self"] = "literal:opaque@value" };
        if (suffix == "/meta") { metadata.Remove("domain"); }
        var body = Encoding.UTF8.GetBytes(" \n" + metadata.ToJsonString() + "\n ");
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.ContentType = "application/json";
            await http.Response.Body.WriteAsync(body);
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        var path = (escapedRequest ? escapedXid : rawXid) + (suffix == "/meta" ? "" : "$details");
        using var response = await client.PutAsync("/registries/one" + path, new StringContent("{}"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await response.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(body));
        await Assert.That(response.Headers.Contains("X-Bridge-Mutation-Outcome")).IsFalse();
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("xid", "/dirs/g/files/other")]
    [Arguments("xid", "/dirs/g/files/item:1@home/versions/v:1@stable")]
    [Arguments("xid", "/dirs/g/files/item:1@home$details")]
    [Arguments("xid", "/dirs/g/files/item%252Fescape")]
    [Arguments("xid", "/dirs/g/files/item%2Fescape")]
    [Arguments("xid", "/dirs/g/files/item%00escape")]
    [Arguments("xid", "/dirs/g/files/item%GGescape")]
    [Arguments("fileid", "item%3A1%40home")]
    [Arguments("fileid", "other")]
    public async Task InvalidAuthoritativeIdentityAfterDispatchIsUnknownWithoutRetry(string attribute, string invalid)
    {
        var metadata = new ControlledSource("upstream", "v:1@stable", ["item:1@home"]).Entity("/dirs/g/files/item:1@home");
        metadata[attribute] = invalid;
        metadata["self"] = "#/";
        metadata["metaurl"] = "#/meta";
        metadata["versionsurl"] = "#/versions";
        var body = Encoding.UTF8.GetBytes(metadata.ToJsonString());
        var hits = 0;
        await using var upstream = await StartUpstreamAsync(async http =>
        {
            Interlocked.Increment(ref hits);
            await http.Request.Body.CopyToAsync(Stream.Null);
            http.Response.ContentType = "application/json";
            await http.Response.Body.WriteAsync(body);
        });
        var source = new ControlledSource("unused", "v1", []);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], mounts: [Mount("one", upstream)]);
        using var client = BridgeFixture.Client(app);
        using var response = await client.PutAsync("/registries/one/dirs/g/files/item%3A1%40home$details", new StringContent("{}"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(response.Headers.GetValues("X-Bridge-Mutation-Outcome").Single()).IsEqualTo("unknown");
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("upstream_outcome_unknown");
        await Assert.That(hits).IsEqualTo(1);
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    private static BridgeWriteMount Mount(string name, WebApplication upstream) => new()
    {
        Name = name,
        Model = BridgeFixture.Model,
        AllowLoopbackHttp = true,
        UpstreamRoot = new Uri(new Uri(upstream.Urls.Single()), "/authoritative")
    };

    internal static async Task<WebApplication> StartUpstreamAsync(RequestDelegate handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.Map("/{**path}", handler);
        try { await app.StartAsync(); return app; }
        catch { await app.DisposeAsync(); throw; }
    }
}
