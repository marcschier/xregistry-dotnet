// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Federation;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class DescriptorRetainedVersionTests
{
    private const string Root = "https://registry.example";
    private const string Group = "/descriptorgroups/assets";
    private const string Resource = Group + "/descriptors/pump";
    private const string Version = Resource + "/versions/1";
    private const string Bundle = "application/vnd.xregistry.descriptor-bundle+json";
    private const string First = """
        {"name":"Pump","entityid":"urn:pump","entitytype":"urn:types:pressure",
         "entries":{"view":{"class":"thingdescription","url":"https://assets.example/pressure",
           "affordanceselector":"/events/pressure"}}}
        """;
    private const string Second = """
        {"name":"Flow meter","entityid":"urn:pump","entitytype":"urn:types:flow",
         "entries":{"view":{"class":"thingdescription","url":"https://assets.example/flow",
           "affordanceselector":"/events/flow"}}}
        """;

    [Test]
    public async Task RetainedVersionFilterDoesNotRetargetPinnedEvent()
    {
        await using var endpoint = new DescriptorEndpoint();
        await endpoint.SendAsync("PUT", Version, 201, First);
        await endpoint.SendAsync("PUT", Resource + "/versions/2", 201, Second);
        var capabilities = await endpoint.GetAsync("/capabilities");
        await Assert.That(capabilities.GetProperty("flags").EnumerateArray().Any(flag => flag.ValueEquals("filter"))).IsTrue();
        var resource = await endpoint.GetAsync(Resource);
        await Assert.That(resource.GetProperty("versionid").GetString()).IsEqualTo("2");
        var versions = new Uri(resource.GetProperty("versionsurl").GetString()!);
        await Assert.That(versions.AbsoluteUri).IsEqualTo(Root + Resource + "/versions");
        var hits = await endpoint.GetAsync(versions.PathAndQuery + "?filter=entitytype%3Durn%3Atypes%3Apressure");
        var hit = hits.EnumerateObject().Single();
        await Assert.That(hit.Name).IsEqualTo("1");
        var self = new Uri(hit.Value.GetProperty("self").GetString()!);
        await Assert.That(self.AbsoluteUri).IsEqualTo(Root + Version);
        var verified = await endpoint.GetAsync(self.PathAndQuery);
        await Assert.That(verified.GetProperty("entitytype").GetString()).IsEqualTo("urn:types:pressure");
        await Assert.That(RegistryDomainRules.MatchesDescriptorEntity(verified, "urn:pump")).IsTrue();

        await endpoint.SendAsync("PATCH", Resource + "/meta", 200, """{"defaultversionid":"1"}""");
        var changed = await endpoint.GetAsync(Resource);
        await Assert.That(changed.GetProperty("versionid").GetString()).IsEqualTo("1");
        var requests = new List<string>();
        var describedBy = Root + Resource + "/versions/2";
        var result = await DescriptorBundleAcquirer.AcquireWotThingDescriptionAsync(describedBy, Read);
        await Assert.That(requests.SequenceEqual([describedBy, "https://assets.example/flow"])).IsTrue();
        await Assert.That(result.DescriptorUrl.OriginalString).IsEqualTo(describedBy);
        await Assert.That(result.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Flow");

        async ValueTask<FederationDocument?> Read(Uri uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            requests.Add(uri.OriginalString);
            if (uri.OriginalString == describedBy)
            {
                return new(await endpoint.SendAsync("GET", uri.PathAndQuery, 200), "application/json");
            }
            return uri.OriginalString == "https://assets.example/flow"
                ? new("""{"events":{"flow":{"title":"Flow"}}}"""u8, "application/td+json") : null;
        }
    }

    [Test]
    [Arguments("Assets", "Pump")]
    [Arguments("Public: select flow", "Pump")]
    [Arguments("Assets", "Public: select flow")]
    public async Task CoreNamesDoNotSelectParticipantsOrGrantDisclosure(string groupName, string resourceName)
    {
        await using var endpoint = new DescriptorEndpoint();
        await endpoint.SendAsync("PUT", Group, 201, JsonSerializer.Serialize(new { name = groupName }));
        await endpoint.SendAsync("PUT", Version, 201, First.Replace("Pump", resourceName, StringComparison.Ordinal));
        var group = await endpoint.GetAsync(Group);
        await Assert.That(group.GetProperty("name").GetString()).IsEqualTo(groupName);
        var resource = await endpoint.GetAsync(Resource);
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo(resourceName);
        await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(resource, "urn:pump")).IsTrue();
        await Assert.That(RegistryDomainRules.MatchesDescriptorEventSource(resource, "urn:flow")).IsFalse();
        var metadata = RegistryJson.FromElement(await endpoint.GetAsync(Version));

        endpoint.AllowDisclosure = false;
        var denied = await endpoint.SendAsync("GET", Version, 403, accept: Bundle);
        await Assert.That(endpoint.LinkedReads).IsEmpty();
        await Assert.That(endpoint.Denials.Single()).IsEqualTo("urn:pump");
        using var problem = JsonDocument.Parse(denied);
        await Assert.That(problem.RootElement.TryGetProperty("entries", out _)).IsFalse();

        endpoint.AllowDisclosure = true;
        var bundle = RegistryJson.Parse(await endpoint.SendAsync("GET", Version, 200, accept: Bundle));
        var result = DescriptorBundleAcquirer.ReadBundledThingDescription(Root + Version, metadata, bundle);
        await Assert.That(endpoint.LinkedReads.Single()).IsEqualTo("https://assets.example/pressure");
        await Assert.That(result.EntryName).IsEqualTo("view");
        await Assert.That(result.Affordance!.Value.GetProperty("title").GetString()).IsEqualTo("Pressure");
    }

    // Dispatch the real mapped endpoint without starting a listener or sharing host state.
    private sealed class DescriptorEndpoint : IRegistryAuthorizationPolicy, IAsyncDisposable
    {
        private readonly WebApplication _app = WebApplication.CreateSlimBuilder().Build();
        private readonly RequestDelegate _dispatch;
        internal bool AllowDisclosure { get; set; } = true;
        internal List<string> LinkedReads { get; } = [];
        internal List<string> Denials { get; } = [];

        internal DescriptorEndpoint()
        {
            var engine = new RegistryEngine(new()
            {
                RegistryId = "descriptor-wire",
                PublicRoot = new Uri(Root),
                Model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor)
            }, new InMemoryRegistryPersistence(), this);
            _app.MapXRegistry(engine, new()
            {
                AuthorizeDescriptorResponse = (request, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (!AllowDisclosure)
                    {
                        Denials.Add(request.Metadata.RootElement.GetProperty("entityid").GetString()!);
                    }
                    return ValueTask.FromResult(AllowDisclosure);
                },
                DescriptorBundleReader = (request, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    LinkedReads.Add(request.Url);
                    return ValueTask.FromResult(new DescriptorBundleDocument(
                        new RegistryDocument("""{"events":{"pressure":{"title":"Pressure"}}}"""u8.ToArray()), "application/td+json"));
                }
            });
            _dispatch = ((IEndpointRouteBuilder)_app).DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>().Single(endpoint => endpoint.RoutePattern.RawText == "/{**xregistryPath}").RequestDelegate!;
        }

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(caller.Identity!.IsAuthenticated);

        internal async Task<JsonElement> GetAsync(string target)
        {
            using var document = JsonDocument.Parse(await SendAsync("GET", target, 200));
            return document.RootElement.Clone();
        }

        internal async Task<byte[]> SendAsync(string method, string target, int expected, string? body = null,
            string accept = "application/json")
        {
            await using var scope = _app.Services.CreateAsyncScope();
            using var input = new MemoryStream(body is null ? [] : Encoding.UTF8.GetBytes(body));
            using var output = new MemoryStream();
            var http = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "publisher")], "test"))
            };
            var uri = new Uri(Root + target);
            http.Request.Method = method;
            http.Request.Scheme = uri.Scheme;
            http.Request.Host = new HostString(uri.Host);
            http.Request.Path = PathString.FromUriComponent(uri);
            http.Request.QueryString = QueryString.FromUriComponent(uri);
            http.Features.Get<IHttpRequestFeature>()!.RawTarget = target;
            http.Request.Headers.Accept = accept;
            http.Request.Body = input;
            if (body is not null)
            {
                http.Request.ContentLength = input.Length;
                http.Request.ContentType = "application/json";
            }
            http.Response.Body = output;
            await _dispatch(http);
            var bytes = output.ToArray();
            await Assert.That(http.Response.StatusCode).IsEqualTo(expected).Because(Encoding.UTF8.GetString(bytes));
            return bytes;
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }
}
