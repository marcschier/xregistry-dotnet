// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;

namespace XRegistry.Http.Tests;

public class XRegistryHttpClientTests
{
    [Test]
    [Arguments("binary", null)]
    [Arguments("collections", null)]
    [Arguments("epoch", "42")]
    [Arguments("setdefaultversionid", "v1")]
    [Arguments("specversion", "1.0-rc4")]
    [Arguments("sort", "name")]
    [Arguments("limit", "10")]
    [Arguments("cursor", "next")]
    public async Task KnownSingletonFlagsHaveOneLowercaseWireForm(string name, string? value)
    {
        using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var transport = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(new Uri("https://registry.example/"), transport);
        using var response = await client.SendAsync(HttpMethod.Get, query:
            [new(name, value), new("ignore", null), new("ignore", "epoch"), new("Vendor", "a"), new("Vendor", "b")]);
        await Assert.That(handler.RequestUris.Single().Query).IsEqualTo("?" + name + (value is null ? "" : "=" + value) +
            "&ignore&ignore=epoch&Vendor=a&Vendor=b");
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, query:
            [new(name, value), new(name, value)])).Throws<ArgumentException>();
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, query:
            [new(name.ToUpperInvariant(), value)])).Throws<ArgumentException>();
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, query:
            [new(name, value is null ? "false" : null)])).Throws<ArgumentException>();
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, query:
            [new(name, "")])).Throws<ArgumentException>();
        await Assert.That(handler.RequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task RegistryPrefixAndOrderedRepeatedParametersArePreserved()
    {
        string? target = null;
        await using var app = await StartAsync(app => app.MapGet("/mount/dirs/d1$doc", (HttpContext context) =>
        {
            target = context.Request.Path + context.Request.QueryString;
            return Results.Text("""{"dirid":"d1","epoch":0}""", "application/json");
        }));
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/mount"), new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        using var response = await client.SendAsync(
            HttpMethod.Get, "/dirs/d1$doc",
            query: [new("filter", "a=1,2"), new("filter", "a=2"),
                new("sort", "rank=desc"), new("inline", null), new("empty", "")]);
        using var body = await response.ReadMetadataAsync();

        await Assert.That(target).IsEqualTo("/mount/dirs/d1$doc?filter=a%3D1%2C2&filter=a%3D2&sort=rank%3Ddesc&inline&empty=");
        await Assert.That(body.RootElement.GetProperty("dirid").GetString()).IsEqualTo("d1");
        await Assert.That(body.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task GroupedFiltersEscapeLiteralCommasAndKeepExpressionSeparators()
    {
        using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var transport = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(new Uri("https://registry.example/registry/"), transport,
            new() { MaxQueryParameters = 2, MaxUriLength = 128 });
        IReadOnlyList<IReadOnlyList<string>> groups = [["name=a,b", "description=x&y"], ["name=a%2Cb"]];
        using var response = await client.SendAsync(HttpMethod.Get, "teams", filterGroups: groups);
        using var conditional = await client.GetIfMatchAsync("teams", "\"rev\"", filterGroups: groups);
        const string expected = "?filter=name%3Da%2Cb,description%3Dx%26y&filter=name%3Da%252Cb";
        await Assert.That(handler.RequestUris[0].Query).IsEqualTo(expected);
        await Assert.That(handler.RequestUris[1].Query).IsEqualTo(expected);
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, "teams",
            query: [new("inline", null)], filterGroups: groups)).Throws<ArgumentException>();
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, "teams",
            query: [new("filter", "x=y")], filterGroups: [groups[0]])).Throws<ArgumentException>();
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, "teams",
            filterGroups: [[]])).Throws<ArgumentException>();
        await Assert.That(async () => await client.SendAsync(HttpMethod.Get, "teams",
            filterGroups: [["name=" + new string(',', 32)]])).Throws<ArgumentException>();
        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    public async Task RawDocumentBytesAndErrorResponsesRemainDistinct()
    {
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/registry/document", static () => Results.Bytes([0, 255, 13, 10], "application/octet-stream"));
            app.MapGet("/registry/rejection", static () =>
                Results.Text("""{"type":"urn:xregistry:bad_request","detail":"rejected"}""", "application/problem+json", statusCode: 400));
        });
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"), new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        using var document = await client.SendAsync(HttpMethod.Get, "document");
        using var destination = new MemoryStream();
        await document.CopyDocumentToAsync(destination);
        await Assert.That(Convert.ToHexString(destination.ToArray())).IsEqualTo("00FF0D0A");

        using var rejection = await client.SendAsync(HttpMethod.Get, "rejection");
        using var error = await rejection.ReadMetadataAsync();
        await Assert.That(rejection.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(error.RootElement.GetProperty("detail").GetString()).IsEqualTo("rejected");
    }

    [Test]
    [Arguments(null, null, null, false)]
    [Arguments(" \tA234-B432,C2424\t ", null, "A234-B432,C2424", false)]
    [Arguments(" \t ", null, null, true)]
    [Arguments("bad\u007fvalue", null, null, true)]
    [Arguments("same", "same", null, true)]
    [Arguments("A", "B", null, true)]
    public async Task TransactionIdPreservesOneOpaqueFieldWithoutConsumingTheProblem(
        string? first, string? second, string? expected, bool invalid)
    {
        using var handler = new CallbackHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"type":"urn:xregistry:bad_request","detail":"rejected"}""",
                    Encoding.UTF8, "application/problem+json")
            };
            if (first is not null) { response.Headers.TryAddWithoutValidation("XREGISTRY-txid", first); }
            if (second is not null) { response.Headers.TryAddWithoutValidation("xRegistry-txid", second); }
            return response;
        });
        using var transport = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(new Uri("https://registry.example/registry/"), transport);
        using var response = await client.SendAsync(HttpMethod.Get, "item");

        if (invalid) { await Assert.That(() => response.TransactionId).Throws<InvalidDataException>(); }
        else { await Assert.That(response.TransactionId).IsEqualTo(expected); }
        using var problem = await response.ReadMetadataAsync();
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(problem.RootElement.GetProperty("detail").GetString()).IsEqualTo("rejected");
    }

    [Test]
    [Arguments("\"retained\"", true)]
    [Arguments("\"changed\"", false)]
    public async Task StrongIfMatchGetUsesTheSelectedRepresentationWithoutRetry(string tag, bool satisfied)
    {
        var requests = new List<string>();
        await using var app = await StartAsync(app => app.MapGet("/registry/item$doc", (HttpContext http) =>
        {
            requests.Add(http.Request.Path + http.Request.QueryString + "|" + http.Request.Headers.IfMatch);
            return http.Request.Headers.IfMatch == "\"retained\""
                ? Results.Text("""{"state":"retained"}""", "application/json")
                : Results.StatusCode(412);
        }));
        using var client = new XRegistryHttpClient(new Uri(new Uri(app.Urls.Single()), "/registry/"),
            new() { AllowLoopbackHttp = true });
        using var response = await client.GetIfMatchAsync("item$doc", tag);
        await Assert.That(response.StatusCode).IsEqualTo(satisfied ? HttpStatusCode.OK : HttpStatusCode.PreconditionFailed);
        await Assert.That(requests.Single()).IsEqualTo("/registry/item$doc|" + tag);
        if (satisfied)
        {
            using var json = await response.ReadMetadataAsync();
            await Assert.That(json.RootElement.GetProperty("state").GetString()).IsEqualTo("retained");
        }
    }

    [Test]
    [Arguments("W/\"weak\"")]
    [Arguments("*")]
    [Arguments("\"one\", \"two\"")]
    [Arguments("unquoted")]
    public async Task StrongIfMatchGetRejectsUnsupportedValidatorsBeforeDispatch(string tag)
    {
        var authorizations = 0;
        using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var transport = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(new Uri("https://registry.example/registry/"), transport, new()
        {
            AuthorizationProvider = (_, _) =>
            {
                authorizations++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        });
        await Assert.That(async () =>
        {
            using var response = await client.GetIfMatchAsync("item", tag);
        }).Throws<ArgumentException>();
        await Assert.That(authorizations).IsEqualTo(0);
        await Assert.That(handler.RequestCount).IsEqualTo(0);
    }

    [Test]
    public async Task MutationIsSentExactlyOnceAndPresentEmptyBodyRemainsPresent()
    {
        var requests = 0;
        long? length = null;
        await using var app = await StartAsync(app => app.MapPut("/registry/item", (HttpContext context) =>
        {
            Interlocked.Increment(ref requests);
            length = context.Request.ContentLength;
            return Results.StatusCode(503);
        }));
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"), new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        using var response = await client.SendAsync(
            HttpMethod.Put, "item", ReadOnlyMemory<byte>.Empty, "application/octet-stream");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(length).IsEqualTo(0);
    }

    [Test]
    public async Task InjectedHttpClientPreservesCallerOwnedCredentialPipelineAndLifetime()
    {
        var handler = new CallbackHandler(request =>
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"value":42}""", Encoding.UTF8, "application/json"),
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, request.RequestUri)
            };
        });
        using var suppliedClient = new HttpClient(handler);
        var registryClient = XRegistryHttpClient.Create(
            new Uri("https://registry.example/registry/"), suppliedClient);

        using var response = await registryClient.SendAsync(HttpMethod.Get, "item");
        using var metadata = await response.ReadMetadataAsync();
        registryClient.Dispose();

        await Assert.That(metadata.RootElement.GetProperty("value").GetInt32()).IsEqualTo(42);
        await Assert.That(handler.RequestCount).IsEqualTo(1);
        await Assert.That(handler.RequestUris[0].AbsolutePath).IsEqualTo("/registry/item");
        await Assert.That(handler.IsDisposed).IsFalse();
        using var stillOwned = await suppliedClient.GetAsync("https://registry.example/still-owned");
        await Assert.That(handler.RequestCount).IsEqualTo(2);
        await Assert.That(handler.RequestUris[1].AbsolutePath).IsEqualTo("/still-owned");
    }

    [Test]
    [Arguments("http://127.1/registry/items?cursor=2")]
    [Arguments("http://2130706433/registry/items?cursor=2")]
    [Arguments("http://0x7f000001/registry/items?cursor=2")]
    [Arguments("http://0177.0.0.1/registry/items?cursor=2")]
    [Arguments("//127.1/registry/items?cursor=2")]
    [Arguments("//0x7f000001/registry/items?cursor=2")]
    public async Task ReinterpretedNumericLinkCannotDispatchOrRequestCredentials(string reference)
    {
        var credentials = 0;
        using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(
            new Uri("http://127.0.0.1/registry/"), suppliedClient, new()
            {
                AllowLoopbackHttp = true,
                AuthorizationProvider = (_, _) =>
                {
                    credentials++;
                    return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
                }
            });

        await Assert.That(async () =>
        {
            var linked = await client.GetLinkAsync(new Uri("http://127.0.0.1/registry/items"), reference);
            linked.Response.Dispose();
        }).Throws<InvalidDataException>();
        await Assert.That(handler.RequestCount).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://127.1/registry/items")]
    [Arguments("http://0x7f000001/registry/items")]
    public async Task ReinterpretedNumericLinkContextCannotDispatchOrRequestCredentials(string context)
    {
        var credentials = 0;
        using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(
            new Uri("http://127.0.0.1/registry/"), suppliedClient, new()
            {
                AllowLoopbackHttp = true,
                AuthorizationProvider = (_, _) =>
                {
                    credentials++;
                    return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
                }
            });

        await Assert.That(async () =>
        {
            var linked = await client.GetLinkAsync(new Uri(context), "?cursor=2");
            linked.Response.Dispose();
        }).Throws<ArgumentException>();
        await Assert.That(handler.RequestCount).IsEqualTo(0);
        await Assert.That(credentials).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://127.1/registry/items?cursor=2")]
    [Arguments("//127.1/registry/items?cursor=2")]
    public async Task ReinterpretedNumericNextLinkCannotDispatchASecondPage(string reference)
    {
        var credentials = 0;
        using var handler = new CallbackHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"one":{}}""", Encoding.UTF8, "application/json")
            };
            response.Headers.TryAddWithoutValidation("Link", $"<{reference}>;rel=next");
            return response;
        });
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(
            new Uri("http://127.0.0.1/registry/"), suppliedClient, new()
            {
                AllowLoopbackHttp = true,
                AuthorizationProvider = (_, _) =>
                {
                    credentials++;
                    return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
                }
            });
        var yielded = 0;

        await Assert.That(async () =>
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("items"))
            {
                yielded++;
            }
        }).Throws<InvalidDataException>();
        await Assert.That(handler.RequestCount).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
        await Assert.That(yielded).IsEqualTo(0);
    }

    [Test]
    [Arguments("request")]
    [Arguments("response")]
    public async Task InjectedPipelineCannotReportAReinterpretedNumericDestination(string changed)
    {
        var credentials = 0;
        using var handler = new CallbackHandler(request =>
        {
            var numeric = new Uri("http://127.1/registry/items");
            if (changed == "request")
            {
                request.RequestUri = numeric;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(HttpMethod.Get, numeric)
            };
        });
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(
            new Uri("http://127.0.0.1/registry/"), suppliedClient, new()
            {
                AllowLoopbackHttp = true,
                AuthorizationProvider = (_, _) =>
                {
                    credentials++;
                    return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
                }
            });

        await Assert.That(async () =>
        {
            using var response = await client.SendAsync(HttpMethod.Get, "items");
        }).Throws<InvalidDataException>();
        await Assert.That(handler.RequestCount).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
    }

    [Test]
    [Arguments("http://127.0.0.1/registry/", "http://127.0.0.1/registry/items?cursor=2", true)]
    [Arguments("http://127.0.0.1/registry/", "//127.0.0.1/registry/items?cursor=2", true)]
    [Arguments("http://127.0.0.1/registry/", "?cursor=2", true)]
    [Arguments("https://127.1.example/registry/", "https://127.1.example/registry/items?cursor=2", false)]
    public async Task CanonicalIpv4AndNumericLookingDnsLinksRemainUsable(
        string root, string reference, bool loopback)
    {
        var credentials = 0;
        using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(new Uri(root), suppliedClient, new()
        {
            AllowLoopbackHttp = loopback,
            AuthorizationProvider = (_, _) =>
            {
                credentials++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        });

        var linked = await client.GetLinkAsync(new Uri(new Uri(root), "items"), reference);
        using var response = linked.Response;
        await Assert.That(linked.RequestUri.IdnHost).IsEqualTo(new Uri(root).IdnHost);
        await Assert.That(linked.RequestUri.Query).IsEqualTo("?cursor=2");
        await Assert.That(handler.RequestCount).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
    }

    [Test]
    [Arguments("pagination")]
    [Arguments("registry-discovery")]
    [Arguments("host-discovery")]
    public async Task InjectedClientNeverAuthorizesOrDispatchesAnUnscopedRequestForAScopedOrigin(string operation)
    {
        var configured = new Uri("https://[fd00::1%253]/registry/");
        var credentialTargets = new List<Uri>();
        var handler = new CallbackHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"registries":[]}""", Encoding.UTF8, "application/json"),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, request.RequestUri)
        });
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(configured, suppliedClient, new()
        {
            AllowPrivateOrigin = true,
            AuthorizationProvider = (uri, _) =>
            {
                credentialTargets.Add(uri);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        });

        var rejected = false;
        try
        {
            if (operation == "pagination")
            {
                await foreach (var _ in client.ReadCollectionPagesAsync("items")) { }
            }
            else
            {
                await client.DiscoverAsync(operation == "registry-discovery"
                    ? RegistryDiscoveryLocation.Registry : RegistryDiscoveryLocation.Host);
            }
        }
        catch (ArgumentException)
        {
            rejected = true;
        }

        if (rejected)
        {
            await Assert.That(handler.RequestCount).IsEqualTo(0);
            await Assert.That(credentialTargets).IsEmpty();
        }
        else
        {
            await Assert.That(handler.RequestCount).IsEqualTo(1);
            await Assert.That(credentialTargets.Count).IsEqualTo(1);
            await Assert.That(handler.RequestUris[0].IdnHost).IsEqualTo(configured.IdnHost);
            await Assert.That(handler.RequestUris[0].Scheme).IsEqualTo(configured.Scheme);
            await Assert.That(handler.RequestUris[0].Port).IsEqualTo(configured.Port);
            await Assert.That(credentialTargets[0].IdnHost).IsEqualTo(configured.IdnHost);
            await Assert.That(credentialTargets[0].GetComponents(
                    UriComponents.SerializationInfoString, UriFormat.UriEscaped))
                .IsEqualTo(handler.RequestUris[0].GetComponents(
                    UriComponents.SerializationInfoString, UriFormat.UriEscaped));
        }
    }

    [Test]
    public async Task InjectedHttpClientFactoryDoesNotBreakTheExistingOptionsOverload()
    {
        using var client = new XRegistryHttpClient(
            new Uri("https://registry.example/registry/"), (XRegistryHttpClientOptions?)null);
        await Assert.That(client.Root.AbsoluteUri).IsEqualTo("https://registry.example/registry/");
    }

    [Test]
    public async Task InjectedHttpClientRedirectIsRejectedAndItsResponseIsDisposed()
    {
        var handler = new CallbackHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"value":42}""", Encoding.UTF8, "application/json"),
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://foreign.example/registry/item")
        });
        using var suppliedClient = new HttpClient(handler);
        using var registryClient = XRegistryHttpClient.Create(
            new Uri("https://registry.example/registry/"), suppliedClient);

        await Assert.That(async () =>
        {
            using var response = await registryClient.SendAsync(HttpMethod.Put, "item",
                ReadOnlyMemory<byte>.Empty, "application/json");
        }).Throws<InvalidDataException>();

        await Assert.That(handler.RequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task InjectedHttpClientRejectsAReportedDestinationWithUserInfo()
    {
        var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get,
                "https://user@registry.example/registry/item")
        });
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(
            new Uri("https://registry.example/registry/"), suppliedClient);

        await Assert.That(async () =>
        {
            using var response = await client.SendAsync(HttpMethod.Get, "item");
        }).Throws<InvalidDataException>();
        await Assert.That(handler.RequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task InjectedHttpClientRejectsAChangedRequestEvenWithoutAReportedFinalUri()
    {
        var handler = new CallbackHandler(request =>
        {
            request.RequestUri = new Uri("https://other.example/registry/item");
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var suppliedClient = new HttpClient(handler);
        using var client = XRegistryHttpClient.Create(
            new Uri("https://registry.example/registry/"), suppliedClient);

        await Assert.That(async () =>
        {
            using var response = await client.SendAsync(HttpMethod.Get, "item");
        }).Throws<InvalidDataException>();
        await Assert.That(handler.RequestCount).IsEqualTo(1);
    }

    [Test]
    public async Task InjectedHttpClientRejectsDefaultRegistryHeadersBeforeDispatch()
    {
        foreach (string header in new[] { "Host", "xRegistry-epoch", "If-Match" })
        {
            using var handler = new CallbackHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
            using var suppliedClient = new HttpClient(handler);
            suppliedClient.DefaultRequestHeaders.TryAddWithoutValidation(header, "injected");

            await Assert.That(() => XRegistryHttpClient.Create(
                new Uri("https://registry.example/registry/"), suppliedClient)).Throws<ArgumentException>();
            await Assert.That(handler.RequestCount).IsZero();
        }
    }

    [Test]
    [Arguments("../outside")]
    [Arguments("%2e%2e/outside")]
    [Arguments("/%2Foutside")]
    [Arguments("//outside")]
    [Arguments("https://foreign.invalid/")]
    [Arguments("item?filter=evil")]
    [Arguments("item#fragment")]
    [Arguments("item\\outside")]
    [Arguments("item/%")]
    public async Task UnsafeRequestTargetsAreRejectedBeforeNetwork(string path)
    {
        using var client = new XRegistryHttpClient(new Uri("https://registry.example/mount/"));

        await Assert.That(async () =>
        {
            using var response = await client.SendAsync(HttpMethod.Get, path);
        }).Throws<ArgumentException>();
    }

    [Test]
    public async Task MetadataAndDocumentLimitsRejectActualExtraBytes()
    {
        await using var app = await StartAsync(app => app.MapGet("/registry/item",
            static () => Results.Text("""{"value":42}""", "application/json")));
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"),
            new XRegistryHttpClientOptions { AllowLoopbackHttp = true, MaxMetadataBytes = 11, MaxDocumentBytes = 11 });
        using var response = await client.SendAsync(HttpMethod.Get, "item");
        await Assert.That(async () =>
        {
            using var body = await response.ReadMetadataAsync();
        }).Throws<InvalidDataException>();

        using var second = await client.SendAsync(HttpMethod.Get, "item");
        using var destination = new MemoryStream();
        await Assert.That(async () => await second.CopyDocumentToAsync(destination)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task RepeatedResponseBodyConsumptionIsRejected()
    {
        await using var app = await StartAsync(app => app.MapGet("/registry/item", static () => Results.Text("{}")));
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"), new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        using var response = await client.SendAsync(HttpMethod.Get, "item");
        using var first = await response.ReadMetadataAsync();

        await Assert.That(async () =>
        {
            using var second = await response.ReadMetadataAsync();
        }).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task AuthorizationRunsOnlyForValidatedRequestsAndNeverRetriesAChallenge()
    {
        var credentialRequests = 0;
        var receivedRequests = 0;
        string? authorization = null;
        await using var app = await StartAsync(app => app.MapGet("/registry/item", (HttpContext context) =>
        {
            Interlocked.Increment(ref receivedRequests);
            authorization = context.Request.Headers.Authorization.ToString();
            context.Response.Headers.WWWAuthenticate = "Bearer";
            return Results.StatusCode(401);
        }));
        var root = new Uri(new Uri(app.Urls.Single()), "/registry/");
        using var client = new XRegistryHttpClient(root, new XRegistryHttpClientOptions
        {
            AllowLoopbackHttp = true,
            AuthorizationProvider = (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (uri.AbsolutePath != "/registry/item")
                {
                    throw new InvalidOperationException("The provider received an unexpected target.");
                }

                Interlocked.Increment(ref credentialRequests);
                return ValueTask.FromResult<AuthenticationHeaderValue?>(new("Bearer", "fixture-only"));
            }
        });

        await Assert.That(async () =>
        {
            using var invalid = await client.SendAsync(HttpMethod.Get, "../outside");
        }).Throws<ArgumentException>();
        await Assert.That(credentialRequests).IsEqualTo(0);
        using var response = await client.SendAsync(HttpMethod.Get, "item");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(authorization).IsEqualTo("Bearer fixture-only");
        await Assert.That(credentialRequests).IsEqualTo(1);
        await Assert.That(receivedRequests).IsEqualTo(1);
    }

    [Test]
    public async Task OriginalDeadlineRemainsActiveAfterHeadersArrive()
    {
        await using var app = await StartAsync(app => app.MapGet("/registry/slow", static async (HttpContext context) =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.StartAsync();
            await context.Response.WriteAsync("{", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
                await context.Response.WriteAsync("}", context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                // The test deliberately cancels body consumption after receiving headers.
            }
        }));
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"),
            new XRegistryHttpClientOptions
            {
                AllowLoopbackHttp = true,
                RequestTimeout = TimeSpan.FromSeconds(2)
            });
        using var response = await client.SendAsync(HttpMethod.Get, "slow");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(async () =>
        {
            using var metadata = await response.ReadMetadataAsync();
        }).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task InvalidLimitsAndDisposedClientsFailBeforeDispatch()
    {
        var root = new Uri("https://example.invalid/");
        await Assert.That(() => new XRegistryHttpClient(root,
            new XRegistryHttpClientOptions { MaxMetadataBytes = 0 })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new XRegistryHttpClient(root,
            new XRegistryHttpClientOptions { MaxJsonDepth = 257 })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new XRegistryHttpClient(root,
            new XRegistryHttpClientOptions { MaxDocumentBytes = -1 })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new XRegistryHttpClient(root,
            new XRegistryHttpClientOptions { RequestTimeout = Timeout.InfiniteTimeSpan }))
            .Throws<ArgumentOutOfRangeException>();

        using var client = new XRegistryHttpClient(root);
        client.Dispose();
        await Assert.That(async () =>
        {
            using var response = await client.SendAsync(HttpMethod.Get);
        }).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task DisposingAResponseCancelsAnActiveDestinationWrite()
    {
        await using var app = await StartAsync(app => app.MapGet("/registry/item",
            static () => Results.Bytes([1, 2, 3], "application/octet-stream")));
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"),
            new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        using var response = await client.SendAsync(HttpMethod.Get, "item");
        using var destination = new CancellationAwareDestination();
        var copy = response.CopyDocumentToAsync(destination).AsTask();
        await destination.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        response.Dispose();

        await Assert.That(async () => await copy.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task StreamingUploadPreservesExactBytesAndCallerStreamOwnership()
    {
        string? received = null;
        var requests = 0;
        await using var app = await StartAsync(app => app.MapPut("/registry/document", async (HttpContext context) =>
        {
            requests++;
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            received = Convert.ToHexString(body.ToArray());
            return Results.StatusCode(201);
        }));
        using var source = new MemoryStream([0, 255, 13, 10, 1]);
        using var client = new XRegistryHttpClient(
            new Uri(new Uri(app.Urls.Single()), "/registry/"),
            new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        using var response = await client.SendDocumentAsync(HttpMethod.Put, "document", source, "application/octet-stream");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(received).IsEqualTo("00FF0D0A01");
        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(source.CanRead).IsTrue();
    }

    [Test]
    public async Task OversizedSeekableUploadsAreRejectedBeforeCredentialsOrDispatch()
    {
        var credentials = 0;
        using var source = new MemoryStream([1, 2, 3, 4]);
        using var client = new XRegistryHttpClient(new Uri("https://example.invalid/"), new()
        {
            MaxDocumentBytes = 3,
            AuthorizationProvider = (_, _) =>
            {
                credentials++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        });
        await Assert.That(async () =>
        {
            using var response = await client.SendDocumentAsync(HttpMethod.Put, "document", source, "application/octet-stream");
        }).Throws<ArgumentException>();
        await Assert.That(credentials).IsEqualTo(0);
        await Assert.That(source.Position).IsEqualTo(0L);
        await Assert.That(source.CanRead).IsTrue();
    }

    [Test]
    [Arguments(false, "application/*")]
    [Arguments(true, "application/*")]
    [Arguments(false, "application/json; charset=utf-8; CHARSET=utf-16")]
    [Arguments(true, "application/json; charset=utf-8; CHARSET=utf-16")]
    [Arguments(false, "application/json; profile=\"caf\u00e9\"")]
    [Arguments(true, "application/json; profile=\"caf\u00e9\"")]
    public async Task InvalidContentTypeRejectsBufferedAndStreamedWritesBeforeCredentials(bool streamed, string contentType)
    {
        var credentials = 0;
        byte[] bytes = [1, 2, 3];
        using var source = new MemoryStream(bytes);
        using var client = new XRegistryHttpClient(new Uri("https://example.invalid/"), new()
        {
            AuthorizationProvider = (_, _) =>
            {
                credentials++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        });
        await Assert.That(async () =>
        {
            using var response = streamed
                ? await client.SendDocumentAsync(HttpMethod.Put, "document", source, contentType)
                : await client.SendAsync(HttpMethod.Put, "document", bytes, contentType);
        }).Throws<FormatException>();
        await Assert.That(credentials).IsEqualTo(0);
        await Assert.That(source.Position).IsEqualTo(0L);
    }

    internal static async Task<WebApplication> StartAsync(Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var started = false;
        try
        {
            configure(app);
            await app.StartAsync();
            started = true;
            return app;
        }
        finally
        {
            if (!started)
            {
                await app.DisposeAsync();
            }
        }
    }

    private sealed class CallbackHandler(Func<HttpRequestMessage, HttpResponseMessage> callback) : HttpMessageHandler
    {
        internal int RequestCount { get; private set; }
        internal bool IsDisposed { get; private set; }
        internal List<Uri> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestCount++;
            RequestUris.Add(request.RequestUri!);
            return Task.FromResult(callback(request));
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class CancellationAwareDestination : Stream
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
