// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;

namespace XRegistry.Http.Tests;

public class RegistryDiscoveryTests
{
    [Test]
    public async Task RegistryAndHostDiscoveryUseTheirDistinctNormativeLocations()
    {
        var paths = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
        {
            app.MapGet("/mount/.xregistry", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                return Results.Text("""{"registries":["https://other.example/registry"]}""", "application/json");
            });
            app.MapGet("/.well-known/xregistry", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                return Results.Text("""{"registries":[]}""", "application/json");
            });
        });
        using var client = new XRegistryHttpClient(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var registry = await client.DiscoverAsync();
        var host = await client.DiscoverAsync(RegistryDiscoveryLocation.Host);

        await Assert.That(paths.Count).IsEqualTo(2);
        await Assert.That(paths[0]).IsEqualTo("/mount/.xregistry");
        await Assert.That(paths[1]).IsEqualTo("/.well-known/xregistry");
        await Assert.That(registry.Registries.Single().OriginalString).IsEqualTo("https://other.example/registry");
        await Assert.That(host.Registries.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(200, 200)]
    [Arguments(200, 200, true)]
    [Arguments(404, 200)]
    [Arguments(200, 404)]
    [Arguments(404, 404)]
    [Arguments(403, 200)]
    public async Task OptInDiscoveryDistinguishesMissingEndpointsFromEmptyAdvertisements(
        int registryStatus, int hostStatus, bool overlapping = false)
    {
        var requests = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
        {
            app.MapGet("/mount/.xregistry", () => Reply("registry", registryStatus,
                """{"registries":["https://other.invalid/root","https://other.invalid/root"]}"""));
            app.MapGet("/.well-known/xregistry", () => Reply("host", hostStatus, overlapping
                ? """{"registries":["https://other.invalid/root","https://other.invalid/host-only"]}"""
                : """{"registries":[]}"""));
        });
        using var client = new XRegistryHttpClient(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        if (registryStatus == 403)
        {
            var failure = await Assert.That(async () => await client.DiscoverBothAsync()).Throws<HttpRequestException>();
            await Assert.That(failure!.StatusCode).IsEqualTo((HttpStatusCode?)HttpStatusCode.Forbidden);
            await Assert.That(requests.SequenceEqual(["registry"])).IsTrue();
            return;
        }

        var discovery = await client.DiscoverBothAsync(maxRegistries: 2);
        await Assert.That(requests.SequenceEqual(["registry", "host"])).IsTrue();
        await Assert.That(discovery.Registry is null).IsEqualTo(registryStatus == 404);
        await Assert.That(discovery.Host is null).IsEqualTo(hostStatus == 404);
        if (discovery.Registry is { } registry)
        {
            await Assert.That(registry.Registries.Select(uri => uri.OriginalString)
                .SequenceEqual(["https://other.invalid/root", "https://other.invalid/root"])).IsTrue();
        }
        if (discovery.Host is { } host)
        {
            string[] expected = overlapping ? ["https://other.invalid/root", "https://other.invalid/host-only"] : [];
            await Assert.That(host.Registries.Select(uri => uri.OriginalString).SequenceEqual(expected)).IsTrue();
        }

        IResult Reply(string route, int status, string body)
        {
            requests.Add(route);
            return status == 200 ? Results.Text(body, "application/json") : Results.StatusCode(status);
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("text/plain")]
    [Arguments("application/json; charset=utf-16")]
    [Arguments("application/json; charset=utf-8; CHARSET=utf-16")]
    public async Task DiscoveryRejectsInvalidMediaTypeWithoutProbingTheOtherEndpoint(string? contentType)
    {
        var hostRequests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
        {
            app.MapGet("/mount/.xregistry", async (HttpContext context) =>
            {
                if (contentType is not null) { context.Response.Headers.ContentType = contentType; }
                await context.Response.Body.WriteAsync("""{"registries":[]}"""u8.ToArray(), context.RequestAborted);
            });
            app.MapGet("/.well-known/xregistry", () =>
            {
                Interlocked.Increment(ref hostRequests);
                return Results.Text("""{"registries":[]}""", "application/json");
            });
        });
        using var client = new XRegistryHttpClient(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await Assert.That(async () => await client.DiscoverBothAsync()).Throws<InvalidDataException>();
        await Assert.That(error!.Message).Contains("application/json Content-Type");
        await Assert.That(hostRequests).IsEqualTo(0);
    }

    [Test]
    public async Task AdvertisementsRemainOrderedOpaqueDataNotNetworkPermissions()
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/.xregistry", () =>
            {
                requests++;
                return Results.Text(
                    """{"registries":["https://127.0.0.1/private","file:///registry/","https://127.0.0.1/private"]}""",
                    "application/json");
            }));
        using var client = new XRegistryHttpClient(new Uri(app.Urls.Single()), new() { AllowLoopbackHttp = true });
        var discovery = await client.DiscoverAsync();

        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(discovery.Registries.Count).IsEqualTo(3);
        await Assert.That(discovery.Registries[0].OriginalString).IsEqualTo("https://127.0.0.1/private");
        await Assert.That(discovery.Registries[1].Scheme).IsEqualTo("file");
        await Assert.That(discovery.Registries[2].OriginalString).IsEqualTo("https://127.0.0.1/private");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"registries":{}}""")]
    [Arguments("""{"registries":[null]}""")]
    [Arguments("""{"registries":["relative/path"]}""")]
    [Arguments("""{"registries":["https://example.invalid/%"]}""")]
    [Arguments("""{"registries":["https://fixture-user@example.invalid/root"]}""")]
    [Arguments("""{"registries":["https://@example.invalid/root"]}""")]
    public async Task MalformedDiscoveryDoesNotBecomeAnEmptySuccess(string body)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/.xregistry", () => Results.Text(body, "application/json")));
        using var client = new XRegistryHttpClient(new Uri(app.Urls.Single()), new() { AllowLoopbackHttp = true });
        await Assert.That(async () => await client.DiscoverAsync()).Throws<InvalidDataException>();
    }

    [Test]
    public async Task DiscoveryEntryLimitIsEnforcedExactly()
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/.xregistry",
                static () => Results.Text("""{"registries":["https://one.example/","https://two.example/"]}""", "application/json")));
        using var client = new XRegistryHttpClient(new Uri(app.Urls.Single()), new() { AllowLoopbackHttp = true });

        var accepted = await client.DiscoverAsync(maxRegistries: 2);
        await Assert.That(accepted.Registries.Count).IsEqualTo(2);
        await Assert.That(async () => await client.DiscoverAsync(maxRegistries: 1)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task UnavailableRegistryDiscoveryDoesNotSilentlyProbeTheHost()
    {
        var hostRequests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
        {
            app.MapGet("/.xregistry", static () => Results.NotFound());
            app.MapGet("/.well-known/xregistry", () =>
            {
                hostRequests++;
                return Results.Text("""{"registries":[]}""", "application/json");
            });
        });
        using var client = new XRegistryHttpClient(new Uri(app.Urls.Single()), new() { AllowLoopbackHttp = true });
        HttpStatusCode? observed = null;
        try
        {
            await client.DiscoverAsync();
        }
        catch (HttpRequestException exception)
        {
            observed = exception.StatusCode;
        }

        await Assert.That(observed).IsEqualTo((HttpStatusCode?)HttpStatusCode.NotFound);
        await Assert.That(hostRequests).IsEqualTo(0);
    }
}
