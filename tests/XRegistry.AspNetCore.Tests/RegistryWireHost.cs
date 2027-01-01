// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

internal sealed class RegistryWireHost : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly RequestDelegate _dispatch;

    internal RegistryWireHost()
    {
        var policy = new Policy();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "wire",
            PublicRoot = new Uri("https://public.example/registry"),
            InitialMetadata = RegistryJson.Parse("""{"name":"Catalog"}"""),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{
                  "files":{"singular":"file","maxversions":3,"attributes":{"color":{"type":"string"}}},
                  "notes":{"singular":"note","hasdocument":false}
                }}}}
                """)),
            DocumentReferencePolicy = policy
        }, new InMemoryRegistryPersistence(), policy);

        _app = WebApplication.CreateSlimBuilder().Build();
        _app.MapXRegistry(engine, new() { MountPath = "/catalog" });
        _dispatch = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>().Single(endpoint => endpoint.RoutePattern.RawText == "/catalog/{**xregistryPath}")
            .RequestDelegate!;
    }

    internal async Task SeedViewsAsync()
    {
        var created = await JsonAsync("PUT", "/teams/g", """
            {
              "name":"Design",
              "files":{"f":{
                "meta":{"labels":{"owner":"team"}},
                "versions":{"1":{
                  "name":"before","description":"original","color":"teal",
                  "labels":{"self":"authored","epoch":"client"},
                  "contenttype":"application/octet-stream","filebase64":"YWJj"
                }}
              }},
              "notes":{"n":{"name":"memo"}}
            }
            """);
        var group = await created.ReadJsonAsync(201);
        await Assert.That(group.GetProperty("filescount").GetInt32()).IsEqualTo(1);
        await Assert.That(group.GetProperty("notescount").GetInt32()).IsEqualTo(1);
    }

    internal async Task<ulong> SeedFileAsync()
    {
        var created = await JsonAsync("PUT", "/teams/g/files/f/versions/1$details", """
            {"name":"before","description":"original","contenttype":"application/octet-stream","filebase64":"YWJj"}
            """);
        var version = await created.ReadJsonAsync(201);
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("1");
        return version.GetProperty("epoch").GetUInt64();
    }

    internal Task<Response> GetAsync(string target) => SendAsync("GET", target, null, null, []);

    internal async Task<JsonElement> GetJsonAsync(string target) => await (await GetAsync(target)).ReadJsonAsync(200);

    internal Task<Response> JsonAsync(string method, string target, string json, params (string Name, string Value)[] headers) =>
        SendAsync(method, target, json, "application/json", headers);

    internal Task<Response> DocumentAsync(string method, string target, string body, params (string Name, string Value)[] headers) =>
        SendAsync(method, target, body, "application/octet-stream", headers);

    private async Task<Response> SendAsync(string method, string target, string? body, string? contentType,
        (string Name, string Value)[] headers)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        using var input = new MemoryStream(body is null ? [] : Encoding.UTF8.GetBytes(body));
        using var output = new MemoryStream();
        var http = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"))
        };
        var request = http.Request;
        request.Method = method;
        request.Scheme = "https";
        request.Host = new HostString("proxy.invalid");
        request.PathBase = "/edge";
        var query = target.IndexOf('?');
        request.Path = PathString.FromUriComponent("/catalog" + (query < 0 ? target : target[..query]));
        request.QueryString = query < 0 ? QueryString.Empty : new QueryString(target[query..]);
        http.Features.Get<IHttpRequestFeature>()!.RawTarget = "/edge/catalog" + target;
        request.Body = input;
        if (body is not null)
        {
            request.ContentLength = input.Length;
            request.ContentType = contentType;
        }
        foreach (var (name, value) in headers)
        {
            request.Headers[name] = value;
        }

        http.Response.Body = output;
        await _dispatch(http);
        return new(http.Response.StatusCode, http.Response.Headers.ToDictionary(
            pair => pair.Key, pair => pair.Value.Single()!, StringComparer.OrdinalIgnoreCase), output.ToArray());
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    internal sealed record Response(int Status, Dictionary<string, string> Headers, byte[] Body)
    {
        internal async Task<JsonElement> ReadJsonAsync(int status)
        {
            await AssertResponseAsync(status, "application/json; charset=utf-8");
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.Clone();
        }

        internal async Task AssertDocumentAsync(int status, string expected)
        {
            await AssertResponseAsync(status, "application/octet-stream");
            await Assert.That(Body.AsSpan().SequenceEqual(Encoding.ASCII.GetBytes(expected))).IsTrue()
                .Because(Convert.ToHexString(Body));
            await Assert.That(Headers.ContainsKey("xRegistry-contenttype")).IsFalse();
        }

        private async Task AssertResponseAsync(int status, string contentType)
        {
            await Assert.That(Status).IsEqualTo(status).Because(Encoding.UTF8.GetString(Body));
            await Assert.That(Headers["Content-Type"]).IsEqualTo(contentType);
            await Assert.That(Headers["Content-Length"]).IsEqualTo(Body.Length.ToString(CultureInfo.InvariantCulture));
            await Assert.That(Headers["Link"]).IsEqualTo("<https://public.example/registry>;rel=xregistry-root");
        }
    }

    private sealed class Policy : IRegistryAuthorizationPolicy, IRegistryDocumentReferencePolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default)
        {
            if (reference.GetLeftPart(UriPartial.Authority) != "https://documents.example")
            {
                throw new UnauthorizedAccessException();
            }
            return ValueTask.CompletedTask;
        }
    }
}
