// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.AspNetCore.Tests;

public class RegistryQueryHttpTests
{
    [Test]
    public async Task FilteredLinksReplayNullNamedGroupsAndResourcesWithoutMatchingMissingValues()
    {
        await using var host = await HttpTests.TestHost.StartAsync(useBoundPublicRoot: true);
        using var write = await host.Client.PutAsync("/", Json("""
            {"teams":{"null":{"notes":{"null":{"versions":{"Null":{"name":"selected"},"other":{"name":"ignored"}}},
              "other":{"name":"ignored"}}},"other":{"notes":{"null":{"name":"ignored"}}}}}
            """));
        await Assert.That(write.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var parent = RegistryJson.Parse(await host.Client.GetByteArrayAsync("/?filter=teams.notes.versions.name%3Dselected")).RootElement;
        foreach (var collection in new[] { "teams", "notes", "versions" })
        {
            await Assert.That(parent.GetProperty(collection + "count").GetInt32()).IsEqualTo(1);
            var url = parent.GetProperty(collection + "url").GetString()!;
            var page = RegistryJson.Parse(await host.Client.GetByteArrayAsync(url)).RootElement;
            var member = page.EnumerateObject().Single();
            await Assert.That(member.Name).IsEqualTo(collection == "versions" ? "Null" : "null");
            parent = member.Value;
        }
        await Assert.That(parent.GetProperty("name").GetString()).IsEqualTo("selected");
        var absent = RegistryJson.Parse(await host.Client.GetByteArrayAsync("/teams?filter=teamid%3Dnull")).RootElement;
        await Assert.That(absent.EnumerateObject()).IsEmpty();
    }

    [Test]
    [Arguments("rank", "a,d", "b,c")]
    [Arguments("rank%3Dasc", "a,d", "b,c")]
    [Arguments("rank%3Ddesc", "c,b", "d,a")]
    public async Task PrimerSortedMapsRetainWireOrderWithinAndAcrossPages(string sort, string firstOrder, string secondOrder)
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var updated = await host.Client.PatchAsync("/registry/things/d", Json("""{"rank":5}"""));
        await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var whole = await host.Client.GetAsync($"/registry/things?sort={sort}&limit=4");
        using var first = await host.Client.GetAsync($"/registry/things?sort={sort}&limit=2");
        using var second = await host.Follow(Links(first)["next"].Target);
        await Assert.That(whole.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await first.Content.ReadAsByteArrayAsync())).IsEqualTo(firstOrder);
        await Assert.That(Ids(await second.Content.ReadAsByteArrayAsync())).IsEqualTo(secondOrder);
        await Assert.That(Ids(await whole.Content.ReadAsByteArrayAsync())).IsEqualTo(firstOrder + "," + secondOrder);
        await Assert.That(Links(second).ContainsKey("next")).IsFalse();
    }

    [Test]
    public async Task PrimerBinaryAttributeUsesCanonicalBase64OnTheWireAndRejectsAnInvalidMutationAtomically()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"attributes":{"packet":{"type":"binary"}}}"""));
        await using var host = await HttpTests.TestHost.StartAsync(model: model);
        using var written = await host.Client.PatchAsync("/", Json("""{"packet":"+/8="}"""));
        await Assert.That(written.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var before = RegistryJson.Parse(await written.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(before.GetProperty("packet").GetString()).IsEqualTo("+/8=");
        using var invalid = await host.Client.PatchAsync("/", Json("""{"packet":"+/9=","name":"should not commit"}"""));
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        using var reopened = await host.Client.GetAsync("/");
        var after = RegistryJson.Parse(await reopened.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(after.GetProperty("packet").GetString()).IsEqualTo("+/8=");
        await Assert.That(after.GetProperty("epoch").GetRawText()).IsEqualTo(before.GetProperty("epoch").GetRawText());
        await Assert.That(after.TryGetProperty("name", out _)).IsEqualTo(before.TryGetProperty("name", out _));
    }

    [Test]
    public async Task HttpBinaryFilterPreservesBase64PunctuationAndCaseAcrossPagination()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"things":{"singular":"thing","attributes":{"packet":{"type":"binary"}}}}}"""));
        await using var host = await HttpTests.TestHost.StartAsync(model: model, allowCapabilityUpdates: true, useBoundPublicRoot: true);
        using var created = await host.Client.PostAsync("/things", Json(
            """{"a":{"packet":"A+8="},"b":{"packet":"a+8="},"c":{"packet":"A+8="}}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var capabilities = await host.Client.PatchAsync("/capabilities", Json("""{"pagination":true}"""));
        await Assert.That(capabilities.StatusCode).IsEqualTo(HttpStatusCode.OK);

        using var first = await host.Client.GetAsync("/things?filter=packet%3DA%2B8%3D&limit=1");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await first.Content.ReadAsByteArrayAsync())).IsEqualTo("a");
        await Assert.That(first.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("2");
        var next = Links(first)["next"].Target;
        using var second = await host.Client.GetAsync(next);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await second.Content.ReadAsByteArrayAsync())).IsEqualTo("c");
        await Assert.That(Links(second).ContainsKey("next")).IsFalse();

        using var invalid = await host.Client.GetAsync("/things?filter=packet%3DA%2B9%3D");
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task PaginationExpiryUsesHttpDateAndKeepsTheOriginalDeadline()
    {
        var clock = new QueryClock();
        await using var host = await QueryHost.Start(clock: clock, queryLimits: new() { CursorLifetime = TimeSpan.FromMinutes(1) });
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things?limit=1");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(first.Content.Headers.GetValues("Expires").Single()).IsEqualTo("Tue, 01 Jan 2030 00:01:00 GMT");
        clock.Advance(TimeSpan.FromSeconds(10));
        using var second = await host.Follow(Links(first)["next"].Target);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(second.Content.Headers.GetValues("Expires").Single()).IsEqualTo("Tue, 01 Jan 2030 00:01:00 GMT");
        clock.Advance(TimeSpan.FromSeconds(50));
        using var expired = await host.Follow(Links(second)["next"].Target);
        await Assert.That(expired.StatusCode).IsEqualTo(HttpStatusCode.Gone);
    }

    [Test]
    public async Task EscapedGroupIdsSurviveOpaqueHttpContinuationWithoutPathReinterpretation()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"things":{"singular":"thing","resources":{"items":{"singular":"item","hasdocument":false}}}}}
            """));
        await using var host = await HttpTests.TestHost.StartAsync(model: model, httpOptions: new() { MountPath = "/registry" },
            allowCapabilityUpdates: true);
        using var created = await host.Client.PostAsync("/registry/things/g%40one/items", Json("""{"a":{},"b":{}}"""));
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var pagination = await host.Client.PatchAsync("/registry/capabilities", Json("""{"pagination":true}"""));
        await Assert.That(pagination.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var first = await host.Client.GetAsync("/registry/things/g%40one/items?limit=1");
        var next = Links(first)["next"].Target;
        await Assert.That(next.AbsoluteUri.StartsWith("https://public.example/registry/things/g%40one/items?cursor=", StringComparison.Ordinal)).IsTrue();
        var local = new Uri(host.Client.BaseAddress!.AbsoluteUri.TrimEnd('/') + next.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped));
        using var retained = await host.Client.GetAsync(local);
        await Assert.That(retained.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await retained.Content.ReadAsByteArrayAsync())).IsEqualTo("b");
        await Assert.That(retained.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("2");
    }

    [Test]
    public async Task RawHttpFilterSortAndOpaqueLinksUseTrustedMountCountAndExpiry()
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/registry/things?filter=rank%3E%3D2&sort=rank%3Ddesc&limit=1");
        request.Headers.Host = "attacker.invalid";
        using var first = await host.Client.SendAsync(request);
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await first.Content.ReadAsByteArrayAsync())).IsEqualTo("c");
        await Assert.That(first.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("3");
        var links = Links(first);
        await Assert.That(links["next"].Count).IsEqualTo(3UL);
        await Assert.That(links["next"].Target.AbsoluteUri.StartsWith("https://public.example/registry/things?cursor=", StringComparison.Ordinal)).IsTrue();
        await Assert.That(links["next"].Target.Query.Contains("filter", StringComparison.Ordinal)).IsFalse();
        await Assert.That(links.ContainsKey("prev")).IsFalse();
        await Assert.That(first.Content.Headers.Expires).IsNotNull();
        using var change = await host.Client.PatchAsync("/registry/things/b", Json("""{"rank":1000,"name":"changed"}"""));
        await Assert.That(change.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var second = await host.Follow(links["next"].Target);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var data = RegistryJson.Parse(await second.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(data.EnumerateObject().Single().Name).IsEqualTo("b");
        await Assert.That(data.GetProperty("b").GetProperty("rank").GetInt32()).IsEqualTo(10);
        await Assert.That(second.Content.Headers.Expires).IsEqualTo(first.Content.Headers.Expires);
        using var last = await host.Follow(Links(second)["next"].Target);
        await Assert.That(Ids(await last.Content.ReadAsByteArrayAsync())).IsEqualTo("a");
        await Assert.That(last.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("3");
        await Assert.That(Links(last).ContainsKey("next")).IsFalse();
    }

    [Test]
    public async Task ServerPageLimitAppliesToCollectionsButNotTheirOwningRegistry()
    {
        await using var host = await QueryHost.Start(queryLimits: new() { MaxPageRecords = 2 });
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await first.Content.ReadAsByteArrayAsync())).IsEqualTo("a,b");
        var links = Links(first);
        await Assert.That(links["self"].Count).IsEqualTo(4UL);
        await Assert.That(links["self"].Limit).IsEqualTo((ulong?)2);
        using var second = await host.Follow(links["next"].Target);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await second.Content.ReadAsByteArrayAsync())).IsEqualTo("c,d");
        await Assert.That(Links(second).ContainsKey("next")).IsFalse();

        using var owner = await host.Client.GetAsync("/registry?inline=things");
        await Assert.That(owner.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Links(owner)).IsEmpty();
        var root = RegistryJson.Parse(await owner.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(root.GetProperty("thingscount").GetInt32()).IsEqualTo(4);
        await Assert.That(root.GetProperty("things").EnumerateObject().Select(static entry => entry.Name))
            .IsEquivalentTo(["a", "b", "c", "d"], StringComparer.Ordinal);
    }

    [Test]
    public async Task SelfLinkCarriesCountOffsetAndRequestedLimitForEachFrozenHttpPage()
    {
        await using var host = await QueryHost.Start(queryLimits: new() { MaxPageRecords = 2 });
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things?limit=100");
        var firstLinks = Links(first);
        await Assert.That(firstLinks["self"].Count).IsEqualTo(4UL);
        await Assert.That(firstLinks["self"].Offset).IsEqualTo((ulong?)0);
        await Assert.That(firstLinks["self"].Limit).IsEqualTo((ulong?)100);
        await Assert.That(firstLinks["self"].Target).IsEqualTo(firstLinks["first"].Target);
        await Assert.That(firstLinks["next"].Offset).IsNull();
        await Assert.That(firstLinks["next"].Limit).IsNull();
        foreach (var link in firstLinks.Values)
        {
            await Assert.That(link.Count).IsEqualTo(4UL);
        }

        using var changed = await host.Client.PatchAsync("/registry/things/a", Json("""{"name":"changed"}"""));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var added = await host.Client.PutAsync("/registry/things/e", Json("""{"name":"added after capture"}"""));
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.Created);
        using var replay = await host.Follow(firstLinks["self"].Target);
        await Assert.That(RegistryJson.Parse(await replay.Content.ReadAsByteArrayAsync()).RootElement
            .GetProperty("a").GetProperty("name").GetString()).IsEqualTo("Alpha");
        await Assert.That(replay.Content.Headers.Expires).IsEqualTo(first.Content.Headers.Expires);
        foreach (var link in Links(replay).Values)
        {
            await Assert.That(link.Count).IsEqualTo(4UL);
        }

        using var second = await host.Follow(firstLinks["next"].Target);
        var secondLinks = Links(second);
        await Assert.That(secondLinks["self"].Count).IsEqualTo(4UL);
        await Assert.That(secondLinks["self"].Offset).IsEqualTo((ulong?)2);
        await Assert.That(secondLinks["self"].Limit).IsEqualTo((ulong?)100);
        await Assert.That(secondLinks["self"].Target).IsEqualTo(secondLinks["last"].Target);
        foreach (var link in secondLinks.Values)
        {
            await Assert.That(link.Count).IsEqualTo(4UL);
        }
        using var head = await host.Follow(secondLinks["self"].Target, HttpMethod.Head);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(Links(head)["self"].Offset).IsEqualTo((ulong?)2);
        await Assert.That(Links(head)["self"].Limit).IsEqualTo((ulong?)100);
    }

    [Test]
    public async Task AlternatePaginationLinksReplayTheSameFrozenSetInBothDirections()
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things?sort=rank%3Ddesc&limit=1");
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var start = Links(first);
        await Assert.That(start.ContainsKey("prev")).IsFalse();
        await Assert.That(start["first"].Target).IsEqualTo(start["self"].Target);

        using var changed = await host.Client.PatchAsync("/registry/things/a", Json("""{"name":"changed","rank":1000}"""));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var last = await host.Follow(start["last"].Target);
        await Assert.That(last.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var end = Links(last);
        await Assert.That(end.ContainsKey("next")).IsFalse();
        await Assert.That(end["self"].Offset).IsEqualTo(3UL);
        await Assert.That(end["first"].Target).IsEqualTo(start["self"].Target);
        await Assert.That(end["self"].Target).IsEqualTo(start["last"].Target);

        using var previous = await host.Follow(end["prev"].Target);
        await Assert.That(previous.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var preceding = Links(previous);
        await Assert.That(preceding["self"].Offset).IsEqualTo(2UL);
        await Assert.That(preceding["next"].Target).IsEqualTo(end["self"].Target);
        await Assert.That(preceding["next"].Count).IsEqualTo(4UL);
        await Assert.That(previous.Content.Headers.Expires).IsEqualTo(first.Content.Headers.Expires);

        using var replay = await host.Follow(end["first"].Target);
        await Assert.That(replay.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await replay.Content.ReadAsStringAsync()).IsEqualTo(await first.Content.ReadAsStringAsync());
        await Assert.That(Links(replay).ContainsKey("prev")).IsFalse();
    }

    [Test]
    public async Task SinglePageSelfLinkUsesTheRequestContextAndReflectsLaterWrites()
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/registry/things?filter=name%3DAlpha&limit=1");
        request.Headers.Host = "attacker.invalid";
        using var first = await host.Client.SendAsync(request);
        await Assert.That(first.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var field = first.Headers.GetValues("Link").Single();
        await Assert.That(field.Contains("<>;rel=self;count=1;offset=0;limit=1", StringComparison.Ordinal)).IsTrue();
        await Assert.That(field.Contains("attacker.invalid", StringComparison.Ordinal)).IsFalse();
        var self = Links(first)["self"];
        await Assert.That(Links(first).Count).IsEqualTo(1);
        await Assert.That(self.Target).IsEqualTo(first.RequestMessage!.RequestUri);
        await Assert.That(first.Content.Headers.Expires).IsNull();
        using var head = await host.Follow(self.Target, HttpMethod.Head);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        var headSelf = Links(head)["self"];
        await Assert.That(headSelf.Target).IsEqualTo(self.Target);
        await Assert.That(headSelf.Count).IsEqualTo(1UL);
        await Assert.That(headSelf.Offset).IsEqualTo((ulong?)0);
        await Assert.That(headSelf.Limit).IsEqualTo((ulong?)1);
        await Assert.That(head.Content.Headers.Expires).IsNull();
        using var replay = await host.Follow(self.Target);
        await Assert.That(Ids(await replay.Content.ReadAsByteArrayAsync())).IsEqualTo("a");

        using var changed = await host.Client.PatchAsync("/registry/things/a", Json("""{"name":"changed"}"""));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        using var empty = await host.Follow(self.Target);
        var emptySelf = Links(empty)["self"];
        await Assert.That(emptySelf.Count).IsEqualTo(0UL);
        await Assert.That(emptySelf.Offset).IsNull();
        await Assert.That(emptySelf.Limit).IsEqualTo((ulong?)1);
        await Assert.That(empty.Headers.GetValues("Link").Single().Contains(";offset=", StringComparison.Ordinal)).IsFalse();
        await Assert.That(empty.Content.Headers.Expires).IsNull();
    }

    [Test]
    public async Task RawRepeatedFiltersAreOrAndQuotedValuesAreNotSqlLiterals()
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var response = await host.Client.GetAsync(
            "/registry/things?filter=rank%3E1,active%3Dfalse&filter=name%3DbEtA&filter=name%3DAlpha");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(Ids(await response.Content.ReadAsByteArrayAsync())).IsEqualTo("a,b");
        await Assert.That(response.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("2");
        using var quoted = await host.Client.GetAsync("/registry/things?filter=name%3D%22Beta%22");
        await Assert.That(Ids(await quoted.Content.ReadAsByteArrayAsync())).IsEqualTo("");
        await Assert.That(quoted.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("0");
    }

    [Test]
    public async Task AlteredForgedAndExpiredContinuationsAreExplicitProblems()
    {
        var clock = new QueryClock();
        await using var host = await QueryHost.Start(clock: clock);
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things?limit=1");
        var next = Links(first)["next"].Target;
        using var changed = await host.Follow(new Uri(next.AbsoluteUri + "&sort=name"));
        await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await changed.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo("bad_cursor");
        using var forged = await host.Client.GetAsync("/registry/things?cursor=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        await Assert.That(forged.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        clock.Advance(TimeSpan.FromMinutes(2));
        using var expired = await host.Follow(next);
        await Assert.That(expired.StatusCode).IsEqualTo(HttpStatusCode.Gone);
        await Assert.That(RegistryJson.Parse(await expired.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo("cursor_expired");
    }

    [Test]
    public async Task CurrentAuthorizationIsRecheckedForRetainedHttpPages()
    {
        var policy = new QueryPolicy();
        await using var host = await QueryHost.Start(policy: policy);
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things?limit=1");
        policy.Revoked.Add("/things/b");
        using var blocked = await host.Follow(Links(first)["next"].Target);
        await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        var body = RegistryJson.Parse(await blocked.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetProperty("code").GetString()).IsEqualTo("forbidden");
        await Assert.That(body.TryGetProperty("b", out _)).IsFalse();
    }

    [Test]
    public async Task MetadataDocumentProjectionAndHeadKeepPageRepresentationStable()
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var first = await host.Client.GetAsync("/registry/things$doc?limit=1&inline=*");
        var firstMetadata = RegistryJson.Parse(await first.Content.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(firstMetadata.GetProperty("a").GetProperty("self").GetString()).IsEqualTo("#/a");
        var next = Links(first)["next"].Target;
        using var page = await host.Follow(next);
        await Assert.That(RegistryJson.Parse(await page.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("b").GetProperty("self").GetString()).IsEqualTo("#/b");
        using var head = await host.Follow(next, HttpMethod.Head);
        await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await head.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(0);
        await Assert.That(head.Content.Headers.ContentLength).IsEqualTo(page.Content.Headers.ContentLength);
        await Assert.That(head.Headers.GetValues("xRegistry-count").Single()).IsEqualTo("4");
    }

    [Test]
    [Arguments("limit=0", "bad_flag")]
    [Arguments("limit=18446744073709551616", "bad_flag")]
    [Arguments("sort=rank&sort=name", "bad_sort")]
    [Arguments("sort=unknown", "bad_sort")]
    [Arguments("filter=active%3DTRUE", "bad_filter")]
    public async Task InvalidQueryCasesHaveIndependent400Errors(string query, string code)
    {
        await using var host = await QueryHost.Start();
        await host.Seed();
        using var response = await host.Client.GetAsync("/registry/things?" + query);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(RegistryJson.Parse(await response.Content.ReadAsByteArrayAsync()).RootElement.GetProperty("code").GetString()).IsEqualTo(code);
    }

    private static string Ids(byte[] json) => string.Join(',', RegistryJson.Parse(json).RootElement.EnumerateObject().Select(static property => property.Name));
    private static StringContent Json(string value) => new(value, Encoding.UTF8, "application/json");

    private static Dictionary<string, (Uri Target, ulong Count, ulong? Offset, ulong? Limit)> Links(HttpResponseMessage response)
    {
        var result = new Dictionary<string, (Uri, ulong, ulong?, ulong?)>(StringComparer.Ordinal);
        foreach (var field in response.Headers.GetValues("Link").SelectMany(static value => value.Split(", ")))
        {
            var parts = field.Split(';');
            var relation = parts.Single(static part => part.StartsWith("rel=", StringComparison.Ordinal))[4..];
            if (relation == "xregistry-root")
            {
                continue;
            }

            var target = new Uri(response.RequestMessage!.RequestUri!, parts[0][1..^1]);
            result.Add(relation, (target,
                ulong.Parse(parts.Single(static part => part.StartsWith("count=", StringComparison.Ordinal))[6..], CultureInfo.InvariantCulture),
                Optional("offset="), Optional("limit=")));

            ulong? Optional(string prefix)
            {
                var part = parts.SingleOrDefault(value => value.StartsWith(prefix, StringComparison.Ordinal));
                return part is null ? null : ulong.Parse(part[prefix.Length..], CultureInfo.InvariantCulture);
            }
        }

        return result;
    }

    private sealed class QueryClock : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class QueryPolicy : IRegistryAuthorizationPolicy
    {
        internal HashSet<string> Revoked { get; } = new(StringComparer.Ordinal);
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(access != RegistryAccess.Read || !Revoked.Contains(path.EscapedPath));
    }

    private sealed class QueryHost(WebApplication application, HttpClient client) : IAsyncDisposable
    {
        internal HttpClient Client { get; } = client;
        internal static async Task<QueryHost> Start(TimeProvider? clock = null, QueryPolicy? policy = null,
            RegistryQueryLimits? queryLimits = null)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Development", Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var application = builder.Build();
            application.Use(async (context, next) =>
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "isolated-query-test")], "test"));
                await next(context);
            });
            var model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"things":{"singular":"thing","attributes":{"rank":{"type":"decimal"},"active":{"type":"boolean"}}}}}
                """));
            var engine = new RegistryEngine(new()
            {
                RegistryId = "query-http",
                PublicRoot = new Uri("https://public.example/registry"),
                Model = model,
                AllowCapabilityUpdates = true,
                TimeProvider = clock ?? TimeProvider.System,
                QueryLimits = queryLimits ?? new()
            }, new InMemoryRegistryPersistence(), policy ?? new());
            application.MapXRegistry(engine, new() { MountPath = "/registry" });
            await application.StartAsync();
            var address = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var client = new HttpClient { BaseAddress = new Uri(address) };
            using var pagination = await client.PatchAsync("/registry/capabilities", Json("""{"pagination":true}"""));
            await Assert.That(pagination.StatusCode).IsEqualTo(HttpStatusCode.OK);
            return new(application, client);
        }

        internal async Task Seed()
        {
            using var result = await Client.PutAsync("/registry", Json("""
                {"things":{"a":{"name":"Alpha","rank":2,"active":false},"b":{"name":"Beta","rank":10,"active":true},
                  "c":{"name":"Gamma","rank":30,"active":true},"d":{"description":""}}}
                """));
            await Assert.That(result.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        internal Task<HttpResponseMessage> Follow(Uri uri, HttpMethod? method = null)
        {
            var local = new Uri(Client.BaseAddress!.AbsoluteUri.TrimEnd('/') + uri.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped));
            return Client.SendAsync(new HttpRequestMessage(method ?? HttpMethod.Get, local));
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await application.StopAsync();
            await application.DisposeAsync();
        }
    }
}
