// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;

namespace XRegistry.Http.Tests;

public class RegistryPaginationTests
{
    [Test]
    [Arguments("relative")]
    [Arguments("root")]
    [Arguments("absolute")]
    [Arguments("network")]
    public async Task EscapedPathAndCursorSurviveEachValidReferenceForm(string form)
    {
        var targets = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/{**path}", (HttpContext context) =>
            {
                targets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget!);
                if (targets.Count == 1)
                {
                    var reference = form switch
                    {
                        "relative" => "pages/./%41?token=%61",
                        "root" => "/registry/pages/%41?token=%61",
                        "absolute" => $"http://{context.Request.Host}/registry/pages/%41?token=%61",
                        _ => $"//{context.Request.Host}/registry/pages/%41?token=%61"
                    };
                    context.Response.Headers.Link = $"<{reference}>;rel=next;count=3";
                }
                else if (targets.Count == 2)
                {
                    context.Response.Headers.Link = "<../%42?token=%62>;rel=next;count=3";
                }

                return Results.Text(targets.Count switch
                {
                    1 => """{"a":{}}""",
                    2 => """{"b":{}}""",
                    _ => """{"c":{}}"""
                }, "application/json");
            }));
        using var client = Client(app);
        var pages = await CollectAsync(client);

        await Assert.That(pages.Count).IsEqualTo(3);
        await Assert.That(targets[1]).IsEqualTo("/registry/pages/%41?token=%61");
        await Assert.That(targets[2]).IsEqualTo("/registry/%42?token=%62");
        await Assert.That(pages[2].Records.GetProperty("c").ValueKind).IsEqualTo(System.Text.Json.JsonValueKind.Object);
    }

    [Test]
    public async Task ContinuationsPreserveOpaqueQueryWithoutReapplyingInitialFlags()
    {
        var targets = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                targets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget!);
                if (targets.Count == 1)
                {
                    context.Response.Headers.Link =
                        """<?cursor=a%2fb&same=%41+%2B&empty=&flag>; title="first, \"part\""; rel="next"; count=2, </registry/>;rel=xregistry-root""";
                    return Results.Text("""{"one":{"epoch":184467440737095516160}}""", "application/json");
                }

                return Results.Text("""{"two":{"label":"second"}}""", "application/json");
            }));
        using var client = Client(app);
        var pages = new List<RegistryCollectionPage>();
        await foreach (var page in client.ReadCollectionPagesAsync(
            "items", [new("limit", "1")], filterGroups: [["a=1", "name=x,y"], ["b=2"]]))
        {
            pages.Add(page);
        }

        await Assert.That(targets.Count).IsEqualTo(2);
        await Assert.That(targets[0]).IsEqualTo("/registry/items?limit=1&filter=a%3D1,name%3Dx%2Cy&filter=b%3D2");
        await Assert.That(targets[1]).IsEqualTo("/registry/items?cursor=a%2fb&same=%41+%2B&empty=&flag");
        await Assert.That(pages[0].Records.GetProperty("one").GetProperty("epoch").GetRawText())
            .IsEqualTo("184467440737095516160");
        await Assert.That(pages[1].Records.GetProperty("two").GetProperty("label").GetString()).IsEqualTo("second");
        await Assert.That(pages[0].Links[0].Parameters["title"]).IsEqualTo("first, \"part\"");
        await Assert.That(pages[1].TotalCount).IsEqualTo((ulong?)2);
        client.Dispose();
        await Assert.That(pages[0].Records.GetProperty("one").GetProperty("epoch").GetRawText())
            .IsEqualTo("184467440737095516160");
    }

    [Test]
    public async Task PaginationFollowsLinksAroundEmptyListElements()
    {
        var targets = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                targets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget!);
                context.Response.Headers.Link = targets.Count == 1
                    ? ", , <?cursor=%61>;rel=next;count=2,,"
                    : ",, <?cursor=%61>;rel=self;count=2,";
                return Results.Text(targets.Count == 1 ? """{"one":{}}""" : """{"two":{}}""", "application/json");
            }));
        using var client = Client(app);

        var pages = await CollectAsync(client);

        await Assert.That(string.Join('|', targets)).IsEqualTo("/registry/items|/registry/items?cursor=%61");
        await Assert.That(pages.Count).IsEqualTo(2);
        await Assert.That(pages[0].Records.EnumerateObject().Single().Name).IsEqualTo("one");
        await Assert.That(pages[1].Records.EnumerateObject().Single().Name).IsEqualTo("two");
        await Assert.That(pages[1].TotalCount).IsEqualTo((ulong?)2);
    }

    [Test]
    [Arguments(200, 203)]
    [Arguments(201, 202)]
    [Arguments(299, 200)]
    public async Task SuccessfulPageStatusesAcceptValidCollectionBodies(int firstStatus, int nextStatus)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next;count=2";
                }

                return Results.Text(requests == 1 ? """{"one":{}}""" : """{"two":{}}""",
                    "application/json", statusCode: requests == 1 ? firstStatus : nextStatus);
            }));
        using var client = Client(app);

        var pages = await CollectAsync(client);

        await Assert.That(requests).IsEqualTo(2);
        await Assert.That(pages.Count).IsEqualTo(2);
        await Assert.That(pages[0].Records.EnumerateObject().Single().Name).IsEqualTo("one");
        await Assert.That(pages[1].Records.EnumerateObject().Single().Name).IsEqualTo("two");
        await Assert.That(pages[1].TotalCount).IsEqualTo((ulong?)2);
    }

    [Test]
    [Arguments(206, false, false)]
    [Arguments(206, true, true)]
    [Arguments(200, true, true)]
    public async Task PartialCollectionResponsesAreNotYieldedOrFollowed(int status, bool range, bool later)
    {
        var requests = 0;
        var yielded = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                var partial = !later || requests == 2;
                context.Response.Headers.Link = partial ? "<?page=3>;rel=next" : "<?page=2>;rel=next";
                if (partial && range) { context.Response.Headers.ContentRange = "bytes 0-9/30"; }
                return Results.Text(partial ? """{"two":{}}""" : """{"one":{}}""",
                    "application/json", statusCode: partial ? status : 200);
            }));
        using var client = Client(app);
        var exception = await Assert.That(async () =>
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("/items"))
            {
                yielded++;
            }
        }).Throws<InvalidDataException>();
        await Assert.That(exception!.Message).Contains("byte-range");
        await Assert.That(yielded).IsEqualTo(later ? 1 : 0);
        await Assert.That(requests).IsEqualTo(later ? 2 : 1);
    }

    [Test]
    [Arguments(false, "fields")]
    [Arguments(true, "fields")]
    [Arguments(true, "combined")]
    [Arguments(true, "parameters")]
    [Arguments(true, "wildcard")]
    public async Task AmbiguousPageMediaTypeDoesNotYieldOrFollowThePage(bool later, string shape)
    {
        var requests = 0;
        var yielded = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", async (HttpContext context) =>
            {
                requests++;
                var invalid = !later || requests > 1;
                context.Response.Headers.Link = invalid ? "<?page=3>;rel=next" : "<?page=2>;rel=next";
                context.Response.Headers.ContentType = !invalid ? "application/json; charset=utf-8; profile=\"one,two\"" :
                    shape switch
                    {
                        "combined" => "application/json, text/plain",
                        "parameters" => "application/json; charset=utf-8; CHARSET=utf-16",
                        "wildcard" => "application/*",
                        _ => new Microsoft.Extensions.Primitives.StringValues(["application/json", "text/plain"])
                    };
                await context.Response.WriteAsync(invalid ? """{"second":{}}""" : """{"first":{}}""");
            }));
        using var client = Client(app);
        var failure = await Assert.That(async () =>
        {
            await foreach (var page in client.ReadCollectionPagesAsync("/items"))
            {
                yielded.Add(page.Records.EnumerateObject().Single().Name);
            }
        }).Throws<InvalidDataException>();
        await Assert.That(failure!.Message).Contains("Content-Type");
        await Assert.That(yielded.SequenceEqual(later ? ["first"] : Array.Empty<string>())).IsTrue();
        await Assert.That(requests).IsEqualTo(later ? 2 : 1);
    }

    [Test]
    public async Task SuccessWithoutACollectionBodyDoesNotInventAnEmptyPage()
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext _) =>
            {
                requests++;
                return Results.NoContent();
            }));
        using var client = Client(app);
        RegistryException? failure = null;
        try
        {
            await CollectAsync(client);
        }
        catch (RegistryException exception)
        {
            failure = exception;
        }

        await Assert.That(failure?.Diagnostic.Code).IsEqualTo("invalid_json");
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    public async Task SuccessfulNonObjectBodyIsRejected()
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", static () =>
                Results.Text("[]", "application/json", statusCode: 206)));
        using var client = Client(app);

        await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task ExplicitLinksNavigateLastPreviousAndFirstWithoutCopyingInitialFlags()
    {
        var targets = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                targets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget!);
                var cursor = context.Request.Query["page"].ToString();
                context.Response.Headers.Link = cursor switch
                {
                    "" => "<?page=second%2F2>;rel=next;count=3, <?page=last%2F3&literal=%41+%2B>;rel=last;count=3",
                    "last/3" => "<?page=second%2F2>;rel=prev;count=3, <?page=first%2F1>;rel=first;count=3",
                    "second/2" => "<?page=first%2F1>;rel=first;count=3, <?page=last%2F3>;rel=next;count=3",
                    "first/1" => "<?page=second%2F2>;rel=next;count=3",
                    _ => throw new InvalidOperationException("The client sent an unexpected continuation.")
                };
                return Results.Text(cursor switch
                {
                    "" or "first/1" => """{"a":{}}""",
                    "second/2" => """{"b":{}}""",
                    _ => """{"c":{}}"""
                }, "application/json");
            }));
        using var client = Client(app);
        using var first = await client.SendAsync(HttpMethod.Get, "items",
            query: [new("limit", "1"), new("filter", "x=1")]);
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var firstBody = await first.ReadMetadataAsync();
        await Assert.That(firstBody.RootElement.EnumerateObject().Single().Name).IsEqualTo("a");

        var initialUri = new Uri(client.Root, "items?limit=1&filter=x%3D1");
        var lastLink = RegistryHttpLink.Parse(first.Headers.GetValues("Link")).Single(link => link.HasRelation("last"));
        var last = await client.GetLinkAsync(initialUri, lastLink.Reference);
        using var lastResponse = last.Response;
        await Assert.That(lastResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(last.RequestUri.PathAndQuery).IsEqualTo("/registry/items?page=last%2F3&literal=%41+%2B");
        using var lastBody = await lastResponse.ReadMetadataAsync();
        await Assert.That(lastBody.RootElement.EnumerateObject().Single().Name).IsEqualTo("c");

        var previousLink = RegistryHttpLink.Parse(lastResponse.Headers.GetValues("Link")).Single(link => link.HasRelation("prev"));
        var previous = await client.GetLinkAsync(last.RequestUri, previousLink.Reference);
        using var previousResponse = previous.Response;
        await Assert.That(previousResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var previousBody = await previousResponse.ReadMetadataAsync();
        await Assert.That(previousBody.RootElement.EnumerateObject().Single().Name).IsEqualTo("b");

        var firstLink = RegistryHttpLink.Parse(previousResponse.Headers.GetValues("Link")).Single(link => link.HasRelation("first"));
        var replay = await client.GetLinkAsync(previous.RequestUri, firstLink.Reference);
        using var replayResponse = replay.Response;
        await Assert.That(replayResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var replayBody = await replayResponse.ReadMetadataAsync();
        await Assert.That(replayBody.RootElement.EnumerateObject().Single().Name).IsEqualTo("a");
        await Assert.That(string.Join('|', targets)).IsEqualTo(
            "/registry/items?limit=1&filter=x%3D1|/registry/items?page=last%2F3&literal=%41+%2B|" +
            "/registry/items?page=second%2F2|/registry/items?page=first%2F1");
    }

    [Test]
    public async Task SelfLinkCountsAreReadAcrossPagesWithoutFollowingSelfLinks()
    {
        var targets = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                targets.Add(context.Request.QueryString.Value ?? "");
                context.Response.Headers.Link = targets.Count == 1
                    ? "<?page=1>;rel=SeLf;count=2, <?page=2>;rel=next"
                    : "<?page=2>;rel=self;count=2";
                return Results.Text(targets.Count == 1 ? """{"one":{}}""" : """{"two":{}}""", "application/json");
            }));
        using var client = Client(app);

        var pages = await CollectAsync(client);

        await Assert.That(string.Join('|', targets)).IsEqualTo("|?page=2");
        await Assert.That(pages.Count).IsEqualTo(2);
        await Assert.That(pages[0].TotalCount).IsEqualTo((ulong?)2);
        await Assert.That(pages[1].TotalCount).IsEqualTo((ulong?)2);
        await Assert.That(pages[0].Records.EnumerateObject().Single().Name).IsEqualTo("one");
        await Assert.That(pages[1].Records.EnumerateObject().Single().Name).IsEqualTo("two");
    }

    [Test]
    [Arguments("""{}""", 0UL)]
    [Arguments("""{"one":{}}""", 1UL)]
    [Arguments("""{"one":{}}""", 1UL, "001")]
    public async Task SelfLinkCountsAreAvailableForSinglePageResults(string body, ulong count, string? duplicate = null)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = $"<>;rel=self;count={count.ToString(CultureInfo.InvariantCulture)}" +
                    (duplicate is null ? "" : ";COUNT=" + duplicate);
                return Results.Text(body, "application/json");
            }));
        using var client = Client(app);

        var pages = await CollectAsync(client);

        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(pages.Single().TotalCount).IsEqualTo((ulong?)count);
        await Assert.That(pages[0].Records.EnumerateObject().Count()).IsEqualTo((int)count);
    }

    [Test]
    [Arguments("invalid", 1)]
    [Arguments("conflicting", 1)]
    [Arguments("conflicting-parameter", 1)]
    [Arguments("invalid-parameter", 1)]
    [Arguments("unvalued-parameter", 1)]
    [Arguments("changing", 2)]
    [Arguments("under", 1)]
    [Arguments("over", 2)]
    public async Task InvalidOrConflictingSelfCountsStopPagination(string failure, int expectedRequests)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = requests == 1
                    ? failure switch
                    {
                        "invalid" => "<?page=1>;rel=self;count=invalid, <?page=2>;rel=next",
                        "conflicting" => "<?page=1>;rel=self;count=2, <?page=2>;rel=next;count=3",
                        "conflicting-parameter" => "<?page=1>;rel=self;count=2;COUNT=3, <?page=2>;rel=next",
                        "invalid-parameter" => "<?page=1>;rel=self;count=2;count=invalid, <?page=2>;rel=next",
                        "unvalued-parameter" => "<?page=1>;rel=self;count, <?page=2>;rel=next",
                        "under" => "<?page=1>;rel=self;count=1, <?page=2>;rel=next",
                        "over" => "<?page=1>;rel=self;count=3, <?page=2>;rel=next",
                        _ => "<?page=1>;rel=self;count=2, <?page=2>;rel=next"
                    }
                    : failure == "changing"
                        ? "<?page=2>;rel=self;count=3"
                        : "";
                return Results.Text(requests == 1 ? """{"one":{}}""" : """{"two":{}}""", "application/json");
            }));
        using var client = Client(app);
        var yielded = 0;

        await Assert.That(async () =>
        {
            await foreach (var page in client.ReadCollectionPagesAsync("items"))
            {
                _ = page;
                yielded++;
            }
        }).Throws<InvalidDataException>();

        await Assert.That(requests).IsEqualTo(expectedRequests);
        await Assert.That(yielded).IsEqualTo(expectedRequests - 1);
    }

    [Test]
    public async Task UnusedAnchoredSelfLinksRemainOpaque()
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = """<?page=1>;rel=self;anchor="/another-context" """;
                return Results.Text("{}", "application/json");
            }));
        using var client = Client(app);

        var pages = await CollectAsync(client);

        await Assert.That(pages.Single().TotalCount).IsNull();
        await Assert.That(pages[0].Links.Single().HasRelation("self")).IsTrue();
    }

    [Test]
    [Arguments("http://other.invalid/registry/items")]
    [Arguments("//other.invalid/registry/items")]
    [Arguments("/outside")]
    [Arguments("../../outside")]
    [Arguments("/registry-other/items")]
    [Arguments("/registry/%2Foutside")]
    [Arguments("/registry/%5coutside")]
    [Arguments("/registry/%00")]
    [Arguments("?cursor=%ZZ")]
    [Arguments("?cursor=ok#fragment")]
    [Arguments("https://name@other.invalid/registry/items")]
    [Arguments("http://@127.0.0.1:{port}/registry/items")]
    [Arguments("//@127.0.0.1:{port}/registry/items")]
    public async Task UnsafeContinuationFailsBeforeCredentialsOrAnotherRequest(string target)
    {
        var requests = 0;
        var credentials = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                var location = target.Replace("{port}", context.Connection.LocalPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.Ordinal);
                context.Response.Headers.Link = $"<{location}>;rel=next";
                return Results.Text("""{"one":{}}""", "application/json");
            }));
        using var client = Client(app, new()
        {
            AllowLoopbackHttp = true,
            AuthorizationProvider = (_, _) =>
            {
                credentials++;
                return ValueTask.FromResult<AuthenticationHeaderValue?>(null);
            }
        });

        await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(credentials).IsEqualTo(1);
    }

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("18446744073709551616")]
    [Arguments("+1")]
    [Arguments("1\0")]
    [Arguments("")]
    public async Task InvalidInitialLimitFailsWithoutNetwork(string value)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app => app.MapGet("/registry/items", () =>
        {
            requests++;
            return Results.Text("""{"one":{}}""", "application/json");
        }));
        using var client = Client(app);
        await Assert.That(async () =>
        {
            await foreach (var page in client.ReadCollectionPagesAsync("items", [new("limit", value)]))
            {
                _ = page;
            }
        }).Throws<ArgumentException>();
        await Assert.That(requests).IsEqualTo(0);
    }

    [Test]
    [Arguments("1")]
    [Arguments("18446744073709551615")]
    public async Task InitialLimitAcceptsBothUInt64EndpointsWithoutChangingTheWireValue(string value)
    {
        var targets = new List<string>();
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                targets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget!);
                return Results.Text("""{"one":{}}""", "application/json");
            }));
        using var client = Client(app);
        var pages = new List<RegistryCollectionPage>();
        await foreach (var page in client.ReadCollectionPagesAsync("items", [new("limit", value)]))
        {
            pages.Add(page);
        }

        await Assert.That(targets.Single()).IsEqualTo("/registry/items?limit=" + value);
        await Assert.That(pages.Count).IsEqualTo(1);
        await Assert.That(pages[0].Records.EnumerateObject().Single().Name).IsEqualTo("one");
    }

    [Test]
    public async Task EmptyCollectionIsOneOwnedPageWithoutInventedCount()
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", static () => Results.Text("{}", "application/json")));
        using var client = Client(app);
        var pages = await CollectAsync(client, new() { MaxPages = 1, MaxRecords = 0, MaxTotalBytes = 2 });

        await Assert.That(pages.Count).IsEqualTo(1);
        await Assert.That(pages[0].Records.EnumerateObject().Count()).IsEqualTo(0);
        await Assert.That(pages[0].TotalCount).IsNull();
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task PageBudgetIncludesEmptyPagesAndStopsBeforeExcessDispatch(int budget, bool succeeds)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<?cursor=two>;rel=next";
                }

                return Results.Text("{}", "application/json");
            }));
        using var client = Client(app);
        if (succeeds)
        {
            var pages = await CollectAsync(client, new() { MaxPages = budget });
            await Assert.That(pages.Count).IsEqualTo(2);
        }
        else
        {
            await Assert.That(async () => await CollectAsync(client, new() { MaxPages = budget }))
                .Throws<InvalidDataException>();
        }

        await Assert.That(requests).IsEqualTo(budget);
    }

    [Test]
    [Arguments(16L, 2UL, true)]
    [Arguments(15L, 2UL, false)]
    [Arguments(16L, 1UL, false)]
    public async Task CumulativeByteAndRecordLimitsAreExact(long bytes, ulong records, bool succeeds)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next;count=2";
                }

                return Results.Text(requests == 1 ? """{"a":{}}""" : """{"b":{}}""", "application/json");
            }));
        using var client = Client(app);
        var options = new RegistryPaginationOptions { MaxTotalBytes = bytes, MaxRecords = records };
        if (succeeds)
        {
            var pages = await CollectAsync(client, options);
            await Assert.That(pages.Count).IsEqualTo(2);
            await Assert.That(pages[1].TotalCount).IsEqualTo((ulong?)2);
        }
        else
        {
            await Assert.That(async () => await CollectAsync(client, options)).Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments(null, "limit=2", true)]
    [Arguments(null, "limit=3", false)]
    [Arguments("2", "limit=2", true)]
    [Arguments("2", "limit=3", false)]
    [Arguments(null, "limit=18446744073709551616", false)]
    [Arguments(null, "limit=2;LIMIT=3", false)]
    public async Task PaginationLimitsRemainConsistentAcrossLinksAndPages(
        string? requestedLimit, string secondParameters, bool accepted)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                var first = !context.Request.Query.ContainsKey("page");
                context.Response.Headers.Link = first
                    ? "<>;rel=self;limit=2, <?page=2>;rel=next"
                    : "<>;rel=self;" + secondParameters;
                return Results.Text(first ? """{"a":{}}""" : """{"b":{}}""", "application/json");
            }));
        using var client = Client(app);
        async Task<int> CountPages()
        {
            var pages = 0;
            await foreach (var _ in client.ReadCollectionPagesAsync("items",
                requestedLimit is null ? null : [new("limit", requestedLimit)]))
            {
                pages++;
            }
            return pages;
        }

        if (accepted)
        {
            await Assert.That(await CountPages()).IsEqualTo(2);
        }
        else
        {
            _ = await Assert.That(CountPages).Throws<InvalidDataException>();
        }
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task LimitFirstAdvertisedLaterMustBoundEarlierPageSizes(int limit, bool accepted)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                var first = !context.Request.Query.ContainsKey("page");
                context.Response.Headers.Link = first ? "<?page=2>;rel=next" : $"<>;rel=self;limit={limit}";
                return Results.Text(first ? """{"a":{},"b":{}}""" : """{"c":{}}""", "application/json");
            }));
        using var client = Client(app);
        var yielded = 0;
        async Task ReadAsync()
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("items")) { yielded++; }
        }

        if (accepted)
        {
            await ReadAsync();
        }
        else
        {
            var failure = await Assert.That(ReadAsync).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("advertised pagination limit");
        }
        await Assert.That(yielded).IsEqualTo(accepted ? 2 : 1);
    }

    [Test]
    [Arguments("<>;rel=self;offset=0;count=0", "{}")]
    [Arguments("<>;rel=self;offset=-1", """{"a":{}}""")]
    [Arguments("<>;rel=self;offset=0;OFFSET=1", """{"a":{}}""")]
    public async Task CollectionPagesRejectInvalidSelfOffsets(string field, string body)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = field;
                return Results.Text(body, "application/json");
            }));
        using var client = Client(app);
        _ = await Assert.That(async () => await CollectAsync(client, new())).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task EmptyContinuationPageCannotHaveAnAdvertisedOffset(bool incomingOffset, bool outgoingOffset)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next" + (incomingOffset ? ";offset=1" : "");
                }
                else if (requests == 2)
                {
                    context.Response.Headers.Link = "<?page=3>;rel=next" + (outgoingOffset ? ";offset=1" : "");
                }
                return Results.Text(requests switch
                {
                    1 => """{"one":{}}""",
                    2 => "{}",
                    _ => """{"two":{}}"""
                }, "application/json");
            }));
        using var client = Client(app);
        if (incomingOffset)
        {
            var error = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(error!.Message).Contains("empty collection page");
        }
        else
        {
            var pages = await CollectAsync(client);
            await Assert.That(pages.Count).IsEqualTo(3);
            await Assert.That(pages[1].Records.EnumerateObject().Any()).IsFalse();
        }
        await Assert.That(requests).IsEqualTo(incomingOffset ? 2 : 3);
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(false, 1)]
    [Arguments(true, 0)]
    [Arguments(true, 1)]
    public async Task InitialLimitAnchorsOffsetsEvenWhenTheFirstPageIsEmpty(bool advertiseOnSecondPage, int offset)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = advertiseOnSecondPage
                        ? "<?page=2>;rel=next" : $"<?page=2>;rel=next;offset={offset}";
                    return Results.Text("{}", "application/json");
                }
                if (advertiseOnSecondPage)
                {
                    context.Response.Headers.Link = $"<>;rel=self;offset={offset}";
                }
                return Results.Text("""{"one":{}}""", "application/json");
            }));
        using var client = Client(app);
        var pages = new List<RegistryCollectionPage>();
        async Task ReadAsync()
        {
            await foreach (var page in client.ReadCollectionPagesAsync("items", [new("limit", "1")]))
            {
                pages.Add(page);
            }
        }

        if (offset == 0)
        {
            await ReadAsync();
            await Assert.That(pages.Count).IsEqualTo(2);
            await Assert.That(pages[1].Records.TryGetProperty("one", out _)).IsTrue();
        }
        else
        {
            var failure = await Assert.That(ReadAsync).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("skips records");
            await Assert.That(pages.Count).IsEqualTo(advertiseOnSecondPage ? 1 : 0);
        }
        await Assert.That(requests).IsEqualTo(offset == 0 || advertiseOnSecondPage ? 2 : 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyTerminalPageCannotBeTheTargetOfAnAdvertisedLastOffset(bool onEarlierPage)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1 && onEarlierPage)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next, <?page=last>;rel=last;offset=1";
                    return Results.Text("""{"one":{}}""", "application/json");
                }
                if (!onEarlierPage) { context.Response.Headers.Link = "<?page=last>;rel=last;offset=0"; }
                return Results.Text("{}", "application/json");
            }));
        using var client = Client(app);
        var error = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
        await Assert.That(error!.Message).Contains("empty collection page");
        await Assert.That(requests).IsEqualTo(onEarlierPage ? 2 : 1);
    }

    [Test]
    [Arguments("next", 1)]
    [Arguments("next", 2)]
    [Arguments("self", 1)]
    [Arguments("self", 2)]
    [Arguments("last", 1)]
    [Arguments("last", 2)]
    public async Task FirstAdvertisedOffsetCannotOverlapEarlierOffsetlessRecords(string relation, int offset)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = relation switch
                    {
                        "next" => $"<?page=2>;rel=next;offset={offset}",
                        "last" => $"<?page=2>;rel=next, <?page=last>;rel=last;offset={offset}",
                        _ => "<?page=2>;rel=next"
                    };
                    return Results.Text("""{"a":{},"b":{}}""", "application/json");
                }
                if (relation == "self") { context.Response.Headers.Link = $"<>;rel=self;offset={offset}"; }
                return Results.Text("""{"c":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (offset == 2)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(relation == "last" ? "last-link offset" : "overlaps records");
        }
        await Assert.That(requests).IsEqualTo(offset == 1 && relation != "self" ? 1 : 2);
    }

    [Test]
    [Arguments(4, false, true)]
    [Arguments(5, false, false)]
    [Arguments(4, true, false)]
    public async Task TerminalLastOffsetCanEstablishThePositionOfAnOffsetlessTail(int count, bool initialLimit, bool accepted)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = $"<>;rel=last;offset=3;count={count}";
                return Results.Text("""{"last":{}}""", "application/json");
            }));
        using var client = Client(app);
        Task<List<RegistryCollectionPage>> Read() => CollectAsync(client, query: initialLimit ? [new("limit", "1")] : null);
        if (accepted)
        {
            await Assert.That((await Read()).Single().TotalCount).IsEqualTo((ulong)count);
        }
        else
        {
            var failure = await Assert.That(async () => await Read()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("advertised total count");
        }
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(1, false)]
    public async Task LastAndSelfLinksForTheSameTargetRequireMatchingOffsets(int lastOffset, bool valid)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = $"<>;rel=self;offset=0, <>;rel=last;offset={lastOffset}";
                return Results.Text("""{"one":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (valid)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(1);
        }
        else
        {
            var error = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(error!.Message).Contains("same pagination reference");
        }
    }

    [Test]
    [Arguments(0, -1, 1, "record positions")]
    [Arguments(2, -1, 2, "record positions")]
    [Arguments(1, 2, 2, "changed within the set")]
    [Arguments(1, -1, 2, null)]
    public async Task LastLinkOffsetMustAgreeWithThePagesActuallyReturned(
        int firstLast, int secondLast, int expectedRequests, string? error)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link =
                        $"<>;rel=self;offset=0, <?page=2>;rel=next, <?page=last>;rel=last;offset={firstLast}";
                    return Results.Text("""{"first":{}}""", "application/json");
                }

                if (secondLast >= 0)
                {
                    context.Response.Headers.Link = $"<?page=last>;rel=last;offset={secondLast}";
                }
                return Results.Text("""{"second":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (error is null)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(requests).IsEqualTo(expectedRequests);
    }

    [Test]
    [Arguments(0UL, 1)]
    [Arguments(1UL, 2)]
    public async Task NextLinkInheritsAnOffsetAdvertisedForTheSameOpaqueReference(ulong nextOffset, int expectedRequests)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = requests == 1
                    ? $"<>;rel=self;offset=0, <?page=2>;rel=next, <?page=2>;rel=last;offset={nextOffset}"
                    : "<>;rel=self;offset=2";
                return Results.Text(requests == 1 ? """{"one":{}}""" : """{"two":{}}""", "application/json");
            }));
        using var client = Client(app);
        var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
        await Assert.That(failure!.Message).Contains(expectedRequests == 1 ? "navigation direction" : "page offset disagrees");
        await Assert.That(requests).IsEqualTo(expectedRequests);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task NextLinkCannotPointInsideTheCurrentPage(int offset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = $"<>;rel=self;offset=0, <?page=2>;rel=next;offset={offset}";
                    return Results.Text("""{"one":{},"two":{}}""", "application/json");
                }
                context.Response.Headers.Link = "<>;rel=self;offset=2";
                return Results.Text("""{"three":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("navigation direction");
        }
        await Assert.That(requests).IsEqualTo(accepted ? 2 : 1);
    }

    [Test]
    [Arguments("Tue, 01 Jan 2030 00:00:00 GMT", true)]
    [Arguments("0", false)]
    [Arguments("Tue, 01 Jan 2030 00:00:00 GMT|Wed, 01 Jan 2031 00:00:00 GMT", false)]
    [Arguments(null, false)]
    public async Task CollectionPagesExposeValidAdvertisedExpiryWithoutChangingTraversal(string? expires, bool valid)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    if (expires is not null) { context.Response.Headers.Expires = expires.Split('|'); }
                    context.Response.Headers.Link = "<?page=2>;rel=next";
                    return Results.Text("""{"one":{}}""", "application/json");
                }
                return Results.Text("""{"two":{}}""", "application/json");
            }));
        using var client = Client(app);
        var pages = await CollectAsync(client);
        DateTimeOffset? expected = valid ? new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) :
            expires is null ? null : DateTimeOffset.MinValue;
        await Assert.That(pages.Count).IsEqualTo(2);
        await Assert.That(pages[0].ExpiresAt).IsEqualTo(expected);
        await Assert.That(pages[1].ExpiresAt).IsNull();
    }

    [Test]
    [Arguments("prev", 0UL, true)]
    [Arguments("prev", 1UL, false)]
    [Arguments("prev", 2UL, false)]
    [Arguments("first", 0UL, true)]
    [Arguments("first", 1UL, false)]
    [Arguments("first", 2UL, false)]
    [Arguments("last", 2UL, false)]
    public async Task NavigationOffsetsMustBeWithinTheAdvertisedSet(string relation, ulong linkOffset, bool accepted)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = $"<?other>;rel={relation};offset={linkOffset.ToString(CultureInfo.InvariantCulture)}, <>;rel=self;offset=1;count=2";
                return Results.Text("""{"second":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Single().TotalCount).IsEqualTo(2UL);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(relation switch
            {
                "first" => "offset must be zero",
                "prev" => "navigation direction",
                _ => "outside the advertised record set"
            });
        }
    }

    [Test]
    [Arguments(10UL, 10UL, null)]
    [Arguments(10UL, 11UL, "navigation direction")]
    [Arguments(ulong.MaxValue - 1, ulong.MaxValue - 1, null)]
    [Arguments(ulong.MaxValue, ulong.MaxValue - 1, "offset range")]
    public async Task EarlierSelfOffsetBoundsOffsetlessPagePositionsAndPreviousLinks(
        ulong firstOffset, ulong previousOffset, string? error)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                var first = !context.Request.Query.ContainsKey("page");
                context.Response.Headers.Link = first
                    ? $"<>;rel=self;offset={firstOffset}, <?page=2>;rel=next"
                    : $"<?page=previous>;rel=prev;offset={previousOffset}";
                return Results.Text(first ? """{"a":{}}""" : """{"b":{}}""", "application/json");
            }));
        using var client = Client(app);
        var yielded = 0;
        async Task ReadAsync()
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("items")) { yielded++; }
        }

        if (error is null)
        {
            await ReadAsync();
        }
        else
        {
            var failure = await Assert.That(ReadAsync).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        await Assert.That(yielded).IsEqualTo(error is null ? 2 : 1);
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(4, false)]
    public async Task LaterCountMustBoundNavigationOffsetsAdvertisedOnEarlierPages(int previousOffset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = $"<?page=previous>;rel=prev;offset={previousOffset}, <?page=2>;rel=next";
                    return Results.Text("""{"a":{}}""", "application/json");
                }
                if (requests == 2)
                {
                    context.Response.Headers.Link = "<?page=3>;rel=next;count=4";
                    return Results.Text("""{"b":{}}""", "application/json");
                }
                context.Response.Headers.Link = "<>;rel=self;offset=3";
                return Results.Text("""{"c":{}}""", "application/json");
            }));
        using var client = Client(app);
        var pages = new List<RegistryCollectionPage>();
        async Task ReadAsync()
        {
            await foreach (var page in client.ReadCollectionPagesAsync("items")) { pages.Add(page); }
        }

        if (accepted)
        {
            await ReadAsync();
            await Assert.That(pages[1].TotalCount).IsEqualTo(4UL);
        }
        else
        {
            var failure = await Assert.That(ReadAsync).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("outside the advertised record set");
            await Assert.That(pages.Count).IsEqualTo(1);
        }
        await Assert.That(requests).IsEqualTo(accepted ? 3 : 2);
    }

    [Test]
    [Arguments(false, true, true)]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    [Arguments(true, true, false)]
    [Arguments(false, false, true)]
    [Arguments(false, false, false)]
    [Arguments(true, false, true)]
    [Arguments(true, false, false)]
    public async Task FirstKnownPositionMustPlaceEarlierPreviousLinksBehindTheirPages(
        bool onNext, bool hasPreviousOffset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = "<?page=previous>;rel=prev" +
                        (hasPreviousOffset ? ";offset=1" : "") + ", <?page=2>;rel=next";
                    return Results.Text("""{"a":{}}""", "application/json");
                }
                if (requests == 2)
                {
                    var secondStart = 1 + (hasPreviousOffset ? 1 : 0) + (accepted ? 1 : 0);
                    context.Response.Headers.Link = onNext
                        ? $"<?page=3>;rel=next;offset={secondStart + 1}"
                        : $"<>;rel=self;offset={secondStart}";
                    return Results.Text("""{"b":{}}""", "application/json");
                }
                return Results.Text("""{"c":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(onNext ? 3 : 2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("previous link");
        }
        await Assert.That(requests).IsEqualTo(accepted && onNext ? 3 : 2);
    }

    [Test]
    [Arguments(1UL, true)]
    [Arguments(0UL, false)]
    [Arguments(2UL, false)]
    [Arguments(ulong.MaxValue, false)]
    public async Task ContinuationOffsetsOutsideTheAdvertisedSetAreRejectedBeforeDispatch(ulong nextOffset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<>;rel=self;offset=0;count=2, <?page=2>;rel=next;offset=" +
                        nextOffset.ToString(CultureInfo.InvariantCulture);
                }
                return Results.Text(requests == 1 ? """{"one":{}}""" : """{"two":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(nextOffset == 0 ? "navigation direction" :
                "outside the advertised record set");
        }
        await Assert.That(requests).IsEqualTo(accepted ? 2 : 1);
    }

    [Test]
    [Arguments(false, 1, false)]
    [Arguments(false, 2, true)]
    [Arguments(true, 1, false)]
    [Arguments(true, 2, true)]
    public async Task EarlierOffsetsStillBoundNavigationAfterAnOffsetlessPage(bool offsetOnLink, int offset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<>;rel=self;offset=0, <?page=2>;rel=next";
                }
                else if (requests == 2)
                {
                    context.Response.Headers.Link = "<?page=3>;rel=next" + (offsetOnLink ? $";offset={offset}" : "");
                }
                else if (!offsetOnLink)
                {
                    context.Response.Headers.Link = $"<>;rel=self;offset={offset}";
                }
                return Results.Text($$$"""{"record{{{requests}}}":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(3);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("overlaps records");
        }
        await Assert.That(requests).IsEqualTo(!accepted && offsetOnLink ? 2 : 3);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task OffsetGapsCannotPassAsACompleteCollection(bool gapInNext, bool initialLimit)
    {
        var requests = 0;
        var yielded = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    var self = initialLimit ? "" : "<>;rel=self;offset=0, ";
                    context.Response.Headers.Link = self + "<?page=2>;rel=next;count=3" +
                        (gapInNext ? ";offset=2" : "");
                    return Results.Text("""{"first":{}}""", "application/json");
                }
                context.Response.Headers.Link = "<>;rel=self;offset=2;count=3";
                return Results.Text("""{"third":{}}""", "application/json");
            }));
        using var client = Client(app);
        var failure = await Assert.That(async () =>
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("/items",
                initialLimit ? [new("limit", "1")] : null))
            {
                yielded++;
            }
        }).Throws<InvalidDataException>();
        await Assert.That(failure!.Message).Contains("skips records");
        await Assert.That(yielded).IsEqualTo(gapInNext ? 0 : 1);
        await Assert.That(requests).IsEqualTo(gapInNext ? 1 : 2);
    }

    [Test]
    public async Task TerminalCountUsesMostRecentOffsetWhenLaterPagesOmitIt()
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next;offset=3;count=5";
                }
                else if (requests == 2)
                {
                    context.Response.Headers.Link = "<?page=3>;rel=next";
                }
                return Results.Text($$$"""{"record{{{requests}}}":{}}""", "application/json");
            }));
        using var client = Client(app);
        var pages = await CollectAsync(client);
        await Assert.That(requests).IsEqualTo(3);
        await Assert.That(pages.Select(page => page.TotalCount).SequenceEqual(new ulong?[] { 5, 5, 5 })).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TerminalSubsetUsesItsAdvertisedOffsetWhenCheckingTotalCount(bool extraContinuation)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = "<>;rel=self;offset=2;count=3" +
                    (extraContinuation ? ", <?page=unexpected>;rel=next" : "");
                return Results.Text("""{"third":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (extraContinuation)
        {
            var error = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(error!.Message).Contains("advertised total count");
        }
        else
        {
            await Assert.That((await CollectAsync(client)).Single().TotalCount).IsEqualTo(3UL);
        }
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    [Arguments("<>;rel=self;offset=1;count=2", """{"a":{}}""", "offset zero")]
    [Arguments("<?earlier>;rel=prev", """{"a":{}}""", "at the start")]
    [Arguments("<?page=2>;rel=next;offset=0", """{"a":{}}""", "navigation direction")]
    [Arguments("<>;rel=self;offset=0;count=1", """{"a":{}}""", null)]
    [Arguments("<>;rel=self;count=0", "{}", null)]
    public async Task ClientInitiatedPaginationRequiresTheFirstSubset(string links, string body, string? error)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = links;
                return Results.Text(body, "application/json");
            }));
        using var client = Client(app);
        async Task<int> ReadAsync()
        {
            var count = 0;
            await foreach (var _ in client.ReadCollectionPagesAsync("items", [new("limit", "1")])) { count++; }
            return count;
        }

        if (error is not null)
        {
            var failure = await Assert.That(ReadAsync).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(error);
        }
        else
        {
            await Assert.That(await ReadAsync()).IsEqualTo(1);
        }
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    [Arguments(18446744073709551614UL, true)]
    [Arguments(18446744073709551615UL, false)]
    public async Task PageRecordPositionsFitWithinAnUnsigned64BitOffset(ulong offset, bool accepted)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = FormattableString.Invariant($"<>;rel=self;offset={offset}");
                return Results.Text("""{"a":{},"b":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Single().Records.EnumerateObject().Count()).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("offset range");
        }
    }

    [Test]
    [Arguments(0UL, false)]
    [Arguments(2UL, true)]
    [Arguments(null, true)]
    public async Task PreviousLinkIsRejectedOnlyWhenPageOffsetConfirmsStart(ulong? selfOffset, bool accepted)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = selfOffset is { } offset
                    ? $"<>;rel=self;offset={offset.ToString(CultureInfo.InvariantCulture)}, <?earlier>;rel=prev"
                    : "<?earlier>;rel=prev";
                return Results.Text("""{"a":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(1);
        }
        else
        {
            var error = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(error!.Message).Contains("at the start of the set");
        }
    }

    [Test]
    [Arguments(1UL, true)]
    [Arguments(2UL, false)]
    public async Task ContinuationOffsetMustMatchTheNextPagesSelfOffset(ulong secondOffset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = requests == 1 ? "<>;rel=self;offset=0, <?page=2>;rel=next;offset=1" :
                    "<>;rel=self;offset=" + secondOffset.ToString(CultureInfo.InvariantCulture);
                return Results.Text(requests == 1 ? """{"one":{}}""" : """{"two":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(2);
        }
        else
        {
            var yielded = 0;
            var failure = await Assert.That(async () =>
            {
                await foreach (var page in client.ReadCollectionPagesAsync("items"))
                {
                    _ = page;
                    yielded++;
                }
            }).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("page offset disagrees");
            await Assert.That(yielded).IsEqualTo(1);
        }
        await Assert.That(requests).IsEqualTo(2);
    }

    [Test]
    [Arguments("cycle")]
    [Arguments("ambiguous")]
    [Arguments("duplicates")]
    [Arguments("case-collision")]
    [Arguments("changing-count")]
    [Arguments("under-count")]
    [Arguments("over-count")]
    [Arguments("bad-count")]
    [Arguments("page-limit")]
    public async Task InconsistentOrNonterminatingSetsFailExplicitly(string failure)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = requests == 1
                    ? failure switch
                    {
                        "cycle" => "<?limit=1>;rel=next",
                        "ambiguous" => "<?page=2>;rel=next, <?page=3>;rel=next",
                        "under-count" => "<?page=2>;rel=next;count=1",
                        "over-count" => "<?page=2>;rel=next;count=3",
                        "bad-count" => "<?page=2>;rel=next;count=18446744073709551616",
                        _ => "<?page=2>;rel=next;count=2"
                    }
                    : failure == "changing-count" ? "<?page=1>;rel=prev;count=3" : "";
                return Results.Text(failure switch
                {
                    "page-limit" => """{"a":{},"b":{}}""",
                    _ when requests == 1 || failure == "duplicates" => """{"a":{}}""",
                    "case-collision" => """{"A":{}}""",
                    _ => """{"b":{}}"""
                }, "application/json");
            }));
        using var client = Client(app);
        await Assert.That(async () =>
        {
            await foreach (var page in client.ReadCollectionPagesAsync("items", [new("limit", "1")]))
            {
                _ = page;
            }
        }).Throws<InvalidDataException>();
        await Assert.That(requests).IsLessThanOrEqualTo(2);
    }

    [Test]
    [Arguments("""{"not a valid ID":{}}""")]
    [Arguments("""{"a":null}""")]
    public async Task InvalidCollectionMembersAreNotYielded(string body)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", () => Results.Text(body, "application/json")));
        using var client = Client(app);
        var yielded = 0;
        await Assert.That(async () =>
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("items")) { yielded++; }
        }).Throws<InvalidDataException>();
        await Assert.That(yielded).IsEqualTo(0);
    }

    [Test]
    [Arguments(300)]
    [Arguments(401)]
    [Arguments(410)]
    [Arguments(500)]
    [Arguments(302)]
    public async Task PageErrorsAndRedirectsRemainErrorsWithoutRetries(int status)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Location = "/registry/items";
                return Results.StatusCode(status);
            }));
        using var client = Client(app);
        HttpStatusCode? observed = null;
        try
        {
            await CollectAsync(client);
        }
        catch (HttpRequestException exception)
        {
            observed = exception.StatusCode;
        }

        await Assert.That(observed).IsEqualTo((HttpStatusCode?)status);
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    [Arguments(300)]
    [Arguments(503)]
    public async Task NonSuccessContinuationPreservesEarlierPagesAndReportsStatus(int status)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next";
                    return Results.Text("""{"one":{}}""", "application/json");
                }

                return Results.StatusCode(status);
            }));
        using var client = Client(app);
        var pages = new List<RegistryCollectionPage>();
        HttpStatusCode? observed = null;
        try
        {
            await foreach (var page in client.ReadCollectionPagesAsync("items"))
            {
                pages.Add(page);
            }
        }
        catch (HttpRequestException exception)
        {
            observed = exception.StatusCode;
        }

        await Assert.That(observed).IsEqualTo((HttpStatusCode?)status);
        await Assert.That(requests).IsEqualTo(2);
        await Assert.That(pages.Count).IsEqualTo(1);
        await Assert.That(pages[0].Records.EnumerateObject().Single().Name).IsEqualTo("one");
    }

    [Test]
    public async Task CancellationBetweenPagesPreventsAnotherDispatch()
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                requests++;
                context.Response.Headers.Link = "<?page=2>;rel=next";
                return Results.Text("{}", "application/json");
            }));
        using var client = Client(app);
        using var cancellation = new CancellationTokenSource();
        await using var iterator = client.ReadCollectionPagesAsync("items", cancellationToken: cancellation.Token)
            .GetAsyncEnumerator();
        await Assert.That(await iterator.MoveNextAsync()).IsTrue();
        cancellation.Cancel();

        await Assert.That(async () => await iterator.MoveNextAsync()).Throws<OperationCanceledException>();
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    [Arguments("""<?page=2>;rel=next;anchor="/another-context" """)]
    [Arguments("""<?page=1>;rel=self;count=0;anchor="/another-context" """)]
    public async Task AnchoredPaginationFailsWithoutAssumingItRefersToThisCollection(string link)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                context.Response.Headers.Link = link;
                return Results.Text("{}", "application/json");
            }));
        using var client = Client(app);
        await Assert.That(async () => await CollectAsync(client)).Throws<NotSupportedException>();
    }

    [Test]
    [Arguments("[]")]
    [Arguments("""{"a":{},"a":{}}""")]
    public async Task NoncollectionOrDuplicateMetadataIsRejected(string body)
    {
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", () => Results.Text(body, "application/json")));
        using var client = Client(app);
        if (body == "[]")
        {
            await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
        }
        else
        {
            await Assert.That(async () => await CollectAsync(client)).Throws<RegistryException>();
        }
    }

    private static XRegistryHttpClient Client(WebApplication app, XRegistryHttpClientOptions? options = null) =>
        new(new Uri(new Uri(app.Urls.Single()), "/registry/"),
            options ?? new XRegistryHttpClientOptions { AllowLoopbackHttp = true });

    [Test]
    [Arguments(0, 1)]
    [Arguments(1, 2)]
    [Arguments(2, 3)]
    public async Task LastOffsetMustLeaveRoomForRecordsOnOffsetlessPages(int lastOffset, int expectedRequests)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = $"<?page=2>;rel=next, <?page=3>;rel=last;offset={lastOffset}";
                    return Results.Text("""{"a":{}}""", "application/json");
                }
                if (requests == 2)
                {
                    context.Response.Headers.Link = "<?page=3>;rel=next";
                    return Results.Text("""{"b":{}}""", "application/json");
                }
                return Results.Text("""{"c":{}}""", "application/json");
            }));
        using var client = Client(app);
        var yielded = 0;
        async Task ReadAsync()
        {
            await foreach (var _ in client.ReadCollectionPagesAsync("items")) { yielded++; }
        }

        if (lastOffset == 2)
        {
            await ReadAsync();
            await Assert.That(yielded).IsEqualTo(3);
        }
        else
        {
            var failure = await Assert.That(ReadAsync).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("last-link offset");
            await Assert.That(yielded).IsEqualTo(expectedRequests - 1);
        }
        await Assert.That(requests).IsEqualTo(expectedRequests);
    }

    [Test]
    [Arguments(4, false)]
    [Arguments(5, true)]
    public async Task LastOffsetCannotPrecedeNextWhenCurrentPageOmitsItsOffset(int lastOffset, bool accepted)
    {
        var requests = 0;
        await using var app = await XRegistryHttpClientTests.StartAsync(app =>
            app.MapGet("/registry/items", (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = $"<?page=2>;rel=next;offset=5, <?page=last>;rel=last;offset={lastOffset}";
                    return Results.Text("""{"a":{}}""", "application/json");
                }
                return Results.Text("""{"b":{}}""", "application/json");
            }));
        using var client = Client(app);
        if (accepted)
        {
            await Assert.That((await CollectAsync(client)).Count).IsEqualTo(2);
        }
        else
        {
            var failure = await Assert.That(async () => await CollectAsync(client)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("last-link offset");
        }
        await Assert.That(requests).IsEqualTo(accepted ? 2 : 1);
    }

    private static async Task<List<RegistryCollectionPage>> CollectAsync(
        XRegistryHttpClient client, RegistryPaginationOptions? options = null,
        IReadOnlyList<KeyValuePair<string, string?>>? query = null)
    {
        var result = new List<RegistryCollectionPage>();
        await foreach (var page in client.ReadCollectionPagesAsync("items", query, options))
        {
            result.Add(page);
        }

        return result;
    }
}
