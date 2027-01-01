// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Federation;
using XRegistry.Queries;
using XRegistry.Samples.Bridge;

namespace XRegistry.Bridge.Tests;

public class BridgePagingTests
{
    [Test]
    public async Task MixedPagesExposeOnlyTheSelectedMembersAndTheirWinningSources()
    {
        var one = new ControlledSource("one", "v1", ["a", "b"]);
        var two = new ControlledSource("two", "v2", ["b", "c"]);
        await using var app = await BridgeFixture.StartAsync([one.Registration(), two.Registration()], PagingOptions);
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?limit=2");
        var origins = Origins(first);
        await Assert.That(origins.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(origins.GetProperty("/dirs/g/files/a").GetProperty("source").GetString()).IsEqualTo("one");
        await Assert.That(origins.GetProperty("/dirs/g/files/b").GetProperty("source").GetString()).IsEqualTo("one");
        using var second = await client.GetAsync(Next(first).PathAndQuery);
        var last = Origins(second).EnumerateObject().Single();
        await Assert.That(last.Name).IsEqualTo("/dirs/g/files/c");
        await Assert.That(last.Value.GetProperty("source").GetString()).IsEqualTo("two");
        await Assert.That(last.Value.GetProperty("binding").GetString()).IsEqualTo("http");
        await Assert.That(last.Value.GetProperty("revision").ValueKind).IsEqualTo(JsonValueKind.Null);
        using var filtered = await client.GetAsync("/registry/dirs/g/files?filter=fileid%3Dc");
        await Assert.That(Origins(filtered).GetRawText()).IsEqualTo(Origins(second).GetRawText());
        await Assert.That(Origins(filtered).GetRawText()).DoesNotContain("https://");

        static JsonElement Origins(HttpResponseMessage response) =>
            RegistryJson.Parse(response.Headers.GetValues("X-Bridge-Origins").Single()).RootElement;
    }

    [Test]
    public async Task PagesFreezeSelectedBytesAndDoNotReopenSources()
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c"]);
        var options = BridgeFixture.Options with
        {
            AuthorizeRetainedRead = static (_, _, _, _) => ValueTask.FromResult(true)
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files$doc?limit=1&sort=fileid%3Ddesc&inline=versions");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var metadata = await BridgeFixture.Json(first);
        await Assert.That(string.Join(",", metadata.EnumerateObject().Select(property => property.Name))).IsEqualTo("c");
        await Assert.That(metadata.GetProperty("c").GetProperty("self").GetString()).IsEqualTo("#/c");
        await Assert.That(metadata.GetProperty("c").GetProperty("versions").GetProperty("v1").GetProperty("self").GetString())
            .IsEqualTo("#/c/versions/v1");
        var firstBytes = await first.Content.ReadAsByteArrayAsync();
        var self = PageLink(first, "self");
        await Assert.That(self.Parameters["count"]).IsEqualTo("3");
        await Assert.That(self.Parameters["offset"]).IsEqualTo("0");
        await Assert.That(self.Parameters["limit"]).IsEqualTo("1");
        var next = Next(first);
        var reads = source.Reads.Count;
        source.Override = static (_, _) => throw new InvalidOperationException("Retained pages must not reopen source data.");
        using var replay = await client.GetAsync(new Uri(self.Reference).PathAndQuery);
        await Assert.That(replay.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await replay.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(firstBytes));
        using var second = await client.GetAsync(next.PathAndQuery);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(second)).EnumerateObject().Select(property => property.Name))).IsEqualTo("b");
        await Assert.That(PageLink(second, "self").Parameters["offset"]).IsEqualTo("1");
        using var third = await client.GetAsync(Next(second).PathAndQuery);
        await Assert.That(third.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(third)).EnumerateObject().Select(property => property.Name))).IsEqualTo("a");
        await Assert.That(PageLink(third, "self").Parameters["offset"]).IsEqualTo("2");
        await Assert.That(RegistryHttpLink.Parse(third.Headers.GetValues("Link")).Any(link => link.HasRelation("next"))).IsFalse();
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(source.Opens).IsEqualTo(1);
        await Assert.That(source.Closes).IsEqualTo(1);
    }

    [Test]
    public async Task CursorRejectsDifferentCallerPathAndAddedRepresentationQuery()
    {
        var user = "first";
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions,
            configure: app => app.Use((context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], "test"));
                return next(context);
            }));
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?limit=1");
        var next = Next(first);
        user = "second";
        using var otherCaller = await client.GetAsync(next.PathAndQuery);
        await Assert.That(otherCaller.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(otherCaller)).GetProperty("code").GetString()).IsEqualTo("bad_cursor");
        user = "first";
        using var changedView = await client.GetAsync(next.AbsolutePath + "$doc" + next.Query);
        await Assert.That(changedView.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var addedUnknown = await client.GetAsync(next.PathAndQuery + "&native=oci");
        await Assert.That(addedUnknown.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(addedUnknown)).GetProperty("code").GetString()).IsEqualTo("bad_cursor");
        using var prefixedUnknown = await client.GetAsync(next.AbsolutePath + "?native=oci&" + next.Query[1..]);
        await Assert.That(prefixedUnknown.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(prefixedUnknown)).GetProperty("code").GetString()).IsEqualTo("bad_cursor");
        using var wrongPath = await client.GetAsync("/registry/dirs/g/notes" + next.Query);
        await Assert.That(wrongPath.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var validReplay = await client.GetAsync(next.PathAndQuery);
        await Assert.That(validReplay.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(validReplay)).EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("b");
        await Assert.That(source.Opens).IsEqualTo(1);
    }

    [Test]
    public async Task UnknownInitialQueryNamesDoNotAlterRetainedPageRequests()
    {
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions);
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?native=oci&Limit=2&limit=1&sort=fileid%3Ddesc");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(first)).EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("b");
        var next = Next(first);
        await Assert.That(next.Query.StartsWith("?cursor=", StringComparison.Ordinal)).IsTrue();
        await Assert.That(next.Query.Contains('&')).IsFalse();
        using var second = await client.GetAsync(next.PathAndQuery);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(second)).EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("a");
        await Assert.That(source.Opens).IsEqualTo(1);
        await Assert.That(source.Closes).IsEqualTo(1);
    }

    [Test]
    public async Task RetainedReadAuthorizationAndCredentialContextAreRecheckedWithoutOpeningSources()
    {
        var allowed = true;
        var stamp = "context-one";
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        var registration = new FederationSourceRegistration("one", FederationRepresentation.ApiView, (_, _) =>
        {
            source.Opens++;
            return ValueTask.FromResult(new FederationSourceLease(source, () =>
            {
                source.Closes++;
                return ValueTask.CompletedTask;
            }, stamp));
        }, _ => ValueTask.FromResult(stamp));
        var options = PagingOptions with { AuthorizeRetainedRead = (_, _, _, _) => ValueTask.FromResult(allowed) };
        await using var app = await BridgeFixture.StartAsync([registration], options);
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?limit=1");
        var next = Next(first);
        var self = new Uri(PageLink(first, "self").Reference);
        allowed = false;
        using var revoked = await client.GetAsync(next.PathAndQuery);
        await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var revokedSelf = await client.GetAsync(self.PathAndQuery);
        await Assert.That(revokedSelf.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        allowed = true;
        stamp = "context-two";
        using var changed = await client.GetAsync(next.PathAndQuery);
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(changed)).GetProperty("code").GetString()).IsEqualTo("cursor_context_changed");
        await Assert.That(source.Opens).IsEqualTo(1);
        await Assert.That(source.Closes).IsEqualTo(1);
    }

    [Test]
    public async Task ProducerOwnedPageRejectsRevokedCollectionMemberWithoutReopeningTheSource()
    {
        var allowMember = true;
        var source = new ControlledSource("one", "v1", ["a", "b"]) { Producer = true };
        var options = PagingOptions with
        {
            AuthorizeRetainedRead = (_, _, path, _) =>
                ValueTask.FromResult(allowMember || path.EscapedPath != "/dirs/g/files/b")
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var next = Next(first);
        var reads = source.Reads.Count;

        allowMember = false;
        using var revoked = await client.GetAsync(next.PathAndQuery);

        await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await BridgeFixture.Json(revoked)).GetProperty("code").GetString()).IsEqualTo("cursor_forbidden");
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(source.Opens).IsEqualTo(1);
        await Assert.That(source.Closes).IsEqualTo(1);
    }

    [Test]
    public async Task CursorCapacityAndExpiryNeverEvictLiveCapturesOrResetTheirLifetime()
    {
        var clock = new PageClock();
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        var options = PagingOptions with
        {
            TimeProvider = clock,
            PagingLimits = new BridgePagingLimits { MaxCaptures = 1, Lifetime = TimeSpan.FromSeconds(10) }
        };
        await using var app = await BridgeFixture.StartAsync([source.Registration()], options);
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?limit=1");
        var next = Next(first);
        using var full = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(full.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        using var retained = await client.GetAsync(next.PathAndQuery);
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
        clock.Advance(TimeSpan.FromSeconds(10));
        using var expired = await client.GetAsync(next.PathAndQuery);
        await Assert.That(expired.StatusCode).IsEqualTo(HttpStatusCode.Gone);
        await Assert.That((await BridgeFixture.Json(expired)).GetProperty("code").GetString()).IsEqualTo("cursor_expired");
        using var renewed = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(renewed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var renewedSelf = new Uri(PageLink(renewed, "self").Reference);
        clock.Advance(TimeSpan.FromSeconds(10));
        using var expiredSelf = await client.GetAsync(renewedSelf.PathAndQuery);
        await Assert.That(expiredSelf.StatusCode).IsEqualTo(HttpStatusCode.Gone);
    }

    [Test]
    public async Task EmptyAndExactBoundaryPagesHaveCompleteCountsAndRequireExplicitReplayPolicy()
    {
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions);
        using var client = BridgeFixture.Client(app);
        using var exact = await client.GetAsync("/registry/dirs/g/files?limit=2");
        await Assert.That(exact.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await BridgeFixture.Json(exact)).EnumerateObject().Count()).IsEqualTo(2);
        var links = RegistryHttpLink.Parse(exact.Headers.GetValues("Link"));
        await Assert.That(links.Where(link => !link.HasRelation("xregistry-root")).SelectMany(link => link.Relations).Single())
            .IsEqualTo("self");
        var exactSelf = links.Single(link => link.HasRelation("self"));
        await Assert.That(exactSelf.Parameters["count"]).IsEqualTo("2");
        await Assert.That(exactSelf.Parameters["offset"]).IsEqualTo("0");
        await Assert.That(exactSelf.Parameters["limit"]).IsEqualTo("2");
        using var exactReplay = await client.GetAsync(new Uri(exactSelf.Reference).PathAndQuery);
        await Assert.That(Convert.ToHexString(await exactReplay.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(Convert.ToHexString(await exact.Content.ReadAsByteArrayAsync()));
        using var empty = await client.GetAsync("/registry/dirs/g/files?filter=excludeall&limit=1");
        await Assert.That((await BridgeFixture.Json(empty)).EnumerateObject().Count()).IsEqualTo(0);
        var emptyLinks = RegistryHttpLink.Parse(empty.Headers.GetValues("Link"));
        await Assert.That(emptyLinks.Where(link => !link.HasRelation("xregistry-root")).SelectMany(link => link.Relations).Single())
            .IsEqualTo("self");
        var emptySelf = emptyLinks.Single(link => link.HasRelation("self"));
        await Assert.That(emptySelf.Parameters["count"]).IsEqualTo("0");
        await Assert.That(emptySelf.Parameters.ContainsKey("offset")).IsFalse();
        await Assert.That(emptySelf.Parameters["limit"]).IsEqualTo("1");
        using var emptyReplay = await client.GetAsync(new Uri(emptySelf.Reference).PathAndQuery);
        await Assert.That(Convert.ToHexString(await emptyReplay.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(Convert.ToHexString(await empty.Content.ReadAsByteArrayAsync()));
        var noPolicy = new ControlledSource("none", "v1", ["a", "b"]);
        await using var unsupported = await BridgeFixture.StartAsync([noPolicy.Registration()]);
        using var otherClient = BridgeFixture.Client(unsupported);
        using var unpaged = await otherClient.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(unpaged.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(unpaged)).EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("a,b");
        await Assert.That(RegistryHttpLink.Parse(unpaged.Headers.GetValues("Link"))
            .Any(link => link.HasRelation("self") || link.HasRelation("next"))).IsFalse();
        using var denied = await otherClient.GetAsync("/registry/dirs/g/files?cursor=not-a-token");
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotImplemented);
        await Assert.That((await BridgeFixture.Json(denied)).GetProperty("code").GetString()).IsEqualTo("paging_not_configured");
        await Assert.That(noPolicy.Opens).IsEqualTo(1);
    }

    [Test]
    [Arguments("3")]
    [Arguments("2147483648")]
    [Arguments("18446744073709551615")]
    public async Task RequestedUInt64LimitIsPreservedAcrossInternallyCappedPages(string requested)
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c", "d", "e"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            PagingLimits = new BridgePagingLimits { MaxPageRecords = 2 }
        });
        using var client = BridgeFixture.Client(app);
        using var first = await client.GetAsync("/registry/dirs/g/files?limit=" + requested);
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(first)).EnumerateObject().Select(property => property.Name))).IsEqualTo("a,b");
        await AssertLink(first, "self", "5", "0", requested);
        await AssertLink(first, "next", "5", "2", requested);
        await AssertLink(first, "first", "5", "0", requested);
        await AssertLink(first, "last", "5", "4", requested);
        await Assert.That(RegistryHttpLink.Parse(first.Headers.GetValues("Link")).Any(link => link.HasRelation("prev"))).IsFalse();

        using var second = await client.GetAsync(Next(first).PathAndQuery);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(second)).EnumerateObject().Select(property => property.Name))).IsEqualTo("c,d");
        await AssertLink(second, "self", "5", "2", requested);
        await AssertLink(second, "prev", "5", "0", requested);
        await AssertLink(second, "next", "5", "4", requested);
        await AssertLink(second, "first", "5", "0", requested);
        await AssertLink(second, "last", "5", "4", requested);

        using var third = await client.GetAsync(Next(second).PathAndQuery);
        await Assert.That(third.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(third)).EnumerateObject().Select(property => property.Name))).IsEqualTo("e");
        await AssertLink(third, "self", "5", "4", requested);
        await AssertLink(third, "prev", "5", "2", requested);
        await AssertLink(third, "first", "5", "0", requested);
        await AssertLink(third, "last", "5", "4", requested);
        await Assert.That(RegistryHttpLink.Parse(third.Headers.GetValues("Link")).Any(link => link.HasRelation("next"))).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(1);
    }

    [Test]
    public async Task ClientFollowsBridgeLastPreviousAndFirstLinksWithoutChangingTheFrozenQuery()
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c", "d", "e"]);
        var publicRoot = new Uri("http://127.0.0.1:1/registry/");
        var targets = new List<string>();
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            PublicRoot = publicRoot,
            PagingLimits = new BridgePagingLimits { MaxPageRecords = 1 }
        }, configure: app => app.Use((context, next) =>
        {
            targets.Add(context.Features.Get<IHttpRequestFeature>()!.RawTarget!);
            return next(context);
        }));
        var localPort = new Uri(app.Urls.Single()).Port;
        using var transport = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, localPort, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        });
        using var client = XRegistryHttpClient.Create(publicRoot, transport, new XRegistryHttpClientOptions
        {
            AllowLoopbackHttp = true
        });
        using var initial = await client.SendAsync(HttpMethod.Get, "dirs/g/files", query:
        [
            new("limit", "10"), new("sort", "fileid=desc"),
            new("filter", "fileid=a"), new("filter", "fileid=c"), new("filter", "fileid=e")
        ]);
        await Assert.That(initial.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var initialBody = await initial.ReadMetadataAsync();
        await Assert.That(string.Join(",", initialBody.RootElement.EnumerateObject().Select(record => record.Name)))
            .IsEqualTo("e");
        var initialBytes = initialBody.RootElement.GetRawText();
        var reads = source.Reads.Count;
        source.Override = static (_, _) => throw new InvalidOperationException("Retained pages must not reopen source data.");
        var initialUri = new Uri(publicRoot, targets[0]);
        var lastLink = RegistryHttpLink.Parse(initial.Headers.GetValues("Link")).Single(link => link.HasRelation("last"));
        await Assert.That(lastLink.Parameters["offset"]).IsEqualTo("2");
        var last = await client.GetLinkAsync(initialUri, lastLink.Reference);
        using var lastResponse = last.Response;
        await Assert.That(lastResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(last.RequestUri.OriginalString).IsEqualTo(lastLink.Reference);
        using var lastBody = await lastResponse.ReadMetadataAsync();
        await Assert.That(string.Join(",", lastBody.RootElement.EnumerateObject().Select(record => record.Name))).IsEqualTo("a");

        var previousLink = RegistryHttpLink.Parse(lastResponse.Headers.GetValues("Link")).Single(link => link.HasRelation("prev"));
        await Assert.That(previousLink.Parameters["offset"]).IsEqualTo("1");
        var previous = await client.GetLinkAsync(last.RequestUri, previousLink.Reference);
        using var previousResponse = previous.Response;
        await Assert.That(previousResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(previous.RequestUri.OriginalString).IsEqualTo(previousLink.Reference);
        using var previousBody = await previousResponse.ReadMetadataAsync();
        await Assert.That(string.Join(",", previousBody.RootElement.EnumerateObject().Select(record => record.Name))).IsEqualTo("c");

        var firstLink = RegistryHttpLink.Parse(previousResponse.Headers.GetValues("Link")).Single(link => link.HasRelation("first"));
        await Assert.That(firstLink.Parameters["offset"]).IsEqualTo("0");
        var replay = await client.GetLinkAsync(previous.RequestUri, firstLink.Reference);
        using var replayResponse = replay.Response;
        await Assert.That(replayResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(replay.RequestUri.OriginalString).IsEqualTo(firstLink.Reference);
        using var replayBody = await replayResponse.ReadMetadataAsync();
        await Assert.That(replayBody.RootElement.GetRawText()).IsEqualTo(initialBytes);
        await Assert.That(targets.Count).IsEqualTo(4);
        await Assert.That(targets[0]).IsEqualTo(
            "/registry/dirs/g/files?limit=10&sort=fileid%3Ddesc&filter=fileid%3Da&filter=fileid%3Dc&filter=fileid%3De");
        await Assert.That(targets[1]).IsEqualTo(last.RequestUri.PathAndQuery);
        await Assert.That(targets[2]).IsEqualTo(previous.RequestUri.PathAndQuery);
        await Assert.That(targets[3]).IsEqualTo(replay.RequestUri.PathAndQuery);
        await Assert.That(targets.Skip(1).All(target => target.Contains("?cursor=", StringComparison.Ordinal) &&
            !target.Contains('&'))).IsTrue();
        await Assert.That(source.Reads.Count).IsEqualTo(reads);
        await Assert.That(source.Opens).IsEqualTo(1);
        await Assert.That(source.Closes).IsEqualTo(1);
    }

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("%2B1")]
    [Arguments("")]
    [Arguments("1.0")]
    [Arguments("18446744073709551616")]
    public async Task InvalidLimitsAreRejectedBeforeOpeningSources(string requested)
    {
        var source = new ControlledSource("one", "v1", ["a"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files?limit=" + requested);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("bad_flag");
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task UnpagedCollectionsKeepCompleteLiveResponsesWithoutRetainingPages()
    {
        string[] records = ["a", "b"];
        var source = new ControlledSource("one", "v1", records);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            PagingLimits = new BridgePagingLimits { MaxCaptures = 1 }
        });
        using var client = BridgeFixture.Client(app);
        using var retained = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);

        const string query = "/registry/dirs/g/files?sort=fileid%3Ddesc";
        using var complete = await client.GetAsync(query);
        await Assert.That(complete.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(complete)).EnumerateObject().Select(property => property.Name))).IsEqualTo("b,a");
        var self = PageLink(complete, "self");
        await Assert.That(self.Reference).IsEqualTo("");
        await Assert.That(new Uri(new Uri(client.BaseAddress!, query), self.Reference)).IsEqualTo(new Uri(client.BaseAddress!, query));
        await Assert.That(self.Parameters["count"]).IsEqualTo("2");
        await Assert.That(self.Parameters["offset"]).IsEqualTo("0");
        await Assert.That(self.Parameters.ContainsKey("limit")).IsFalse();
        await Assert.That(complete.Headers.Contains("X-Bridge-Capture")).IsFalse();
        await Assert.That(complete.Content.Headers.Expires).IsNull();

        records[0] = "c";
        var opens = source.Opens;
        using var frozenReplay = await client.GetAsync(new Uri(PageLink(retained, "self").Reference).PathAndQuery);
        await Assert.That(Convert.ToHexString(await frozenReplay.Content.ReadAsByteArrayAsync()))
            .IsEqualTo(Convert.ToHexString(await retained.Content.ReadAsByteArrayAsync()));
        await Assert.That(source.Opens).IsEqualTo(opens);
        var requestUri = new Uri(new Uri(client.BaseAddress!, query), self.Reference);
        using var liveReplay = await client.GetAsync(requestUri.PathAndQuery);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(liveReplay)).EnumerateObject().Select(property => property.Name))).IsEqualTo("c,b");
        await Assert.That(source.Opens).IsEqualTo(opens + 1);

        using var empty = await client.GetAsync("/registry/dirs/g/files?filter=excludeall");
        var emptySelf = PageLink(empty, "self");
        await Assert.That(emptySelf.Parameters["count"]).IsEqualTo("0");
        await Assert.That(emptySelf.Parameters.ContainsKey("offset")).IsFalse();
        await Assert.That(emptySelf.Parameters.ContainsKey("limit")).IsFalse();
    }

    [Test]
    public async Task HeadReturnsFrozenSelfMetadataWithoutTheResponseBody()
    {
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions);
        using var client = BridgeFixture.Client(app);
        using var request = new HttpRequestMessage(HttpMethod.Head, "/registry/dirs/g/files?limit=2");
        using var head = await client.SendAsync(request);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(head.Content.Headers.ContentLength.GetValueOrDefault() > 0).IsTrue();
        await AssertLink(head, "self", "2", "0", "2");
        using var replay = await client.GetAsync(new Uri(PageLink(head, "self").Reference).PathAndQuery);
        var replayBody = await replay.Content.ReadAsByteArrayAsync();
        using var replayJson = JsonDocument.Parse(replayBody);
        await Assert.That(head.Content.Headers.ContentLength).IsEqualTo((long?)replayBody.Length);
        await Assert.That(replayJson.RootElement.EnumerateObject().Count()).IsEqualTo(2);
        await Assert.That(source.Opens).IsEqualTo(1);

        using var unpagedRequest = new HttpRequestMessage(HttpMethod.Head, "/registry/dirs/g/files");
        using var unpaged = await client.SendAsync(unpagedRequest);
        await Assert.That(unpaged.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await unpaged.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(PageLink(unpaged, "self").Reference).IsEqualTo("");
        await Assert.That(PageLink(unpaged, "self").Parameters.ContainsKey("limit")).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PagingCapabilityAndLimitFlagMatchTheRetainedReadPolicy(bool enabled)
    {
        var source = new ControlledSource("one", "v1", ["a"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], enabled ? PagingOptions : BridgeFixture.Options);
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/capabilities");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var capabilities = await BridgeFixture.Json(response);
        await Assert.That(capabilities.GetProperty("pagination").GetBoolean()).IsEqualTo(enabled);
        await Assert.That(capabilities.GetProperty("flags").EnumerateArray().Any(flag => flag.GetString() == "limit")).IsEqualTo(enabled);
        using var unpaged = await client.GetAsync("/registry/dirs/g/files");
        await Assert.That(RegistryHttpLink.Parse(unpaged.Headers.GetValues("Link")).Any(link => link.HasRelation("self"))).IsEqualTo(enabled);
    }

    [Test]
    public async Task PageLinkHeaderBudgetFailureDoesNotPublishOrConsumeCaptureCapacity()
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            PublicRoot = new Uri("https://" + new string('x', 30) + ".bridge.example/registry"),
            MaxHeaderBytes = 1140,
            PagingLimits = new BridgePagingLimits { MaxCaptures = 1 }
        });
        using var client = BridgeFixture.Client(app);
        using var oversized = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(oversized.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(oversized.Headers.Contains("X-Bridge-Origins")).IsFalse();
        await Assert.That((await BridgeFixture.Json(oversized)).GetProperty("code").GetString()).IsEqualTo("too_large");
        var errorLinks = RegistryHttpLink.Parse(oversized.Headers.GetValues("Link"));
        await Assert.That(errorLinks.Any(link => link.HasRelation("self") || link.HasRelation("next"))).IsFalse();

        using var twoPages = await client.GetAsync("/registry/dirs/g/files?limit=2");
        await Assert.That(twoPages.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await AssertLink(twoPages, "self", "3", "0", "2");
        using var last = await client.GetAsync(Next(twoPages).PathAndQuery);
        await Assert.That(last.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await AssertLink(last, "self", "3", "2", "2");
    }

    [Test]
    public async Task PageCaptureByteQuotaFailsBeforeReturningAnyPageToken()
    {
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            PagingLimits = new BridgePagingLimits { MaxCaptureBytes = 1024 }
        });
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That(RegistryHttpLink.Parse(response.Headers.GetValues("Link")).Any(link => link.HasRelation("next"))).IsFalse();
    }

    [Test]
    public async Task LargeResultsSplitAtTheResponseByteLimitAndKeepActualOffsets()
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c", "d", "e", "f", "g"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            MaxResponseBytes = 1024
        });
        using var client = BridgeFixture.Client(app);
        using var unpaged = await client.GetAsync("/registry/dirs/g/files");
        await Assert.That(unpaged.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That((await BridgeFixture.Json(unpaged)).GetProperty("code").GetString()).IsEqualTo("too_large");

        var names = new List<string>();
        string? target = "/registry/dirs/g/files?limit=10";
        string? lastOffset = null;
        var pageCount = 0;
        var offset = 0;
        var previousOffset = 0;
        for (; target is not null && pageCount <= 7; pageCount++)
        {
            using var response = await client.GetAsync(target);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            await Assert.That(bytes.Length <= 1024).IsTrue();
            var current = (await BridgeFixture.Json(response)).EnumerateObject().Select(property => property.Name).ToArray();
            await Assert.That(current.Length > 0).IsTrue();
            names.AddRange(current);
            await AssertLink(response, "self", "7", offset.ToString(System.Globalization.CultureInfo.InvariantCulture), "10");
            var links = RegistryHttpLink.Parse(response.Headers.GetValues("Link"));
            if (pageCount == 0)
            {
                await Assert.That(links.Any(link => link.HasRelation("prev"))).IsFalse();
                await Assert.That(PageLink(response, "first").Parameters["offset"]).IsEqualTo("0");
                lastOffset = PageLink(response, "last").Parameters["offset"];
            }
            else
            {
                await Assert.That(PageLink(response, "prev").Parameters["offset"])
                    .IsEqualTo(previousOffset.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await Assert.That(PageLink(response, "last").Parameters["offset"]).IsEqualTo(lastOffset);
            }
            previousOffset = offset;
            offset += current.Length;
            var next = links.SingleOrDefault(link => link.HasRelation("next"));
            if (next is not null)
            {
                await Assert.That(next.Parameters["offset"]).IsEqualTo(offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else
            {
                await Assert.That(PageLink(response, "self").Parameters["offset"]).IsEqualTo(lastOffset);
            }
            target = next is null ? null : new Uri(next.Reference).PathAndQuery;
        }
        await Assert.That(target is null).IsTrue();
        await Assert.That(pageCount > 1).IsTrue();
        await Assert.That(string.Join(",", names)).IsEqualTo("a,b,c,d,e,f,g");
        await Assert.That(source.Opens).IsEqualTo(2);
        await Assert.That(source.Closes).IsEqualTo(2);
    }

    [Test]
    public async Task ByteLimitedDocumentPagesKeepInlinePointersInTheirOwnPage()
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c", "d", "e", "f", "g"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            MaxResponseBytes = 2048
        });
        using var client = BridgeFixture.Client(app);
        var names = new List<string>();
        string? target = "/registry/dirs/g/files$doc?inline=meta,versions&limit=10";
        var pageCount = 0;
        for (; target is not null && pageCount <= 7; pageCount++)
        {
            using var response = await client.GetAsync(target);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length <= 2048).IsTrue();
            var records = (await BridgeFixture.Json(response)).EnumerateObject().ToArray();
            await Assert.That(records.Length > 0).IsTrue();
            foreach (var record in records)
            {
                var pointer = "#/" + record.Name;
                names.Add(record.Name);
                await Assert.That(record.Value.GetProperty("self").GetString()).IsEqualTo(pointer);
                await Assert.That(record.Value.GetProperty("metaurl").GetString()).IsEqualTo(pointer + "/meta");
                await Assert.That(record.Value.GetProperty("versionsurl").GetString()).IsEqualTo(pointer + "/versions");
                var meta = record.Value.GetProperty("meta");
                await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo(pointer + "/meta");
                await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo(pointer + "/versions/v1");
                await Assert.That(record.Value.GetProperty("versions").GetProperty("v1").GetProperty("self").GetString())
                    .IsEqualTo(pointer + "/versions/v1");
            }
            var next = RegistryHttpLink.Parse(response.Headers.GetValues("Link")).SingleOrDefault(link => link.HasRelation("next"));
            target = next is null ? null : new Uri(next.Reference).PathAndQuery;
        }
        await Assert.That(target is null).IsTrue();
        await Assert.That(pageCount > 1).IsTrue();
        await Assert.That(string.Join(",", names)).IsEqualTo("a,b,c,d,e,f,g");
        await Assert.That(source.Opens).IsEqualTo(1);
        await Assert.That(source.Closes).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ByteLimitedPagesCombineSourceObjectsWithinTheirSeparateObjectBudget(bool independentlyCompiledModel)
    {
        var sources = new[]
        {
            new ControlledSource("one", "v1", ["a"]),
            new ControlledSource("two", "v1", ["b"]),
            new ControlledSource("three", "v1", ["c"]),
            new ControlledSource("four", "v1", ["d"])
        };
        var sourceSizes = new List<int>();
        if (independentlyCompiledModel)
        {
            foreach (var source in sources)
            {
                source.Model = RegistryModel.Compile(RegistryJson.Parse(BridgeFixture.ModelText));
            }
        }
        var registrations = sources.Select(source =>
        {
            var inner = source.Registration();
            return new FederationSourceRegistration(source.Name, FederationRepresentation.ApiView, async (budget, token) =>
            {
                source.Override = async (request, _) =>
                {
                    var result = await source.ReadDefault(request);
                    var bytes = System.Text.Encoding.UTF8.GetByteCount(result.Metadata.GetRawText());
                    budget.CheckObjectBytes(bytes);
                    sourceSizes.Add(bytes);
                    return result;
                };
                return await inner.Open(budget, token);
            });
        }).ToArray();
        await using var app = await BridgeFixture.StartAsync(registrations, PagingOptions with
        {
            MaxResponseBytes = 1024,
            ReadLimits = new FederationReadLimits(maxObjectBytes: 1024, maxResultBytes: 4096)
        });
        using var client = BridgeFixture.Client(app);
        var names = new List<string>();
        string? target = "/registry/dirs/g/files?limit=10";
        var pageCount = 0;
        for (; target is not null && pageCount <= sources.Length; pageCount++)
        {
            using var response = await client.GetAsync(target);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).Length <= 1024).IsTrue();
            names.AddRange((await BridgeFixture.Json(response)).EnumerateObject().Select(record => record.Name));
            var next = RegistryHttpLink.Parse(response.Headers.GetValues("Link")).SingleOrDefault(link => link.HasRelation("next"));
            target = next is null ? null : new Uri(next.Reference).PathAndQuery;
        }
        await Assert.That(target is null).IsTrue();
        await Assert.That(pageCount > 1).IsTrue();
        await Assert.That(string.Join(",", names)).IsEqualTo("a,b,c,d");
        await Assert.That(sourceSizes.Count > 0).IsTrue();
        await Assert.That(sourceSizes.Max() <= 1024).IsTrue();
        await Assert.That(sources.All(source => source.Opens == 1 && source.Closes == 1)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ARecordAtThePageByteLimitFitsAndOneByteLessRejectsBeforeCapture(bool escaped)
    {
        var padding = escaped ? new string('\u00E9', 250) + "\"\\" : new string('x', 1500);
        var source = PaddedSource(["a"], padding);
        await using var reference = await BridgeFixture.StartAsync([source.Registration()],
            PagingOptions with { MaxResponseBytes = 8192 });
        using var referenceClient = BridgeFixture.Client(reference);
        using var referencePage = await referenceClient.GetAsync("/registry/dirs/g/files?sort=fileid&limit=1");
        await Assert.That(referencePage.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var expected = await referencePage.Content.ReadAsByteArrayAsync();
        await Assert.That(expected.Length > 1024).IsTrue();
        await Assert.That((await BridgeFixture.Json(referencePage)).GetProperty("a").GetProperty("domain")
            .GetProperty("payload").GetString()).IsEqualTo(padding);

        await using var exact = await BridgeFixture.StartAsync([source.Registration()],
            PagingOptions with { MaxResponseBytes = expected.Length });
        using var exactClient = BridgeFixture.Client(exact);
        using var fits = await exactClient.GetAsync("/registry/dirs/g/files?sort=fileid&limit=1");
        await Assert.That(fits.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Convert.ToHexString(await fits.Content.ReadAsByteArrayAsync())).IsEqualTo(Convert.ToHexString(expected));
        await AssertLink(fits, "self", "1", "0", "1");

        await using var below = await BridgeFixture.StartAsync([source.Registration()],
            PagingOptions with { MaxResponseBytes = expected.Length - 1 });
        using var belowClient = BridgeFixture.Client(below);
        using var oversized = await belowClient.GetAsync("/registry/dirs/g/files?sort=fileid&limit=1");
        await Assert.That(oversized.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        var problem = await BridgeFixture.Json(oversized);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(problem.GetProperty("title").GetString()).IsEqualTo("One projected record exceeds the page byte limit.");
        await Assert.That(RegistryHttpLink.Parse(oversized.Headers.GetValues("Link")).Any(link => link.HasRelation("self"))).IsFalse();
    }

    [Test]
    [Arguments(1500)]
    [Arguments(131072)]
    public async Task OversizedRecordDoesNotConsumeCaptureCapacity(int paddingLength)
    {
        var source = PaddedSource(["a", "b"], new string('x', paddingLength), "a");
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            MaxResponseBytes = 1024,
            ReadLimits = new FederationReadLimits(maxWork: 2_000_000),
            PagingLimits = new BridgePagingLimits { MaxCaptures = 1 }
        });
        using var client = BridgeFixture.Client(app);
        using var oversized = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(oversized.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        var problem = await BridgeFixture.Json(oversized);
        await Assert.That(problem.GetProperty("code").GetString()).IsEqualTo("too_large");
        await Assert.That(problem.GetProperty("title").GetString()).IsEqualTo("One projected record exceeds the page byte limit.");
        await Assert.That(RegistryHttpLink.Parse(oversized.Headers.GetValues("Link")).Any(link =>
            link.HasRelation("self") || link.HasRelation("next") || link.HasRelation("prev") ||
            link.HasRelation("first") || link.HasRelation("last"))).IsFalse();

        using var fitting = await client.GetAsync("/registry/dirs/g/files?filter=fileid%3Db&limit=1");
        await Assert.That(fitting.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(string.Join(",", (await BridgeFixture.Json(fitting)).EnumerateObject().Select(property => property.Name)))
            .IsEqualTo("b");
        await AssertLink(fitting, "self", "1", "0", "1");
        await Assert.That(source.Opens).IsEqualTo(2);
        await Assert.That(source.Closes).IsEqualTo(2);
    }

    [Test]
    public async Task PagedResultOverMaterializationBudgetReturnsAnErrorWithoutPublishingPages()
    {
        var source = new ControlledSource("one", "v1", ["a", "b", "c", "d", "e"]);
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            MaxResponseBytes = 1024,
            ReadLimits = new FederationReadLimits(maxResultBytes: 1024)
        });
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("byte_limit");
        await Assert.That(RegistryHttpLink.Parse(response.Headers.GetValues("Link"))
            .Any(link => link.HasRelation("self") || link.HasRelation("next"))).IsFalse();
        await Assert.That(source.Opens).IsEqualTo(source.Closes);
    }

    [Test]
    public async Task CaptureExpiringDuringAuthorizationIsNotPublished()
    {
        var clock = new PageClock();
        var source = new ControlledSource("one", "v1", ["a", "b"]);
        var advanced = false;
        await using var app = await BridgeFixture.StartAsync([source.Registration()], PagingOptions with
        {
            TimeProvider = clock,
            QueryLimits = new RegistryQueryEvaluationLimits { MaxDuration = TimeSpan.FromMinutes(1) },
            PagingLimits = new BridgePagingLimits { Lifetime = TimeSpan.FromSeconds(10) },
            AuthorizeRetainedRead = (_, _, _, _) =>
            {
                if (!advanced) { clock.Advance(TimeSpan.FromSeconds(10)); advanced = true; }
                return ValueTask.FromResult(true);
            }
        });
        using var client = BridgeFixture.Client(app);
        using var response = await client.GetAsync("/registry/dirs/g/files?limit=1");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Gone);
        await Assert.That((await BridgeFixture.Json(response)).GetProperty("code").GetString()).IsEqualTo("cursor_expired");
        await Assert.That(RegistryHttpLink.Parse(response.Headers.GetValues("Link")).Any(link => link.HasRelation("next"))).IsFalse();
    }

    private static BridgeHostOptions PagingOptions => BridgeFixture.Options with
    {
        AuthorizeRetainedRead = static (_, _, _, _) => ValueTask.FromResult(true)
    };

    internal static Uri Next(HttpResponseMessage response) =>
        new(RegistryHttpLink.Parse(response.Headers.GetValues("Link")).Single(link => link.HasRelation("next")).Reference);

    private static RegistryHttpLink PageLink(HttpResponseMessage response, string relation) =>
        RegistryHttpLink.Parse(response.Headers.GetValues("Link")).Single(link => link.HasRelation(relation));

    private static ControlledSource PaddedSource(string[] ids, string padding, string? only = null)
    {
        var source = new ControlledSource("one", "v1", ids);
        source.Override = async (request, _) =>
        {
            var result = await source.ReadDefault(request);
            if (result.Metadata.ValueKind != JsonValueKind.Object) { return result; }
            var envelope = JsonNode.Parse(result.Metadata.GetRawText())!.AsObject();
            if (envelope["entity"] is JsonObject entity) { Pad(entity); }
            if (envelope["entities"] is JsonObject entities)
            {
                foreach (var member in entities)
                {
                    if (member.Value is JsonObject value) { Pad(value); }
                }
            }
            return FederationReadResult.FromMetadata(result.SelectedXid, result.Context,
                RegistryJson.Parse(envelope.ToJsonString()).RootElement);
        };
        return source;

        void Pad(JsonObject value)
        {
            if (value["domain"] is JsonObject domain &&
                (only is null || value["fileid"]?.GetValue<string>() == only))
            {
                domain["payload"] = padding;
            }
        }
    }

    private static async Task AssertLink(HttpResponseMessage response, string relation, string count, string offset, string limit)
    {
        var link = PageLink(response, relation);
        await Assert.That(link.Parameters["count"]).IsEqualTo(count);
        await Assert.That(link.Parameters["offset"]).IsEqualTo(offset);
        await Assert.That(link.Parameters["limit"]).IsEqualTo(limit);
    }

    private sealed class PageClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 9, 12, 0, 0, 0, TimeSpan.Zero) + TimeSpan.FromTicks(_ticks);
        internal void Advance(TimeSpan duration) => _ticks += duration.Ticks;
    }
}
