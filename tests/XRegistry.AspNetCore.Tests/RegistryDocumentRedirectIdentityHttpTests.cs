// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Http;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryDocumentRedirectIdentityHttpTests
{
    [Test]
    [Arguments("https://documents.example/item")]
    [Arguments("HTTPS://documents.example/item")]
    [Arguments("https://DOCUMENTS.EXAMPLE/item")]
    [Arguments("https://documents.example:443/item")]
    [Arguments("https://documents.example/a/../item")]
    [Arguments("https://documents.example/%69tem")]
    [Arguments("https://documents.example/item?sig=A%2Fb#part")]
    public async Task AbsoluteDocumentRedirectLocationMatchesAuthoredMetadata(string reference)
    {
        var policy = new CapturePolicy();
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: policy);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };
        using var created = await client.PutAsync("/teams/g/files/f$details",
            new StringContent(new JsonObject { ["fileurl"] = reference }.ToJsonString(), Encoding.UTF8, "application/json"));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);

        using var metadata = await client.GetAsync("/teams/g/files/f/versions/1$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var stored = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(stored.GetProperty("fileurl").GetString()).IsEqualTo(reference);

        foreach (var path in new[] { "/teams/g/files/f", "/teams/g/files/f/versions/1" })
        {
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                var previousCalls = policy.Calls;
                using var request = new HttpRequestMessage(method, path);
                using var response = await client.SendAsync(request);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.SeeOther);
                var location = response.Headers.NonValidated["Location"].Single();
                var documentUrl = RegistryHeaderEncoding.Decode(
                    response.Headers.NonValidated["xRegistry-fileurl"].Single());
                await Assert.That(location).IsEqualTo(reference);
                await Assert.That(documentUrl).IsEqualTo(reference);
                await Assert.That(location).IsEqualTo(documentUrl);
                await Assert.That(await response.Content.ReadAsByteArrayAsync()).IsEmpty();
                await Assert.That(policy.Calls).IsEqualTo(previousCalls + 1);
            }
        }
    }

    [Test]
    [Arguments("document.json")]
    [Arguments("../document.json?revision=1")]
    [Arguments("?view=compact")]
    [Arguments("#section")]
    [Arguments("//documents.example/item")]
    public async Task RelativeDocumentLocationsAreRejectedBeforePublication(string reference)
    {
        var policy = new AllowAllPolicy();
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: policy);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };
        using var request = new HttpRequestMessage(HttpMethod.Put, "/teams/g/files/f$details")
        {
            Content = new StringContent(new JsonObject { ["fileurl"] = reference }.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Host = "untrusted.example";
        using var response = await client.SendAsync(request);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(error.GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        await Assert.That(policy.Calls).IsZero();
        await Assert.That(response.Headers.Location).IsNull();
        using var metadata = await client.GetAsync("/teams/g/files/f/versions/1$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    [Arguments("document.json")]
    [Arguments("../document.json?revision=1")]
    [Arguments("?view=compact")]
    [Arguments("#section")]
    [Arguments("//documents.example/item")]
    public async Task RelativeRedirectWithoutTrustedRequestUriDoesNotUseAnUntrustedHost(string reference)
    {
        var policy = new AllowAllPolicy();
        await using var host = await HttpTests.TestHost.StartAsync(documentReferencePolicy: policy);
        await host.Engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f$details"))
        {
            Metadata = RegistryJson.Parse(new JsonObject { ["fileurl"] = reference }.ToJsonString())
        }, new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test"))));
        var writesAuthorized = policy.Calls;
        await Assert.That(writesAuthorized).IsGreaterThan(0);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };
        foreach (var path in new[] { "/teams/g/files/f", "/teams/g/files/f/versions/1" })
        {
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Host = "untrusted.example";
                using var response = await client.SendAsync(request);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                await Assert.That(response.Headers.Location).IsNull();
                await Assert.That(policy.Calls).IsEqualTo(writesAuthorized);
            }
        }
        using var metadata = await client.GetAsync("/teams/g/files/f/versions/1$details");
        await Assert.That(metadata.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var stored = RegistryJson.Parse(await metadata.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(stored.GetProperty("fileurl").GetString()).IsEqualTo(reference);
    }

    private sealed class CapturePolicy : IRegistryDocumentReferencePolicy
    {
        internal int Calls { get; private set; }

        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reference.IsAbsoluteUri || reference.Scheme != "https" || reference.Host != "documents.example")
            {
                throw new RegistryException(new("forbidden", "/", "The Document location is not authorized."));
            }

            Calls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AllowAllPolicy : IRegistryDocumentReferencePolicy
    {
        internal int Calls { get; private set; }

        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reference.IsAbsoluteUri)
            {
                throw new InvalidOperationException("The policy requires an absolute Document reference.");
            }

            Calls++;
            return ValueTask.CompletedTask;
        }
    }
}
