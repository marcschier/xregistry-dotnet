// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Client;
using XRegistry.Http;
using XRegistry.Models;

namespace XRegistry.Federation.Tests;

public class HttpFederationReadSourceTests
{
    private static readonly string[] s_multipleLocations =
        ["https://first.example/api.json", "https://second.example/api.json"];

    internal const string ModelSource = """
        {"groups":{"documents":{"singular":"document","resources":{"assets":{"singular":"asset"}}},
        "categories":{"singular":"category","resources":{"registries":{"singular":"registry","hasdocument":false}}}}}
        """;

    [Test]
    [Arguments("filtered")]
    [Arguments("case-only")]
    [Arguments("disabled")]
    [Arguments("unsupported")]
    [Arguments("wildcard")]
    public async Task LiveWotLookupChecksAllCandidatePagesAndExactIdentity(string scenario)
    {
        const string collection = "/thingmodelgroups/team/thingmodels";
        var identity = scenario == "wildcard" ? "urn:example:lamp*" : "urn:example:lamp+test";
        var queries = new List<string>();
        var model = WotRegistryProfiles.Compile(WotVersionProfile.SemVer);
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/mount/", () => Json(new JsonObject
            {
                ["registryid"] = "test", ["specversion"] = "1.0-rc4", ["xid"] = "/", ["epoch"] = 1,
                ["model"] = JsonNode.Parse(model.EffectiveModel.RootElement.GetRawText()),
                ["modelsource"] = JsonNode.Parse(model.Source.RootElement.GetRawText()),
                ["capabilities"] = new JsonObject { ["flags"] = scenario == "unsupported" ? new JsonArray() : new JsonArray("filter") }
            }.ToJsonString()));
            app.MapGet("/mount" + collection + "$doc", (HttpContext context) =>
            {
                queries.Add(context.Request.QueryString.Value ?? "");
                var next = context.Request.Query.ContainsKey("page");
                if (!next) { context.Response.Headers.Link = "<?page=2>;rel=next"; }
                var id = next ? "second" : "first";
                return Json(new JsonObject
                {
                    [id] = new JsonObject
                    {
                        ["thingmodelid"] = id, ["xid"] = collection + "/" + id, ["self"] = "#/" + id
                    }
                }.ToJsonString());
            });
            app.MapGet("/mount" + collection + "/{id}/meta$doc", (string id) =>
                Json(new JsonObject
                {
                    ["xid"] = collection + "/" + id + "/meta", ["self"] = "#", ["defaultversionid"] = "1.0.0",
                    ["thingmodelid"] = id
                }.ToJsonString()));
            app.MapGet("/mount" + collection + "/{id}/versions/1.0.0$doc", (string id) =>
                Json(new JsonObject
                {
                    ["xid"] = collection + "/" + id + "/versions/1.0.0", ["self"] = "#",
                    ["thingmodelid"] = id, ["versionid"] = "1.0.0",
                    ["wotid"] = scenario == "case-only" ? identity.ToUpperInvariant() : identity
                }.ToJsonString()));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true },
            new() { FilterWotCandidates = scenario != "disabled" });
        Task<WotResolvedDocument> Resolve() => WotRegistryResolver.ResolveAsync(source, collection,
            new(identity, WotReferenceTargetKind.ThingModel, WotReferenceOperator.ThingModel)).AsTask();
        if (scenario == "case-only")
        {
            var failure = await Assert.ThrowsAsync<RegistryException>(async () => await Resolve());
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("not-found");
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () => await Resolve());
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
        }
        await Assert.That(queries.Count).IsEqualTo(2);
        await Assert.That(queries[0]).IsEqualTo(scenario is "filtered" or "case-only"
            ? "?filter=" + Uri.EscapeDataString("wotid=" + identity) : "");
        await Assert.That(queries[1]).IsEqualTo("?page=2");
    }

    [Test]
    [Arguments("/documents/group:one/assets/item@stable/versions/v:1")]
    [Arguments("/documents/group%3Aone/assets/item%40stable/versions/v%3A1")]
    public async Task EncodedAndLiteralReservedIdsPreserveOneTypedHttpIdentity(string target)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/group:one/assets/item@stable/versions/v:1$details", () => Json(
                """{"xid":"/documents/group%3Aone/assets/item%40stable/versions/v%3A1","self":"https://registry.example/documents/group%3Aone/assets/item%40stable/versions/v%3A1$details","documenturl":"https://registry.example/documents/group%3Aone/assets/item%40stable/versions/v%3A1","assetid":"item@stable","versionid":"v:1"}"""));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Entity, target,
            representation: FederationRepresentation.ApiView));
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("xid").GetString())
            .IsEqualTo("/documents/group%3Aone/assets/item%40stable/versions/v%3A1");
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("assetid").GetString()).IsEqualTo("item@stable");
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("versionid").GetString()).IsEqualTo("v:1");
    }

    [Test]
    public async Task BootstrapChecksVersionAndReadsChosenDefaultByExplicitVersionUnderTheMount()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/meta", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                return Json("""{"xid":"/documents/main/assets/item/meta","assetid":"item","defaultversionid":"v1","epoch":9}""");
            });
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                context.Response.Headers.ETag = "\"document-1\"";
                context.Response.Headers["xRegistry-versionid"] = "v1";
                return Results.Bytes([0, 255, 10, 13], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/item"));

        await Assert.That(source.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(source.Context.IsImmutable).IsFalse();
        await Assert.That(source.Context.Revision).IsNull();
        await Assert.That(result.SelectedXid).IsEqualTo("/documents/main/assets/item/versions/v1");
        await Assert.That(result.Document!.ContentType).IsEqualTo("application/octet-stream");
        using var bytes = result.Document.OpenRead();
        using var output = new MemoryStream();
        await bytes.CopyToAsync(output);
        await Assert.That(Convert.ToHexString(output.ToArray())).IsEqualTo("00FF0A0D");
        await Assert.That(paths.Contains("/mount/documents/main/assets/item")).IsFalse();
        await Assert.That(paths.Count(path => path == "/mount/documents/main/assets/item/meta")).IsEqualTo(2);
        await Assert.That(source.Observations.Any(observation => observation.ETag == "\"document-1\"")).IsTrue();
    }

    [Test]
    public async Task ValidatorsRemainSpecificToTheObservedHttpRepresentation()
    {
        const string xid = "/documents/main/assets/item/versions/v1";
        const string details = "/mount" + xid + "$details";
        var headersSent = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet(details, (HttpContext context) => Metadata(context, false));
            app.MapGet("/mount" + xid + "$doc", (HttpContext context) => Metadata(context, true));
            IResult Metadata(HttpContext context, bool doc)
            {
                RecordConditions(context);
                context.Response.Headers.ETag = doc ? "W/\"view\"" : "\"api\"";
                context.Response.Headers.Append("xRegistry-txid", doc ? "view" : "api-correlation");
                if (doc) { context.Response.Headers.Append("xRegistry-txid", "view"); }
                context.Response.Headers.CacheControl = "private, no-store";
                return doc ? Json("""{"xid":"/documents/main/assets/item/versions/v1","self":"#","versionid":"v1"}""")
                    : Json("""{"xid":"/documents/main/assets/item/versions/v1","self":"https://registry.example/documents/main/assets/item/versions/v1$details","documenturl":"https://registry.example/documents/main/assets/item/versions/v1","versionid":"v1"}""");
            }
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                RecordConditions(context);
                context.Response.Headers.ETag = "\"gzip-content\"";
                context.Response.Headers.ContentEncoding = "gzip";
                context.Response.Headers.Vary = "Accept-Encoding";
                using var buffer = new MemoryStream();
                using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
                {
                    gzip.Write("raw bytes"u8);
                }
                return Results.Bytes(buffer.ToArray(), "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true, EnableContentDecoding = true });
        await source.ReadAsync(new(FederationOperation.Entity, xid, representation: FederationRepresentation.ApiView));
        var api = source.LastCapture!;
        await source.ReadAsync(new(FederationOperation.Entity, xid, representation: FederationRepresentation.DocumentView));
        var view = source.LastCapture!;
        var result = await source.ReadAsync(new(FederationOperation.Document, xid));
        var raw = source.LastCapture!;
        await Assert.That(api.RegistryRoot).IsEqualTo(new Uri(new Uri(app.Urls.Single()), "/mount/").AbsoluteUri);
        await Assert.That(api.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(api.Request.Representation).IsEqualTo(FederationRepresentation.ApiView);
        await Assert.That(view.Request.Representation).IsEqualTo(FederationRepresentation.DocumentView);
        await Assert.That(raw.Request.Operation).IsEqualTo(FederationOperation.Document);
        await Assert.That(raw.RequestedSnapshotDigest).IsNull();
        await Assert.That(raw.SelectedXid).IsEqualTo(xid);
        await Assert.That(raw.IsComplete).IsTrue();
        await Assert.That(api.ObservationStart + api.ObservationCount).IsEqualTo(view.ObservationStart);
        await Assert.That(view.ObservationStart + view.ObservationCount).IsEqualTo(raw.ObservationStart);
        await Assert.That(source.Observations[api.ObservationStart].ETag).IsEqualTo("\"api\"");
        await Assert.That(source.Observations[view.ObservationStart].ETag).IsEqualTo("W/\"view\"");
        using var body = result.Document!.OpenRead();
        using var reader = new StreamReader(body);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("raw bytes");
        var observations = source.Observations.Where(entry => entry.SelectedXid == xid).ToArray();
        await Assert.That(observations.Length).IsEqualTo(3);
        await Assert.That(observations[0].RequestUri.PathAndQuery).IsEqualTo(details);
        await Assert.That(observations[0].ETag).IsEqualTo("\"api\"");
        await Assert.That(observations[0].TransactionId).IsEqualTo("api-correlation");
        await Assert.That(observations[0].HasInvalidTransactionId).IsFalse();
        await Assert.That(observations[1].RequestUri.PathAndQuery).IsEqualTo("/mount" + xid + "$doc");
        await Assert.That(observations[1].ETag).IsEqualTo("W/\"view\"");
        await Assert.That(observations[1].TransactionId).IsNull();
        await Assert.That(observations[1].HasInvalidTransactionId).IsTrue();
        await Assert.That(observations[1].CacheControl).Contains("no-store");
        await Assert.That(observations[2].RequestUri.PathAndQuery).IsEqualTo("/mount" + xid);
        await Assert.That(observations[2].ETag).IsEqualTo("\"gzip-content\"");
        await Assert.That(observations[2].TransactionId).IsNull();
        await Assert.That(observations[2].HasInvalidTransactionId).IsFalse();
        await Assert.That(observations[2].Vary).IsEqualTo("Accept-Encoding");
        await Assert.That(observations[2].ContentEncoding).IsEqualTo("gzip");
        await Assert.That(source.Context.Revision).IsNull();
        await Assert.That(headersSent).IsEmpty();

        void RecordConditions(HttpContext context)
        {
            headersSent.AddRange(context.Request.Headers.Keys.Where(name =>
                name.StartsWith("If-", StringComparison.OrdinalIgnoreCase) || name.Equals("Range", StringComparison.OrdinalIgnoreCase)));
        }
    }

    [Test]
    public async Task InterruptedVersionBodyFailsWithoutReturningPartialDocumentBytes()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", async (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                context.Response.ContentLength = 4;
                await context.Response.Body.WriteAsync(new byte[] { 1 }, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new XRegistryHttpClientOptions { AllowLoopbackHttp = true });
        var failure = await Check.Error(() => source.ReadAsync(new(FederationOperation.Document,
            "/documents/main/assets/item/versions/v1")).AsTask(), FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        await Assert.That(source.LastCapture!.IsComplete).IsFalse();
        await Assert.That(source.LastCapture.Failure).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.Observations[^1].StatusCode).IsEqualTo(200);
        await Assert.That(paths.Count(path => path == "/mount/documents/main/assets/item/versions/v1")).IsEqualTo(1);
    }

    [Test]
    [Arguments("Tue, 01 Jan 2030 00:00:00 GMT", true)]
    [Arguments("0", false)]
    [Arguments("Tue, 01 Jan 2030 00:00:00 GMT|Wed, 01 Jan 2031 00:00:00 GMT", false)]
    public async Task CollectionExpiryIsObservedOnItsOwnPageWithoutChangingCaptureIdentity(string expiry, bool validDate)
    {
        const string xid = "/documents/main/assets";
        var bootstrapPaths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, bootstrapPaths);
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                if (!context.Request.QueryString.HasValue)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next";
                    context.Response.Headers.Expires = expiry.Split('|');
                    return Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details"}}""");
                }
                return Json("""{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details"}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Collection, xid, representation: FederationRepresentation.ApiView));
        var observations = source.Observations.Where(observation => observation.SelectedXid == xid).ToArray();
        await Assert.That(observations.Length).IsEqualTo(2);
        await Assert.That(observations[0].ExpiresAt).IsEqualTo(validDate
            ? new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) : DateTimeOffset.MinValue);
        await Assert.That(observations[1].ExpiresAt).IsNull();
        await Assert.That(observations[1].RequestUri.Query).IsEqualTo("?page=2");
        await Assert.That(result.Context.IsImmutable).IsFalse();
        await Assert.That(result.Context.Revision).IsNull();
    }

    [Test]
    [Arguments("consistent", 2)]
    [Arguments("empty-intermediate", 3)]
    [Arguments("empty-self-offset", 2)]
    [Arguments("last-at-start", 1)]
    [Arguments("last-changes", 2)]
    [Arguments("self-points-forward", 1)]
    public async Task CollectionChecksOffsetsInferredFromAnAlternateRelation(string outcome, int expectedRequests)
    {
        const string xid = "/documents/main/assets";
        var requests = 0;
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                if (++requests == 1)
                {
                    context.Response.Headers.Link = outcome switch
                    {
                        "last-at-start" => "<?page=1>;rel=first;offset=0, <?page=1>;rel=last, <?page=2>;rel=next",
                        "self-points-forward" => "<?page=2>;rel=next;offset=1, <?page=2>;rel=self",
                        "empty-intermediate" or "empty-self-offset" => "<?page=2>;rel=next",
                        _ => "<?page=2>;rel=next;offset=1, <?page=2>;rel=last"
                    };
                    return Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details"}}""");
                }
                if (outcome == "last-changes")
                {
                    context.Response.Headers.Link = "<?page=1>;rel=prev;offset=0, <?page=1>;rel=last";
                }
                if (requests == 2 && outcome is ("empty-intermediate" or "empty-self-offset"))
                {
                    context.Response.Headers.Link = outcome == "empty-self-offset"
                        ? "<?page=3>;rel=self, <?page=3>;rel=next;offset=1"
                        : "<?page=3>;rel=next;offset=1";
                    return Json("{}");
                }
                return Json("""{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details"}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, xid, representation: FederationRepresentation.ApiView);
        if (outcome is "consistent" or "empty-intermediate")
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject()
                .Select(static member => member.Name).SequenceEqual(["one", "two"])).IsTrue();
        }
        else
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.Message).Contains("captured record positions");
        }
        await Assert.That(requests).IsEqualTo(expectedRequests);
    }

    [Test]
    [Arguments(203, false)]
    [Arguments(203, true)]
    [Arguments(206, false)]
    public async Task CollectionAcceptsCompleteNon200PagesButRejectsByteRanges(int secondStatus, bool contentRange)
    {
        const string xid = "/documents/main/assets";
        const string next = "?cursor=%41%2B";
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                var second = context.Request.QueryString.HasValue;
                if (!second)
                {
                    context.Response.Headers.Link = $"<{next}>;rel=next;count=2";
                }
                else if (contentRange)
                {
                    context.Response.Headers.ContentRange = "bytes 0-30/60";
                }
                return Results.Text(second
                    ? """{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details"}}"""
                    : """{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details"}}""",
                    "application/json", statusCode: second ? secondStatus : 202);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, xid,
            representation: FederationRepresentation.ApiView);
        if (secondStatus == 203 && !contentRange)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject()
                .Select(static item => item.Name).ToArray()).IsEquivalentTo(["one", "two"], StringComparer.Ordinal);
        }
        else
        {
            var error = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(error.HttpStatusCode).IsEqualTo(secondStatus);
        }
        await Assert.That(paths.Where(path => path.StartsWith("/mount" + xid, StringComparison.Ordinal))
            .SequenceEqual(["/mount" + xid, "/mount" + xid + next])).IsTrue();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task CompleteHttpCollectionChecksTheMergedResponseByteLimit(int adjustment)
    {
        const string xid = "/documents/main/assets";
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                if (!context.Request.QueryString.HasValue)
                {
                    context.Response.Headers.Link = "<?page=2>;rel=next";
                    return Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details"}}""");
                }
                return Json("""{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details"}}""");
            });
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        var request = new FederationReadRequest(FederationOperation.Collection, xid,
            representation: FederationRepresentation.ApiView);
        using var baseline = await HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true });
        var expected = (await baseline.ReadAsync(request)).Metadata.GetRawText();
        using var bounded = await HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true },
            new() { Limits = new(maxResultBytes: Encoding.UTF8.GetByteCount(expected) + adjustment) });
        if (adjustment < 0)
        {
            var failure = await FailureAsync(() => bounded.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        else
        {
            var result = await bounded.ReadAsync(request);
            await Assert.That(result.Metadata.GetRawText()).IsEqualTo(expected);
        }
        await Assert.That(paths.Count(path => path == "/mount" + xid + "?page=2")).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, "note")]
    [Arguments(true, "note")]
    [Arguments(false, "a.b")]
    public async Task UniqueLiteralSelectionWaitsForEveryOpaqueUnfilteredPage(bool exhaustRequestBudget, string key)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths, capabilities: """{"available":{"entities":{"mutable":false},"model":{"mutable":false},"modelsource":{"mutable":false}},"flags":["filter"],"pagination":false}""");
            app.MapGet("/mount/documents/main/assets", (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                if (!context.Request.QueryString.HasValue)
                {
                    context.Response.Headers.Link = "<?initial>;rel=self;count=2;offset=0;limit=1, " +
                        "<?opaque=%41+%2B>;rel=\"next last\";offset=1";
                    return Json($$$$"""{"one":{"assetid":"one","xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details","labels":{"{{{{key}}}}":"a*b"}}}""");
                }
                context.Response.Headers.Link = "<?opaque=%41+%2B>;rel=self;offset=1;limit=1, " +
                    "<?initial>;rel=\"first prev\";offset=0";
                return Json($$$$"""{"two":{"assetid":"two","xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details","labels":{"{{{{key}}}}":"axxb"}}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true },
            new() { Limits = new FederationReadLimits(maxRequests: exhaustRequestBudget ? 5 : 6) });
        var request = new FederationReadRequest(FederationOperation.Collection,
            "/documents/main/assets", new(key, "A*B"), FederationRepresentation.ApiView);
        if (exhaustRequestBudget)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(paths.Count(path => path.StartsWith("/mount/documents/main/assets", StringComparison.Ordinal))).IsEqualTo(1);
            await Assert.That(paths[^1]).IsEqualTo("/mount/documents/main/assets");
            return;
        }
        var selected = await source.ReadAsync(request);

        await Assert.That(selected.SelectedXid).IsEqualTo("/documents/main/assets/one");
        await Assert.That(selected.Metadata.GetProperty("entity").GetProperty("labels").GetProperty(key).GetString())
            .IsEqualTo("a*b");
        await Assert.That(paths.Count(path => path.StartsWith("/mount/documents/main/assets", StringComparison.Ordinal))).IsEqualTo(2);
        await Assert.That(paths[^1]).IsEqualTo("/mount/documents/main/assets?opaque=%41+%2B");
        await Assert.That(paths.Any(path => path.Contains("filter=", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnavailableCapabilitiesCannotDefaultToConsumerResolution(bool temporaryFailure)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/mount/", () => Json($$"""
                {"registryid":"static","specversion":"1.0-rc4","xid":"/",
                 "model":{{RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText()}}}
                """));
            if (temporaryFailure)
            {
                app.MapGet("/mount/capabilities", () => Results.StatusCode(503));
            }
            app.MapGet("/mount/documents/main/assets", (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                return Json("""
                    {"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details","labels":{"stage":"Production"}},
                     "two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details","labels":{"stage":"Development"}}}
                    """);
            });
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        var options = new XRegistryHttpClientOptions { AllowLoopbackHttp = true };
        var failure = await Assert.That(async () =>
        {
            using var failedSource = await HttpFederationReadSource.OpenAsync(root, options);
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected the capabilities request to fail.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(temporaryFailure ? 503 : 404);
        await Assert.That(paths).IsEmpty();
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    public async Task DocumentRelocationRequiresSupplierEvidenceAndDoesNotFollowCore303(bool external, bool trusted)
    {
        const string xid = "/documents/main/assets/item/versions/v1";
        const string relocated = "/mount/representations/v1";
        const string externalTarget = "external-document";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                requests.Add(context.Request.Path);
                context.Response.Headers.Location = relocated + "?cursor=%41";
                return Results.StatusCode(308);
            });
            app.MapGet(relocated, (HttpContext context) =>
            {
                requests.Add(context.Request.Path + context.Request.QueryString);
                context.Response.Headers["xRegistry-versionid"] = "v1";
                if (!external) { return Results.Bytes([0, 255], "application/octet-stream"); }
                context.Response.Headers.Location = externalTarget;
                return Results.StatusCode(303);
            });
            app.MapGet("/mount" + xid + "$details", (HttpContext context) =>
            {
                requests.Add(context.Request.Path);
                return Json($$"""{"xid":"{{xid}}","self":"https://registry.example{{xid}}$details","documenturl":"{{externalTarget}}","asseturl":"{{externalTarget}}"}""");
            });
            app.MapGet("/mount/representations/" + externalTarget, (HttpContext context) =>
            {
                requests.Add(context.Request.Path);
                return Results.Bytes([1], "application/octet-stream");
            });
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        using var source = await HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true },
            new()
            {
                FollowSameRegistryRedirects = true,
                IsDocumentSource = trusted ? (version, uri) => version == xid && uri.AbsolutePath == relocated : null
            });
        if (!trusted)
        {
            await Check.Error(() => source.ReadAsync(new(FederationOperation.Document, xid)).AsTask(),
                FederationErrorCode.UnsupportedOperation);
            await Assert.That(requests.Single()).IsEqualTo("/mount" + xid);
            return;
        }
        var result = await source.ReadAsync(new(FederationOperation.Document, xid));
        var origin = new Uri(root, relocated).GetLeftPart(UriPartial.Path) + "?cursor=%41";
        if (external)
        {
            await Assert.That(result.Document).IsNull();
            await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(externalTarget);
            await Assert.That(result.ExternalDocument.GetProperty("base").GetString()).IsEqualTo(origin);
        }
        else
        {
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
            await Assert.That(result.Document!.Origin).IsEqualTo(origin);
        }
        await Assert.That(result.SelectedXid).IsEqualTo(xid);
        await Assert.That(string.Join('|', requests)).IsEqualTo(
            "/mount" + xid + "|" + relocated + "?cursor=%41" + (external ? "|/mount" + xid + "$details" : ""));
    }

    [Test]
    [Arguments("available", 404, true, null)]
    [Arguments("omitted", 404, true, FederationErrorCode.UnsupportedOperation)]
    [Arguments("changed-epoch", 404, true, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("changed-registry", 404, true, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("changed-model", 404, true, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("available", 404, false, FederationErrorCode.UnsupportedOperation)]
    [Arguments("available", 403, true, FederationErrorCode.PolicyDenied)]
    [Arguments("available", 400, true, null)]
    [Arguments("wrong-subject", 400, true, FederationErrorCode.UnsupportedOperation)]
    [Arguments("foreign-problem", 400, true, FederationErrorCode.Unavailable)]
    public async Task OptionalModelSourceUsesOnlyAnAdvertisedInlineEquivalent(
        string inline, int status, bool advertiseInline, FederationErrorCode? error)
    {
        var requests = new List<string>();
        var effective = RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText();
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/mount/", (HttpContext http) =>
            {
                requests.Add(http.Request.Path + http.Request.QueryString);
                var inlineRequested = http.Request.Query["inline"] == "modelsource";
                var registryId = inlineRequested && inline == "changed-registry" ? "another" : "test";
                var epoch = inlineRequested && inline == "changed-epoch" ? 2 : 1;
                var model = inlineRequested && inline == "changed-model" ? "{}" : effective;
                var flags = advertiseInline ? """["INLINE"]""" : "null";
                return Json($$$"""
                    {"registryid":"{{{registryId}}}","specversion":"1.0-rc4","xid":"/","epoch":{{{epoch}}},
                    "capabilities":{"available":{"modelsource":{}},"flags":{{{flags}}}},"model":{{{model}}}
                    """ + (inlineRequested && inline != "omitted" ? ",\"modelsource\":{}}" : "}"));
            });
            app.MapGet("/mount/modelsource", () =>
            {
                requests.Add("/mount/modelsource");
                if (status == 400)
                {
                    var type = inline == "foreign-problem" ? "https://example.test/spec#not_available" :
                        "https://github.com/xregistry/spec/blob/main/core/spec.md#not_available";
                    var subject = inline == "wrong-subject" ? "capabilities" : "modelsource";
                    return Results.Text($$"""{"type":"{{type}}","subject":"{{subject}}"}""",
                        "application/problem+json", statusCode: status);
                }
                return Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/http.md#api_not_found"}""",
                    "application/problem+json", statusCode: status);
            });
        });
        var endpoint = new Uri(new Uri(app.Urls.Single()), "/mount/");
        if (error is null)
        {
            using var source = await HttpFederationReadSource.OpenAsync(endpoint, new() { AllowLoopbackHttp = true });
            var result = await source.ReadAsync(new(FederationOperation.Model, "/"));
            await Assert.That(result.Metadata.GetProperty("modelsource").GetRawText()).IsEqualTo("{}");
        }
        else
        {
            var failure = await Assert.That(async () =>
            {
                using var source = await HttpFederationReadSource.OpenAsync(endpoint, new() { AllowLoopbackHttp = true });
            }).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(error.Value);
        }
        await Assert.That(string.Join('|', requests)).IsEqualTo("/mount/|/mount/modelsource" +
            (advertiseInline && (status == 404 || status == 400 && inline == "available") ? "|/mount/?inline=modelsource" : ""));
    }

    [Test]
    [Arguments(404, "valid", "off", null, "root|source|export")]
    [Arguments(404, "wrong-pointer", "off", FederationErrorCode.InvalidPackage, "root|source|export")]
    [Arguments(404, "omitted", "off", FederationErrorCode.UnsupportedOperation, "root|source|export")]
    [Arguments(403, "valid", "off", FederationErrorCode.PolicyDenied, "root|source")]
    [Arguments(404, "valid", "supplied", null, "root|source|inline")]
    [Arguments(404, "valid", "omitted", null, "root|source|inline|export")]
    [Arguments(404, "valid", "unsupported", null, "root|source|inline|export")]
    [Arguments(404, "valid", "core-not-available", null, "root|source|inline|export")]
    [Arguments(404, "valid", "denied", FederationErrorCode.PolicyDenied, "root|source|inline")]
    [Arguments(404, "valid", "changed", FederationErrorCode.InconsistentSnapshot, "root|source|inline")]
    public async Task OptionalModelSourceCanUseAnAdvertisedExportWithoutFollowingItsLinks(
        int standaloneStatus, string exportShape, string inline, FederationErrorCode? error, string expectedRequests)
    {
        var requests = new List<string>();
        var effective = RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText();
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/mount/", (HttpContext http) =>
            {
                var requestedInline = http.Request.Query["inline"] == "modelsource";
                requests.Add(requestedInline ? "inline" : "root");
                if (requestedInline && inline == "unsupported") { return Results.StatusCode(501); }
                if (requestedInline && inline == "core-not-available")
                {
                    return Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_available","subject":"modelsource"}""",
                        "application/problem+json", statusCode: 400);
                }
                if (requestedInline && inline == "denied") { return Results.StatusCode(403); }
                var flags = inline == "off" ? "null" : """["inline"]""";
                var epoch = requestedInline && inline == "changed" ? 8 : 7;
                return Json($$$"""
                    {"registryid":"test","specversion":"1.0-rc4","xid":"/","epoch":{{{epoch}}},
                    "capabilities":{"available":{"modelsource":{},"export":{}},"flags":{{{flags}}}},"model":{{{effective}}}
                    """ + (requestedInline && inline == "supplied" ? ",\"modelsource\":{}}" : "}"));
            });
            app.MapGet("/mount/modelsource", () =>
            {
                requests.Add("source");
                return Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/http.md#api_not_found"}""",
                    "application/problem+json", statusCode: standaloneStatus);
            });
            app.MapGet("/mount/export", () =>
            {
                requests.Add("export");
                var self = exportShape == "wrong-pointer" ? "#/another" : "#";
                return Json($$"""{"registryid":"test","specversion":"1.0-rc4","xid":"/","epoch":7,"self":"{{self}}","documentsurl":"/mount/documents" """
                    + (exportShape == "omitted" ? "}" : ",\"modelsource\":{}}"));
            });
            app.MapGet("/mount/documents", () =>
            {
                requests.Add("documents");
                return Results.NotFound();
            });
        });
        var endpoint = new Uri(new Uri(app.Urls.Single()), "/mount/");
        if (error is null)
        {
            using var source = await HttpFederationReadSource.OpenAsync(endpoint, new() { AllowLoopbackHttp = true });
            var result = await source.ReadAsync(new(FederationOperation.Model, "/"));
            await Assert.That(result.Metadata.GetProperty("modelsource").GetRawText()).IsEqualTo("{}");
            await Assert.That(source.Context.IsImmutable).IsFalse();
        }
        else
        {
            var failure = await Assert.That(async () =>
            {
                using var source = await HttpFederationReadSource.OpenAsync(endpoint, new() { AllowLoopbackHttp = true });
            }).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(error.Value);
        }
        await Assert.That(string.Join('|', requests)).IsEqualTo(expectedRequests);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyModelSourceDoesNotReplaceTheEffectiveModel(bool inline)
    {
        var sourceRequests = 0;
        var effective = RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText();
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/mount/", () => Json(
                """{"registryid":"test","specversion":"1.0-rc4","xid":"/","capabilities":{"available":{"modelsource":{}}},"model":"""
                + effective + (inline ? ",\"modelsource\":{}}" : "}")));
            app.MapGet("/mount/modelsource", () =>
            {
                sourceRequests++;
                return Json("{}");
            });
            app.MapGet("/mount/documents/main/assets/item$details",
                () => Json("""{"xid":"/documents/main/assets/item","self":"https://registry.example/documents/main/assets/item$details","documenturl":"https://registry.example/documents/main/assets/item","assetid":"item","versionid":"v1"}"""));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var model = await source.ReadAsync(new(FederationOperation.Model, "/"));
        await Assert.That(model.Metadata.GetProperty("model").GetProperty("groups")
            .GetProperty("documents").GetProperty("singular").GetString()).IsEqualTo("document");
        await Assert.That(model.Metadata.GetProperty("modelsource").GetRawText()).IsEqualTo("{}");
        var entity = await source.ReadAsync(new(FederationOperation.Entity, "/documents/main/assets/item",
            representation: FederationRepresentation.ApiView));
        await Assert.That(entity.Metadata.GetProperty("entity").GetProperty("assetid").GetString()).IsEqualTo("item");
        await Assert.That(sourceRequests).IsEqualTo(inline ? 0 : 1);
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, null)]
    [Arguments(false, "https://content.example/document.json?entry=%2F")]
    [Arguments(false, "https://content.example/document.json?entry=%2f")]
    public async Task ExternalDocumentRedirectRemainsAnUnfetchedVerifiedDescriptor(bool detailsMissing, string? headerUrl)
    {
        const string location = "https://content.example/document.json?entry=%2F";
        var paths = new List<string>();
        var metadataReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                context.Response.Headers.Location = location;
                if (headerUrl is not null) { context.Response.Headers["xRegistry-asseturl"] = RegistryHeaderEncoding.Encode(headerUrl); }
                return Results.StatusCode(303);
            });
            app.MapGet("/mount/documents/main/assets/item/versions/v1$details", () =>
            {
                metadataReads++;
                return detailsMissing
                    ? Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found"}""",
                        "application/problem+json", statusCode: 404)
                    : Json($$"""{"xid":"/documents/main/assets/item/versions/v1","self":"https://registry.example/documents/main/assets/item/versions/v1$details","documenturl":"{{location}}","versionid":"v1","asseturl":"{{location}}"}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Document, "/documents/main/assets/item/versions/v1");
        if (headerUrl is not null && headerUrl != location)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(303);
            await Assert.That(metadataReads).IsEqualTo(0);
            return;
        }
        if (detailsMissing)
        {
            var error = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(error.HttpStatusCode).IsEqualTo(404);
            await Assert.That(error.HttpProblemDetails.GetProperty("type").GetString())
                .IsEqualTo("https://github.com/xregistry/spec/blob/main/core/spec.md#not_found");
            return;
        }
        var result = await source.ReadAsync(request);

        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("kind").GetString()).IsEqualTo("external");
        await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(location);
        await Assert.That(metadataReads).IsEqualTo(1);
        await Assert.That(result.SelectedXid).IsEqualTo("/documents/main/assets/item/versions/v1");
        await Assert.That(source.Observations.All(observation => observation.RequestUri.Host == "127.0.0.1")).IsTrue();
    }

    [Test]
    [Arguments(false, "false", "false", null)]
    [Arguments(false, null, "false", null)]
    [Arguments(false, "true", "false", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(false, "false", "true", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(false, "true", "\"true\"", FederationErrorCode.InvalidPackage)]
    [Arguments(true, null, "false", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, "true", "true", null)]
    public async Task ExternalDocumentRedirectChecksTheDefaultStateAgainstVersionDetails(
        bool selectDefault, string? header, string details, FederationErrorCode? error)
    {
        const string resource = "/documents/main/assets/item";
        const string xid = resource + "/versions/v1";
        const string location = "/content/never-read";
        var metaReads = 0;
        var externalReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + resource + "/meta", () =>
            {
                metaReads++;
                return Json($$"""{"xid":"{{resource}}/meta","defaultversionid":"v1"}""");
            });
            app.MapGet("/mount" + xid, (HttpContext http) =>
            {
                http.Response.Headers.Location = location;
                if (header is not null) { http.Response.Headers["xRegistry-isdefault"] = header; }
                return Results.StatusCode(303);
            });
            app.MapGet("/mount" + xid + "$details",
                () => Json($$"""{"xid":"{{xid}}","self":"https://registry.example{{xid}}$details","documenturl":"{{location}}","asseturl":"{{location}}","isdefault":{{details}}}"""));
            app.MapGet(location, () =>
            {
                externalReads++;
                return Results.NotFound();
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Document, selectDefault ? resource : xid);
        if (error is null)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(location);
        }
        else
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(error.Value);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        }
        await Assert.That(metaReads).IsEqualTo(error is null ? 2 : 1);
        await Assert.That(externalReads).IsEqualTo(0);
    }

    [Test]
    [Arguments("184467440737095516160", "184467440737095516160", null, 0)]
    [Arguments("0004", "4", null, 0)]
    [Arguments("184467440737095516160", "184467440737095516161", FederationErrorCode.InconsistentSnapshot, 303)]
    [Arguments("4", "4.5", FederationErrorCode.InvalidPackage, 200)]
    [Arguments("-4", "4", FederationErrorCode.InvalidPackage, 303)]
    public async Task ExternalDocumentRedirectChecksVersionEpochEvenWhenTheUrlIsUnchanged(
        string headerEpoch, string detailsEpoch, FederationErrorCode? error, int status)
    {
        const string xid = "/documents/main/assets/item/versions/v1";
        const string location = "/content/never-read";
        var metadataReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid, (HttpContext http) =>
            {
                http.Response.Headers.Location = location;
                http.Response.Headers["xRegistry-epoch"] = headerEpoch;
                return Results.StatusCode(303);
            });
            app.MapGet("/mount" + xid + "$details", () =>
            {
                metadataReads++;
                return Json($$"""{"xid":"{{xid}}","self":"https://registry.example{{xid}}$details","documenturl":"{{location}}","asseturl":"{{location}}","epoch":{{detailsEpoch}}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Document, xid);
        if (error is null)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Document).IsNull();
            await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(location);
        }
        else
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(error.Value);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(status);
        }
        await Assert.That(metadataReads).IsEqualTo(headerEpoch == "-4" ? 0 : 1);
        await Assert.That(source.Observations.Any(observation => observation.RequestUri.AbsolutePath == location)).IsFalse();
    }

    [Test]
    [Arguments("/contracts/api.json", true, true)]
    [Arguments("//documents.example/contracts/api.json", true, true)]
    [Arguments("https://[v1.a:~]/api.json", false, true)]
    [Arguments("https://documents.example:65536/api.json", false, true)]
    [Arguments("//documents.example/contracts/api.json", true, false)]
    public async Task ExternalRedirectRetainsRawUrlAndTheActualBaseForRelativeReferences(
        string reference, bool relative, bool allowed)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                context.Response.Headers.Location = reference;
                return Results.StatusCode(303);
            });
            app.MapGet("/mount/documents/main/assets/item/versions/v1$details", () => Json(
                $$"""{"xid":"/documents/main/assets/item/versions/v1","self":"https://registry.example/documents/main/assets/item/versions/v1$details","documenturl":{{FederationTestJson.Serialize(reference)}},"versionid":"v1","asseturl":{{FederationTestJson.Serialize(reference)}}}"""));
        });
        var expectedBase = new Uri(new Uri(app.Urls.Single()), "/mount/documents/main/assets/item/versions/v1");
        var admissions = new List<(string Reference, Uri ResponseUri)>();
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true }, new()
            {
                CanReferenceExternalDocument = (candidate, actualResponseUri) =>
                {
                    admissions.Add((candidate, actualResponseUri));
                    return allowed;
                }
            });
        var request = new FederationReadRequest(FederationOperation.Document, "/documents/main/assets/item/versions/v1");
        if (!allowed)
        {
            var failure = await Assert.That(async () => await source.ReadAsync(request)).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(303);
            await Assert.That(admissions.Single()).IsEqualTo((reference, expectedBase));
            await Assert.That(source.Observations.All(observation => observation.RequestUri.Host == "127.0.0.1")).IsTrue();
            return;
        }

        var result = await source.ReadAsync(request);
        await Assert.That(admissions.Single()).IsEqualTo((reference, expectedBase));

        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(reference);
        var hasBase = result.ExternalDocument.TryGetProperty("base", out var retainedBase);
        await Assert.That(hasBase).IsEqualTo(relative);
        if (hasBase)
        {
            await Assert.That(retainedBase.GetString()).IsEqualTo(expectedBase.AbsoluteUri);
        }
        await Assert.That(source.Observations.All(observation => observation.RequestUri.Host == "127.0.0.1"))
            .IsTrue();
    }

    [Test]
    [Arguments("//documents.example:port/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//[v1.]/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//user@documents.example/api.json", FederationErrorCode.PolicyDenied)]
    public async Task ExternalRedirectRejectsInvalidOrCredentialedAuthoritiesWithoutFollowingThem(
        string reference, FederationErrorCode expected)
    {
        var paths = new List<string>();
        var metadataReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                context.Response.Headers.Location = reference;
                return Results.StatusCode(303);
            });
            app.MapGet("/mount/documents/main/assets/item/versions/v1$details", () =>
            {
                metadataReads++;
                return Results.NotFound();
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });

        var error = await Assert.That(async () => await source.ReadAsync(new(FederationOperation.Document,
                "/documents/main/assets/item/versions/v1")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected redirect rejection.");

        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(error.HttpStatusCode).IsEqualTo(303);
        await Assert.That(metadataReads).IsEqualTo(0);
        await Assert.That(source.Observations.All(observation => observation.RequestUri.Host == "127.0.0.1"))
            .IsTrue();
    }

    [Test]
    public async Task ExternalRedirectRejectsMultipleLocationValuesBeforeReadingMetadata()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                context.Response.Headers["Location"] = s_multipleLocations;
                return Results.StatusCode(303);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });

        var error = await Assert.That(async () => await source.ReadAsync(new(FederationOperation.Document,
                "/documents/main/assets/item/versions/v1")))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected multiple Location rejection.");

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(error.HttpStatusCode).IsEqualTo(303);
        await Assert.That(paths.Contains("/mount/documents/main/assets/item/versions/v1$details")).IsFalse();
    }

    [Test]
    [Arguments("/documents/main/assets/item", "/mount/documents/main/assets/item$details", "resource")]
    [Arguments("/documents/main/assets/item/meta", "/mount/documents/main/assets/item/meta", "meta")]
    [Arguments("/documents/main/assets/item/versions/v2", "/mount/documents/main/assets/item/versions/v2$details", "version")]
    [Arguments("/categories/dev/registries/source", "/mount/categories/dev/registries/source", "resource")]
    public async Task MetadataUsesModelDefinedDetailsRules(string xid, string path, string kind)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet(path, (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                var entity = new JsonObject
                {
                    ["xid"] = xid,
                    ["self"] = "https://registry.example" + path,
                    ["label"] = "exact",
                    ["epoch"] = JsonNode.Parse("184467440737095516160")
                };
                if (kind == "version") { entity["documenturl"] = "https://registry.example/mount" + xid; }
                return Json(entity.ToJsonString());
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Entity, xid, representation: FederationRepresentation.ApiView));
        await Assert.That(paths[^1]).IsEqualTo(path);
        await Assert.That(result.Metadata.GetProperty("kind").GetString()).IsEqualTo(kind);
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("epoch").GetRawText()).IsEqualTo("184467440737095516160");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ContentRangeCannotEstablishACompleteMetadataCapture(bool collection)
    {
        const string xid = "/documents/main/assets/item";
        const string collectionXid = "/documents/main/assets";
        const string entity = """{"xid":"/documents/main/assets/item","self":"https://registry.example/documents/main/assets/item$details","label":"exact"}""";
        var target = collection ? collectionXid : xid;
        var path = "/mount" + (collection ? collectionXid : xid + "$details");
        var body = collection ? "{\"item\":" + entity + "}" : entity;
        var paths = new List<string>();
        var targetReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet(path, (HttpContext context) =>
            {
                if (Interlocked.Increment(ref targetReads) > 1)
                {
                    context.Response.Headers.ContentRange = $"bytes 0-{body.Length - 1}/{body.Length + 40}";
                }
                return Json(body);
            });
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        using var source = await HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(collection ? FederationOperation.Collection : FederationOperation.Entity,
            target, representation: FederationRepresentation.ApiView);
        _ = await source.ReadAsync(request);
        var failure = await FailureAsync(() => source.ReadAsync(request));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        await Assert.That(failure.Message).Contains("Content-Range");
        await Assert.That(targetReads).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, "fields")]
    [Arguments(true, "fields")]
    [Arguments(false, "combined")]
    [Arguments(true, "combined")]
    [Arguments(false, "parameters")]
    [Arguments(true, "parameters")]
    [Arguments(false, "wildcard")]
    [Arguments(true, "wildcard")]
    public async Task MetadataCaptureRejectsAmbiguousContentTypeEvenWithValidJson(bool collection, string shape)
    {
        const string xid = "/documents/main/assets/item";
        const string collectionXid = "/documents/main/assets";
        const string entity = """{"xid":"/documents/main/assets/item","self":"https://registry.example/documents/main/assets/item$details","label":"exact"}""";
        var target = collection ? collectionXid : xid;
        var path = "/mount" + (collection ? collectionXid : xid + "$details");
        var validJson = collection ? "{\"item\":" + entity + "}" : entity;
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet(path, async (HttpContext context) =>
            {
                context.Response.Headers.ContentType = shape switch
                {
                    "combined" => "application/json, text/plain",
                    "parameters" => "application/json; charset=utf-8; CHARSET=utf-16",
                    "wildcard" => "application/*",
                    _ => new Microsoft.Extensions.Primitives.StringValues(["application/json", "text/plain"])
                };
                await context.Response.WriteAsync(validJson);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(collection ? FederationOperation.Collection :
            FederationOperation.Entity, target, representation: FederationRepresentation.ApiView)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        await Assert.That(failure.Message).Contains("Content-Type");
    }

    [Test]
    [Arguments(403, FederationErrorCode.PolicyDenied)]
    [Arguments(412, FederationErrorCode.InconsistentSnapshot)]
    [Arguments(404, FederationErrorCode.InvalidPackage)]
    public async Task AmbiguousProblemMediaTypeCannotSupplyErrorDetailsOrOverrideStatus(int status, FederationErrorCode expected)
    {
        const string xid = "/documents/main/assets/item";
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount" + xid + "$details", async (HttpContext context) =>
            {
                context.Response.StatusCode = status;
                context.Response.Headers.ContentType = new Microsoft.Extensions.Primitives.StringValues(
                    ["application/problem+json", "text/plain"]);
                context.Response.Headers.Append("xRegistry-txid", "wire");
                await context.Response.WriteAsync("""
                    {"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found","txid":"body"}
                    """);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity, xid,
            representation: FederationRepresentation.ApiView)));
        await Assert.That(failure.Code).IsEqualTo(expected);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(status);
        await Assert.That(failure.HttpTransactionId).IsEqualTo("wire");
        await Assert.That(failure.HttpProblemDetails.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task MetadataOnlyDocumentsFailBeforeEntityRequests()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths,
            capabilities: """{"available":{"modelsource":{}},"flags":null}"""));
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var before = paths.Count;
        var document = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/categories/dev/registries/source")));
        await Assert.That(document.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(paths.Count).IsEqualTo(before);
    }

    [Test]
    public async Task WrongCoreVersionStopsBootstrapBeforeInterpretingTheModel()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths, version: "1.0-rc3"));
        FederationException? observed = null;
        try
        {
            using var source = await HttpFederationReadSource.OpenAsync(
                new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        }
        catch (FederationException exception)
        {
            observed = exception;
        }
        await Assert.That(observed!.Code).IsEqualTo(FederationErrorCode.UnsupportedVersion);
        await Assert.That(paths.Count).IsEqualTo(1);
        await Assert.That(paths.Single()).IsEqualTo("/mount/");
    }

    [Test]
    public async Task MissingHttpRootIsNotAMissingMember()
    {
        await using var app = await StartAsync(app =>
            app.MapGet("/mount/", () => Results.Text(
                """{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found"}""",
                "application/problem+json", statusCode: 404)));
        var error = await Assert.That(async () => await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true }))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(error.IsSourceLookupFailure).IsTrue();
        await Assert.That(error.HttpStatusCode).IsEqualTo(404);
    }

    [Test]
    [Arguments(401, "#access_denied", FederationErrorCode.PolicyDenied)]
    [Arguments(403, "#access_denied", FederationErrorCode.PolicyDenied)]
    [Arguments(404, "https://github.com/xregistry/spec/blob/main/core/spec.md#not_found", FederationErrorCode.NotFound)]
    [Arguments(404, "https://github.com/xregistry/spec/blob/main/core/http.md#api_not_found", FederationErrorCode.UnsupportedOperation)]
    [Arguments(404, "https://example.test/core#not_found", FederationErrorCode.Unavailable)]
    [Arguments(404, "https://github.com/xregistry/spec/blob/main/core/spec.md#other_api_not_found", FederationErrorCode.Unavailable)]
    [Arguments(400, "https://github.com/xregistry/spec/blob/main/core/spec.md#unsupported_specversion", FederationErrorCode.UnsupportedVersion)]
    [Arguments(400, "https://example.test/core#unsupported_specversion", FederationErrorCode.Unavailable)]
    [Arguments(404, "#unspecified", FederationErrorCode.Unavailable)]
    [Arguments(412, "#precondition_failed", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(503, "#busy", FederationErrorCode.Unavailable)]
    public async Task HttpStatusAndCoreDetailArePreservedWithoutFallback(int status, string type, FederationErrorCode code)
    {
        var paths = new List<string>();
        var requests = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item$details", () =>
            {
                requests++;
                return Results.Text($$"""{"type":"{{type}}","detail":"source detail"}""",
                    "application/problem+json", statusCode: status);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity,
            "/documents/main/assets/item", representation: FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(error.HttpStatusCode).IsEqualTo((int?)status);
        await Assert.That(error.IsSourceLookupFailure).IsFalse();
        await Assert.That(error.HttpProblemDetails.GetProperty("type").GetString()).IsEqualTo(type);
        await Assert.That(error.HttpProblemDetails.GetProperty("detail").GetString()).IsEqualTo("source detail");
        await Assert.That(requests).IsEqualTo(1);
    }

    [Test]
    [Arguments("https://github.com/xregistry/spec/blob/main/core/spec.md#not_found", true)]
    [Arguments("https://example.test/problem?private=protected-marker", false)]
    public async Task UntrustedProblemDataStaysOutOfDiagnosticOutput(string type, bool known)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/main", (HttpContext context) =>
            {
                context.Response.Headers["xRegistry-txid"] = "read-1";
                return Results.Text($$"""{"type":"{{type}}","detail":"protected-marker","txid":"read-1"}""",
                    "application/problem+json", statusCode: 404);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity,
            "/documents/main", representation: FederationRepresentation.ApiView)));
        await Assert.That(error.HttpStatusCode).IsEqualTo(404);
        await Assert.That(error.HttpTransactionId).IsEqualTo("read-1");
        await Assert.That(error.Code).IsEqualTo(known ? FederationErrorCode.NotFound : FederationErrorCode.Unavailable);
        await Assert.That(error.Diagnostic).IsEqualTo(known ? type : null);
        await Assert.That(error.ToString().Contains("protected-marker", StringComparison.Ordinal)).IsFalse();
        await Assert.That(error.HttpProblemDetails.GetProperty("detail").GetString()).IsEqualTo("protected-marker");
        await Assert.That(error.HttpProblemDetails.GetProperty("type").GetString()).IsEqualTo(type);
    }

    [Test]
    [Arguments("correlation", """{"type":"#access_denied","txid":"correlation"}""", "correlation", false)]
    [Arguments("correlation", """{"type":"#access_denied","txid":"CORRELATION"}""", null, true)]
    [Arguments("correlation", """{"type":"#access_denied","txid":42}""", null, true)]
    [Arguments(null, """{"type":"#access_denied","txid":"body-only"}""", "body-only", false)]
    [Arguments("correlation", "{", "correlation", false)]
    [Arguments("repeated", """{"type":"#access_denied","txid":"repeated"}""", null, true)]
    public async Task HttpFailurePreservesOnlyUnambiguousTransactionCorrelation(
        string? header, string problem, string? expected, bool invalid)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/main/assets/item$details", (HttpContext http) =>
            {
                if (header is not null) { http.Response.Headers.Append("xRegistry-txid", header); }
                if (header == "repeated") { http.Response.Headers.Append("xRegistry-txid", header); }
                return Results.Text(problem, "application/problem+json", statusCode: 403);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity,
            "/documents/main/assets/item", representation: FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(error.HttpStatusCode).IsEqualTo(403);
        await Assert.That(error.HttpTransactionId).IsEqualTo(expected);
        await Assert.That(error.HasInvalidHttpTransactionId).IsEqualTo(invalid);
    }

    [Test]
    [Arguments("application/json", FederationErrorCode.NotFound)]
    [Arguments("application/problem+json", FederationErrorCode.NotFound)]
    [Arguments("application/json-seq", FederationErrorCode.Unavailable)]
    public async Task HttpProblemDetailsRequireAJsonObjectMediaType(string mediaType, FederationErrorCode expected)
    {
        const string type = "https://github.com/xregistry/spec/blob/main/core/spec.md#not_found";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/main/assets/item$details",
                () => Results.Text($$"""{"type":"{{type}}","detail":"source detail"}""", mediaType, statusCode: 404));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity,
            "/documents/main/assets/item", representation: FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(error.HttpStatusCode).IsEqualTo(404);
        if (expected == FederationErrorCode.NotFound)
        {
            await Assert.That(error.HttpProblemDetails.GetProperty("type").GetString()).IsEqualTo(type);
        }
        else
        {
            await Assert.That(error.HttpProblemDetails.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
    }

    [Test]
    [Arguments(false, false, FederationErrorCode.LimitExceeded)]
    [Arguments(true, true, FederationErrorCode.IntegrityError)]
    [Arguments(true, false, FederationErrorCode.UnsupportedOperation)]
    public async Task RejectedVersionBodyRetainsHttpStatus(bool compressed, bool enableDecoding, FederationErrorCode expected)
    {
        const int objectLimit = 64 * 1024;
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                if (compressed)
                {
                    context.Response.Headers.ContentEncoding = "gzip";
                    return Results.Bytes([1, 2, 3], "application/octet-stream");
                }
                return Results.Bytes(new byte[objectLimit + 1], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true, EnableContentDecoding = enableDecoding },
            new() { Limits = new FederationReadLimits(maxObjectBytes: objectLimit) });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document,
            "/documents/main/assets/item/versions/v1")));
        await Assert.That(failure.Code).IsEqualTo(expected);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        await Assert.That(source.Observations.Count(entry => entry.SelectedXid == "/documents/main/assets/item/versions/v1"))
            .IsEqualTo(1);
    }

    [Test]
    [Arguments(200, false)]
    [Arguments(206, false)]
    [Arguments(206, true)]
    [Arguments(412, false)]
    public async Task PartialOrFailedConditionalDocumentReadCannotBecomeACapture(int status, bool encoded)
    {
        var paths = new List<string>();
        var requestedRange = false;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", (HttpContext context) =>
            {
                requestedRange = context.Request.Headers.ContainsKey("Range") || context.Request.Headers.ContainsKey("If-Range");
                if (status is 200 or 206)
                {
                    context.Response.Headers.ContentRange = "bytes 0-0/10";
                }
                if (encoded) { context.Response.Headers.ContentEncoding = "gzip"; }
                return Results.Text("{", status is 200 or 206 ? "application/json" : "application/problem+json",
                    statusCode: status);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document,
            "/documents/main/assets/item/versions/v1")));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(status);
        await Assert.That(requestedRange).IsFalse();
        if (status == 200)
        {
            await Assert.That(failure.Message).Contains("Content-Range");
        }
        else if (status == 206)
        {
            await Assert.That(failure.Message).Contains("unsolicited partial");
            await Assert.That(failure.InnerException).IsNull();
            await Assert.That(failure.HttpProblemDetails.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
        else
        {
            await Assert.That((failure.InnerException as FederationException)?.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(source.Observations.Count(entry => entry.SelectedXid == "/documents/main/assets/item/versions/v1"))
            .IsEqualTo(1);
    }

    [Test]
    [Arguments("direct")]
    [Arguments("relocated")]
    [Arguments("return-to-first")]
    [Arguments("caller-denied")]
    public async Task RelativeNextLinkUsesItsOwnPageUriWithoutReattachingTheInitialViewSuffix(string route)
    {
        const string collection = "/mount/documents/main/assets$doc";
        const string page = "/mount/paging/page";
        const string alternate = "/mount/alternate/page";
        var last = route == "relocated" ? "/mount/alternate/last" : "/mount/paging/last";
        const string cursor = "?opaque=%41+%2B";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet(collection, (HttpContext context) => Respond(context, $"<{page}>;rel=next", "one"));
            app.MapGet(page, (HttpContext context) =>
            {
                if (route == "direct") { return Respond(context, $"<last{cursor}>;rel=next", "two"); }
                requests.Add(context.Request.Path + context.Request.QueryString);
                context.Response.Headers.Location = route == "relocated" ? alternate : collection;
                return Results.StatusCode(307);
            });
            app.MapGet(alternate, (HttpContext context) => Respond(context, $"<last{cursor}>;rel=next", "two"));
            app.MapGet(last, (HttpContext context) => Respond(context, null, "three"));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true },
            new()
            {
                FollowSameRegistryRedirects = route != "direct",
                CanFollowRegistryLink = (from, to) =>
                    route != "caller-denied" || from.PathAndQuery != collection || to.AbsolutePath != page
            });
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents/main/assets");
        if (route == "caller-denied")
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(source.LastCapture!.IsComplete).IsFalse();
            await Assert.That(source.LastCapture.Failure).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(source.LastCapture.ObservationCount).IsEqualTo(1);
            await Assert.That(requests.Single()).IsEqualTo(collection);
            return;
        }
        if (route == "return-to-first")
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            await Assert.That(string.Join('|', requests)).IsEqualTo($"{collection}|{page}");
            return;
        }
        var result = await source.ReadAsync(request);
        await Assert.That(result.Metadata.GetProperty("entities").EnumerateObject().Count()).IsEqualTo(3);
        var expected = route == "relocated" ? $"{collection}|{page}|{alternate}|{last}{cursor}" :
            $"{collection}|{page}|{last}{cursor}";
        await Assert.That(string.Join('|', requests)).IsEqualTo(expected);
        await Assert.That(string.Join('|', source.Observations.Where(entry => entry.SelectedXid == "/documents/main/assets")
            .Select(entry => entry.RequestUri.PathAndQuery))).IsEqualTo(expected);

        IResult Respond(HttpContext context, string? link, string id)
        {
            requests.Add(context.Request.Path + context.Request.QueryString);
            if (link is not null) { context.Response.Headers.Link = link; }
            return Json($$$"""{"{{{id}}}":{"xid":"/documents/main/assets/{{{id}}}","self":"#/{{{id}}}"}}""");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedPageTargetIsRejectedBeforeAnotherRequest(bool laterPage)
    {
        const string collection = "/mount/documents/main/assets";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet(collection, (HttpContext context) =>
            {
                requests.Add(context.Request.Path + context.Request.QueryString);
                var secondPage = context.Request.Query.ContainsKey("page");
                context.Response.Headers.Link = !laterPage || secondPage
                    ? $"<{collection}>;rel=next"
                    : "<?page=two>;rel=next";
                return secondPage
                    ? Json("""{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details"}}""")
                    : Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details","labels":{"stage":"production"}}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Collection,
            "/documents/main/assets", new("stage", "production"), FederationRepresentation.ApiView)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(string.Join('|', requests)).IsEqualTo(
            laterPage ? collection + "|" + collection + "?page=two" : collection);
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(false, false, true)]
    [Arguments(true, true, false)]
    public async Task CollectionRequestDeadlineDistinguishesInitialReadFromContinuation(
        bool continuation, bool cancelCaller, bool stallBody)
    {
        var enteredSlowRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/main/assets", async (HttpContext context) =>
            {
                Interlocked.Increment(ref calls);
                if (continuation && !context.Request.QueryString.HasValue)
                {
                    context.Response.Headers.Link = "<?cursor=two>;rel=next";
                    return Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details","labels":{"stage":"production"}}}""");
                }
                if (stallBody)
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("{", context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
                enteredSlowRequest.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(15), context.RequestAborted);
                return stallBody ? Results.Empty : Results.StatusCode(503);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true, RequestTimeout = TimeSpan.FromSeconds(cancelCaller ? 10 : 2) });
        using var cancellation = new CancellationTokenSource();
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents/main/assets",
            new("stage", "production"), FederationRepresentation.ApiView);
        var read = source.ReadAsync(request, cancellation.Token).AsTask();
        await enteredSlowRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (cancelCaller)
        {
            await cancellation.CancelAsync();
            await Assert.That(async () => await read).Throws<OperationCanceledException>();
        }
        else
        {
            var failure = await FailureAsync(() => new(read));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.Unavailable);
            await Assert.That(failure.InnerException is OperationCanceledException).IsTrue();
            await Assert.That(failure.HttpStatusCode).IsEqualTo(stallBody ? 200 : (int?)null);
        }
        await Assert.That(Volatile.Read(ref calls)).IsEqualTo(continuation ? 2 : 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task HttpSelectionCountsRepeatedIdentitiesOnceAndRejectsChangedMetadata(bool changed)
    {
        const string collection = "/documents";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents", (HttpContext http) =>
            {
                requests.Add(http.Request.Path + http.Request.QueryString);
                if (!http.Request.QueryString.HasValue)
                {
                    http.Response.Headers.Link = "<?page=last>;rel=next;count=1";
                    return Json("""{"main":{"xid":"/documents/main","name":"first","labels":{"stage":"live"}}}""");
                }
                var name = changed ? "changed" : "first";
                return Json($$$"""{"main":{"labels":{"stage":"live"},"name":"{{{name}}}","xid":"/documents/main"}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, collection, new("stage", "LIVE"),
            FederationRepresentation.ApiView);
        if (changed)
        {
            await Check.Error(() => source.ReadAsync(request).AsTask(), FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo("/documents/main");
        }
        await Assert.That(string.Join('|', requests)).IsEqualTo("/mount/documents|/mount/documents?page=last");
    }

    [Test]
    [Arguments("ambiguous", FederationErrorCode.Ambiguous)]
    [Arguments("missing", FederationErrorCode.NotFound)]
    [Arguments("later-failure", FederationErrorCode.Unavailable)]
    [Arguments("later-disconnect", FederationErrorCode.Unavailable)]
    [Arguments("duplicate", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("wrong-xid", FederationErrorCode.InvalidPackage)]
    [Arguments("scalar-error", FederationErrorCode.InvalidPackage)]
    [Arguments("malformed-page", FederationErrorCode.InvalidPackage)]
    [Arguments("malformed-401", FederationErrorCode.PolicyDenied)]
    [Arguments("malformed-403", FederationErrorCode.PolicyDenied)]
    [Arguments("encoded-403", FederationErrorCode.PolicyDenied)]
    [Arguments("encoded-html-403", FederationErrorCode.PolicyDenied)]
    [Arguments("denial-with-malformed-link", FederationErrorCode.PolicyDenied)]
    [Arguments("generic-404", FederationErrorCode.Unavailable)]
    [Arguments("self-count-changed", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("self-count-incomplete", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("next-offset-gap", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("alternate-next-offset-gap", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("next-offset-overlap", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("self-offset-overlap", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("prev-at-start", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("first-offset", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("last-out-of-range", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("same-target-conflicting-offsets", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("last-offset-changed", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("last-offset-unreached", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("next-offset-empty-target", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("last-offset-empty-target", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("limit-changed", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("limit-too-small", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("malformed-next", FederationErrorCode.InvalidPackage)]
    [Arguments("malformed-later-link", FederationErrorCode.InvalidPackage)]
    public async Task CollectionFailuresCannotTurnIntoFirstPageSuccess(string outcome, FederationErrorCode expected)
    {
        var paths = new List<string>();
        var requests = 0;
        var continuationQueries = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets", (HttpContext context) =>
            {
                requests++;
                if (requests == 1)
                {
                    if (outcome == "generic-404")
                    {
                        return Results.NotFound();
                    }
                    context.Response.Headers.Link = outcome switch
                    {
                        "self-count-changed" => "<?page=one>;rel=self;count=2, <?page=two>;rel=next",
                        "self-count-incomplete" => "<?page=one>;rel=self;count=3, <?page=two>;rel=next",
                        "next-offset-gap" => "<?page=two>;rel=next;offset=2",
                        "alternate-next-offset-gap" => "<?page=two>;rel=next, <?page=two>;rel=last;offset=2",
                        "next-offset-overlap" => "<?page=two>;rel=next;offset=0",
                        "prev-at-start" => "<?page=one>;rel=prev, <?page=two>;rel=next",
                        "first-offset" => "<?page=one>;rel=first;offset=1, <?page=two>;rel=next",
                        "last-out-of-range" => "<?page=one>;rel=self;count=2, <?page=two>;rel=next, <?page=last>;rel=last;offset=2",
                        "same-target-conflicting-offsets" => "<?page=two>;rel=next;offset=1, <?page=two>;rel=last;offset=2",
                        "last-offset-changed" or "last-offset-unreached" =>
                            "<?page=two>;rel=next, <?page=last>;rel=last;offset=2",
                        "next-offset-empty-target" => "<?page=two>;rel=next;offset=1",
                        "last-offset-empty-target" => "<?page=two>;rel=next, <?page=two>;rel=last;offset=1",
                        "limit-changed" => "<?page=one>;rel=self;limit=2, <?page=two>;rel=next",
                        "limit-too-small" => "<?page=one>;rel=self;limit=0, <?page=two>;rel=next",
                        "malformed-next" => "<?page=two;rel=next",
                        _ => "<?page=two>;rel=next;count=2"
                    };
                    return Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details","labels":{"stage":"production"}}}""");
                }
                if (outcome == "later-disconnect")
                {
                    continuationQueries.Enqueue(context.Request.QueryString.Value ?? "");
                    context.Abort();
                    return Results.Empty;
                }
                if (outcome == "self-count-changed")
                {
                    context.Response.Headers.Link = "<?page=two>;rel=self;count=3";
                }
                else if (outcome == "self-offset-overlap")
                {
                    context.Response.Headers.Link = "<?page=two>;rel=self;offset=0";
                }
                else if (outcome == "limit-changed")
                {
                    context.Response.Headers.Link = "<?page=two>;rel=self;limit=1";
                }
                else if (outcome == "last-offset-changed")
                {
                    context.Response.Headers.Link = "<?page=three>;rel=next, <?page=last>;rel=last;offset=3";
                }
                else if (outcome is "malformed-later-link" or "denial-with-malformed-link")
                {
                    context.Response.Headers.Link = "<?page=three;rel=next";
                }
                if (outcome is "encoded-403" or "encoded-html-403")
                {
                    context.Response.Headers.ContentEncoding = "gzip";
                    return Results.Text("body", outcome == "encoded-403" ? "application/problem+json" : "text/html",
                        statusCode: 403);
                }
                return outcome switch
                {
                    "later-failure" => Results.StatusCode(503),
                    "duplicate" => Json("""{"one":{"xid":"/documents/main/assets/one","self":"https://registry.example/documents/main/assets/one$details","labels":{"stage":"production"}}}"""),
                    "wrong-xid" => Json("""{"two":{"xid":"/documents/main/assets/different","self":"https://registry.example/documents/main/assets/different$details"}}"""),
                    "scalar-error" => Results.Text("null", "application/problem+json", statusCode: 404),
                    "malformed-page" => Json("{"),
                    "malformed-401" => Results.Text("null", "application/problem+json", statusCode: 401),
                    "malformed-403" => Results.Text("{", "application/problem+json", statusCode: 403),
                    "denial-with-malformed-link" => Results.Text("""{"detail":"collection access denied"}""",
                        "application/problem+json", statusCode: 403),
                    "next-offset-empty-target" or "last-offset-empty-target" => Json("{}"),
                    "self-count-changed" or "self-count-incomplete" or "self-offset-overlap" or "limit-changed" or
                        "last-offset-changed" or "last-offset-unreached" =>
                        Json("""{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details","labels":{"stage":"development"}}}"""),
                    _ => Json("""{"two":{"xid":"/documents/main/assets/two","self":"https://registry.example/documents/main/assets/two$details","labels":{"stage":"PRODUCTION"}}}""")
                };
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Collection,
            "/documents/main/assets", new("stage", outcome == "missing" ? "none" : "production"), FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(expected);
        if (outcome == "malformed-page")
        {
            await Assert.That(error.HttpStatusCode).IsEqualTo(200);
            await Assert.That(error.InnerException).IsTypeOf<FederationException>();
        }
        if (outcome is "scalar-error" or "generic-404")
        {
            await Assert.That(error.HttpStatusCode).IsEqualTo(404);
            await Assert.That(error.HttpProblemDetails.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
        if (outcome is "malformed-401" or "malformed-403" or "encoded-403" or "encoded-html-403")
        {
            await Assert.That(error.HttpStatusCode).IsEqualTo(outcome == "malformed-401" ? 401 : 403);
            await Assert.That(error.HttpProblemDetails.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            var detailError = (error.InnerException as FederationException)?.Code;
            await Assert.That(detailError).IsEqualTo(outcome switch
            {
                "encoded-403" => FederationErrorCode.UnsupportedOperation,
                "encoded-html-403" => (FederationErrorCode?)null,
                _ => FederationErrorCode.InvalidPackage
            });
        }
        if (outcome is "malformed-next" or "malformed-later-link")
        {
            await Assert.That(error.HttpStatusCode).IsEqualTo(200);
            await Assert.That(error.InnerException).IsTypeOf<InvalidDataException>();
        }
        if (outcome == "denial-with-malformed-link")
        {
            await Assert.That(error.HttpStatusCode).IsEqualTo(403);
            await Assert.That(error.HttpProblemDetails.GetProperty("detail").GetString()).IsEqualTo("collection access denied");
        }
        if (outcome == "later-disconnect")
        {
            await Assert.That(error.InnerException).IsTypeOf<HttpRequestException>();
            await Assert.That(continuationQueries.Count).IsGreaterThan(0);
            await Assert.That(continuationQueries.All(query => query == "?page=two")).IsTrue();
        }
        else
        {
            await Assert.That(requests).IsEqualTo(outcome is "generic-404" or "next-offset-gap" or "next-offset-overlap" or
                "alternate-next-offset-gap" or
                "prev-at-start" or "first-offset" or "last-out-of-range" or "same-target-conflicting-offsets" or
                "limit-too-small" or "malformed-next" ? 1 : 2);
        }
    }

    [Test]
    public async Task DocumentViewPointersAreRebasedOnlyOnKnownMetadataNavigation()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item$doc", (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                return Json("""{"xid":"/documents/main/assets/item","self":"#","metaurl":"#/meta","versionsurl":"#/versions","description":"#untouched","asset":{"self":"literal"},"meta":{"xid":"/documents/main/assets/item/meta","self":"#/meta","defaultversionurl":"#/versions/v1"},"versions":{"v1":{"xid":"/documents/main/assets/item/versions/v1","self":"#/versions/v1"}}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Entity, "/documents/main/assets/item"));
        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(paths[^1]).IsEqualTo("/mount/documents/main/assets/item$doc");
        await Assert.That(entity.GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(entity.GetProperty("meta").GetProperty("defaultversionurl").GetString()).IsEqualTo("#/entity/versions/v1");
        await Assert.That(entity.GetProperty("versions").GetProperty("v1").GetProperty("self").GetString()).IsEqualTo("#/entity/versions/v1");
        await Assert.That(entity.GetProperty("description").GetString()).IsEqualTo("#untouched");
        await Assert.That(entity.GetProperty("asset").GetProperty("self").GetString()).IsEqualTo("literal");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChangedDefaultInvalidatesDependentDocumentCapture(bool sameVersion)
    {
        var paths = new List<string>();
        var metaRequests = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/meta", () =>
            {
                metaRequests++;
                var version = metaRequests == 1 || sameVersion ? "v1" : "v2";
                var epoch = sameVersion ? metaRequests : 1;
                return Json($$"""{"xid":"/documents/main/assets/item/meta","defaultversionid":"{{version}}","epoch":{{epoch}}}""");
            });
            app.MapGet("/mount/documents/main/assets/item/versions/v1", () => Results.Bytes([1, 2, 3]));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/item")));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(metaRequests).IsEqualTo(2);
    }

    [Test]
    [Arguments("unexpanded")]
    [Arguments("expanded")]
    [Arguments("substituted")]
    [Arguments("wrong-self")]
    [Arguments("epoch")]
    [Arguments("labels")]
    [Arguments("defaultversionurl")]
    [Arguments("defaultversionsticky")]
    public async Task InlinedAliasDocumentViewsAreCheckedWithoutFetchingTargets(string outcome)
    {
        const string group = "/documents/main";
        const string alias = group + "/assets/alias";
        const string target = group + "/assets/target";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + group + "$doc", () =>
            {
                var metaXid = (outcome == "substituted" ? target : alias) + "/meta";
                var asset = new System.Text.Json.Nodes.JsonObject
                {
                    ["xid"] = alias,
                    ["self"] = "#/assets/alias",
                    ["meta"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["xid"] = metaXid,
                        ["self"] = outcome == "wrong-self" ? "#/assets/alias" : "#/assets/alias/meta",
                        ["xref"] = target
                    }
                };
                if (outcome == "expanded")
                {
                    asset["versions"] = System.Text.Json.Nodes.JsonNode.Parse(
                        """{"v1":{"xid":"/documents/main/assets/alias/versions/v1","self":"#/assets/alias/versions/v1"}}""");
                }
                var projected = outcome switch
                {
                    "epoch" => JsonValue.Create(9),
                    "labels" => new JsonObject { ["role"] = "target" },
                    "defaultversionurl" => JsonValue.Create("https://registry.example/target/versions/v1"),
                    "defaultversionsticky" => JsonValue.Create(true),
                    _ => (JsonNode?)null
                };
                if (projected is not null) { asset["meta"]![outcome] = projected; }
                return Json(new System.Text.Json.Nodes.JsonObject
                {
                    ["xid"] = group,
                    ["self"] = "#",
                    ["assets"] = new System.Text.Json.Nodes.JsonObject { ["alias"] = asset }
                }.ToJsonString());
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Entity, group);
        if (outcome == "unexpanded")
        {
            var result = await source.ReadAsync(request);
            var meta = result.Metadata.GetProperty("entity").GetProperty("assets").GetProperty("alias").GetProperty("meta");
            await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo(alias + "/meta");
            await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo(target);
        }
        else
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(outcome == "wrong-self"
                ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
            if (outcome is "epoch" or "labels" or "defaultversionurl" or "defaultversionsticky")
            {
                await Assert.That(failure.Message).Contains("projected target state");
            }
        }
        await Assert.That(source.Observations.Count).IsEqualTo(before + 1);
    }

    [Test]
    [Arguments(false, "/documents/main/assets/missing", false)]
    [Arguments(true, "/documents/main/assets/missing", false)]
    [Arguments(false, "https://example.test/other", true)]
    [Arguments(true, "/documents/main/assets/missing", true)]
    public async Task AliasDocumentViewKeepsTheSourceIdentityWithoutExpandingVersionMetadata(
        bool resourceView, string xref, bool invalid)
    {
        const string alias = "/documents/main/assets/alias";
        var path = "/mount" + alias + (resourceView ? "" : "/meta") + "$doc";
        var meta = new System.Text.Json.Nodes.JsonObject
        {
            ["xid"] = alias + "/meta",
            ["assetid"] = "alias",
            ["xref"] = xref,
            ["self"] = resourceView ? "#/meta" : "#"
        };
        var entity = resourceView
            ? new System.Text.Json.Nodes.JsonObject { ["xid"] = alias, ["assetid"] = "alias", ["self"] = "#", ["meta"] = meta }
            : meta;
        if (resourceView && invalid) { meta["defaultversionid"] = "v1"; }
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet(path, () => Json(entity.ToJsonString()));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Entity, resourceView ? alias : alias + "/meta");
        if (invalid)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        else
        {
            var result = (await source.ReadAsync(request)).Metadata.GetProperty("entity");
            var returnedMeta = resourceView ? result.GetProperty("meta") : result;
            await Assert.That(returnedMeta.GetProperty("xref").GetString()).IsEqualTo(xref);
            await Assert.That(returnedMeta.GetProperty("xid").GetString()).IsEqualTo(alias + "/meta");
            await Assert.That(returnedMeta.GetProperty("assetid").GetString()).IsEqualTo("alias");
        }
        await Assert.That(source.Observations[^1].RequestUri.PathAndQuery).IsEqualTo(path);
        await Assert.That(source.Observations.Count(entry => entry.SelectedXid == alias || entry.SelectedXid == alias + "/meta"))
            .IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AliasVersionDocumentViewRetainsTheCoreCannotDocXrefFailure(bool collection)
    {
        const string versions = "/documents/main/assets/alias/versions";
        const string problemType = "https://github.com/xregistry/spec/blob/main/core/spec.md#cannot_doc_xref";
        var target = collection ? versions : versions + "/v1";
        var path = "/mount" + target + "$doc";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, requests);
            app.MapGet(path, (HttpContext context) =>
            {
                requests.Add(context.Request.Path + context.Request.QueryString);
                return Results.Text($$"""{"type":"{{problemType}}","detail":"Alias Versions have no document view."}""",
                    "application/json", statusCode: 400);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var before = requests.Count;
        var failure = await FailureAsync(() => source.ReadAsync(new(
            collection ? FederationOperation.Collection : FederationOperation.Entity, target)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(failure.HttpStatusCode).IsEqualTo(400);
        await Assert.That(failure.HttpProblemDetails.GetProperty("type").GetString()).IsEqualTo(problemType);
        await Assert.That(requests.Count).IsEqualTo(before + 1);
        await Assert.That(requests[^1]).IsEqualTo(path);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MissingAliasTargetIsNotReportedAsAbsentIfTheAliasRetargeted(bool retargeted)
    {
        const string alias = "/documents/main/assets/alias";
        const string previous = "/documents/main/assets/old";
        const string current = "/documents/main/assets/new";
        var aliasReads = 0;
        var targetReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + alias + "/meta", () =>
            {
                var target = ++aliasReads == 2 && retargeted ? current : previous;
                return Json($$"""{"xid":"{{alias}}/meta","xref":"{{target}}"}""");
            });
            app.MapGet("/mount" + previous + "/meta", () =>
            {
                targetReads++;
                return Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found"}""",
                    "application/json", statusCode: 404);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var result = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, alias)));
        await Assert.That(result.Code).IsEqualTo(
            retargeted ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.NotFound);
        if (!retargeted) { await Assert.That(result.HttpStatusCode).IsEqualTo(404); }
        await Assert.That(aliasReads).IsEqualTo(2);
        await Assert.That(targetReads).IsEqualTo(1);
        await Assert.That(source.Observations.Any(entry => entry.SelectedXid == current + "/meta")).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task SameRegistryAliasesUseAtMostOneModelCheckedHop(bool secondHop, bool aliasDisappears)
    {
        var paths = new List<string>();
        var aliasReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/alias/meta", () => ++aliasReads == 2 && aliasDisappears
                ? Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found"}""",
                    "application/problem+json", statusCode: 404)
                : Json("""{"xid":"/documents/main/assets/alias/meta","xref":"/documents/main/assets/item"}"""));
            app.MapGet("/mount/documents/main/assets/item/meta", () => Json(secondHop
                ? """{"xid":"/documents/main/assets/item/meta","xref":"/documents/main/assets/third"}"""
                : """{"xid":"/documents/main/assets/item/meta","defaultversionid":"v1"}"""));
            app.MapGet("/mount/documents/main/assets/item/versions/v1", () => Results.Bytes([4, 3, 2, 1]));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        if (secondHop)
        {
            var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/alias")));
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.NotFound);
        }
        else if (aliasDisappears)
        {
            var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/alias")));
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(error.HttpStatusCode).IsEqualTo(404);
            await Assert.That(aliasReads).IsEqualTo(2);
        }
        else
        {
            var result = await source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/alias"));
            await Assert.That(result.SelectedXid).IsEqualTo("/documents/main/assets/item/versions/v1");
            using var stream = result.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes.ToArray())).IsEqualTo("04030201");
        }
        await Assert.That(source.Observations.Any(observation => observation.RequestUri.AbsolutePath.Contains("third", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("stable")]
    [Arguments("external")]
    [Arguments("changed")]
    [Arguments("conditional")]
    [Arguments("denied")]
    [Arguments("missing")]
    [Arguments("missing-version")]
    public async Task ExactVersionRequiresAnObservedSupplierAndNeverForwardsAnAliasValidator(string scenario)
    {
        const string alias = "/documents/main/assets/alias";
        const string owner = "/documents/main/assets/owner";
        const string suffix = "/versions/v2";
        var reads = new List<string>();
        var aliasReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + alias + "/meta", () =>
            {
                aliasReads++;
                if (scenario == "denied") { return Results.StatusCode(403); }
                if (scenario is "missing" or "missing-version") { return Results.NotFound(); }
                var target = scenario == "changed" && aliasReads > 1 ? "/documents/main/assets/other" : owner;
                return Json($$"""{"xid":"{{alias}}/meta","xref":"{{target}}"}""");
            });
            app.MapGet("/mount" + owner + "/meta", () => Json($$"""{"xid":"{{owner}}/meta","defaultversionid":"v1"}"""));
            app.MapGet("/mount" + owner + suffix, (HttpContext http) =>
            {
                reads.Add(http.Request.Path + "|" + http.Request.Headers.IfMatch);
                if (scenario == "external")
                {
                    http.Response.Headers.Location = "https://assets.example/v2";
                    return Results.StatusCode(303);
                }
                return Results.Bytes([2]);
            });
            app.MapGet("/mount" + owner + suffix + "$details", () => Json($$"""
                {"xid":"{{owner + suffix}}","self":"https://registry.example{{owner + suffix}}$details",
                 "asseturl":"https://assets.example/v2","documenturl":"https://assets.example/v2"}
                """));
            app.MapGet("/mount" + alias + suffix, (HttpContext http) =>
            {
                reads.Add(http.Request.Path + "|" + http.Request.Headers.IfMatch);
                return scenario == "missing-version"
                    ? Results.Text("""{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found"}""",
                        "application/problem+json", statusCode: 404)
                    : Results.Bytes([1]);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        ValueTask<FederationReadResult> Read() => scenario == "conditional"
            ? source.ReadDocumentIfMatchAsync(alias + suffix, "\"pinned\"")
            : source.ReadAsync(new(FederationOperation.Document, alias + suffix));
        if (scenario is "stable" or "external")
        {
            var result = await Read();
            await Assert.That(result.SelectedXid).IsEqualTo(owner + suffix);
            if (scenario == "external")
            {
                await Assert.That(result.Document).IsNull();
                await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo("https://assets.example/v2");
            }
            else { await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("02"); }
        }
        else
        {
            var error = await FailureAsync(Read);
            await Assert.That(error.Code).IsEqualTo(scenario switch
            {
                "changed" => FederationErrorCode.InconsistentSnapshot,
                "denied" => FederationErrorCode.PolicyDenied,
                "missing-version" => FederationErrorCode.NotFound,
                _ => FederationErrorCode.UnsupportedOperation
            });
        }
        if (scenario is "conditional" or "denied") { await Assert.That(reads).IsEmpty(); }
        else
        {
            var expected = scenario is "missing" or "missing-version" ? alias : owner;
            await Assert.That(reads.Single()).IsEqualTo("/mount" + expected + suffix + "|");
        }
    }

    [Test]
    public async Task EmptyVersionDocumentIsPresentAndIndependentOfTheSourceLifetime()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item/versions/v1", () => Results.Bytes([], "application/octet-stream"));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/item/versions/v1"));
        source.Dispose();
        await Assert.That(result.Document!.Length).IsEqualTo(0L);
        using var stream = result.Document.OpenRead();
        await Assert.That(stream.ReadByte()).IsEqualTo(-1);
        await Assert.That(result.ExternalDocument.ValueKind).IsEqualTo(JsonValueKind.Undefined);
    }

    [Test]
    public async Task CumulativeRequestLimitStopsBeforeAnotherSourceRequest()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths));
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true },
            new() { Limits = new FederationReadLimits(maxRequests: 4) });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/item")));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(paths.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    public async Task BootstrapModelCompilationUsesAnInclusiveSharedWorkBudget(int delta)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths));
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        var transport = new XRegistryHttpClientOptions { AllowLoopbackHttp = true };
        var baseline = new FederationReadBudget();
        using (var source = await HttpFederationReadSource.OpenAsync(root, transport, null, baseline))
        {
            await Assert.That(source.Model.Groups.ContainsKey("documents")).IsTrue();
        }

        var budget = new FederationReadBudget(new(maxWork: baseline.Work + delta));
        if (delta < 0)
        {
            var failure = await Assert.That(async () =>
            {
                using var source = await HttpFederationReadSource.OpenAsync(root, transport, null, budget);
            }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected the bootstrap work limit.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
            return;
        }

        using var exact = await HttpFederationReadSource.OpenAsync(root, transport, null, budget);
        await Assert.That(exact.Model.Groups.ContainsKey("documents")).IsTrue();
        await Assert.That(budget.Work).IsEqualTo(baseline.Work);
    }

    [Test]
    public async Task StrongSnapshotRequirementFailsWithoutContactingLiveHttp()
    {
        FederationException? error = null;
        try
        {
            using var source = await HttpFederationReadSource.OpenAsync(
                new Uri("https://example.invalid/"), options: new() { RequireImmutableSnapshot = true });
        }
        catch (FederationException exception)
        {
            error = exception;
        }
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(error.HttpStatusCode).IsNull();
    }

    [Test]
    [Arguments("node:one", "node%3aone")]
    [Arguments("node@one", "node@one")]
    [Arguments("node~one", "node%7e0one")]
    public async Task DocumentCollectionRebasesEscapedMemberPointersWithoutChangingTheMemberIdentity(string id, string sourceToken)
    {
        const string collection = "/documents/main/assets";
        var xid = collection + "/" + Uri.EscapeDataString(id);
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + collection + "$doc", () => Json($$$"""
                {"{{{id}}}":{"xid":"{{{xid}}}","assetid":"{{{id}}}","self":"#/{{{sourceToken}}}","labels":{"stage":"prod"},
                 "versionsurl":"#/{{{sourceToken}}}/versions",
                 "meta":{"xid":"{{{xid}}}/meta","self":"#/{{{sourceToken}}}/meta","defaultversionid":"v1"},
                 "versions":{"v1":{"xid":"{{{xid}}}/versions/v1","self":"#/{{{sourceToken}}}/versions/v1",
                   "labels":{"stage":"prod"},"metaurl":"https://example.test/uninlined?opaque=%41"}
                 }}
                }
                """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Collection, collection));
        var member = result.Metadata.GetProperty("entities").GetProperty(id);
        var expected = Uri.EscapeDataString(id.Replace("~", "~0", StringComparison.Ordinal));
        await Assert.That(member.GetProperty("self").GetString()).IsEqualTo("#/entities/" + expected);
        await Assert.That(member.GetProperty("xid").GetString()).IsEqualTo(xid);
        await Assert.That(member.GetProperty("versions").GetProperty("v1").GetProperty("metaurl").GetString())
            .IsEqualTo("https://example.test/uninlined?opaque=%41");
        var selected = await source.ReadAsync(new(FederationOperation.Collection, collection, new("stage", "prod"),
            FederationRepresentation.DocumentView));
        await Assert.That(selected.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
    }

    [Test]
    public async Task DocumentCollectionPointersKeepTheirOriginalMemberPrefixExactlyOnce()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets$doc", () =>
                Json("""
                    {"one":{"xid":"/documents/main/assets/one","self":"#/one",
                     "meta":{"xid":"/documents/main/assets/one/meta","self":"#/one/meta","defaultversionid":"v1"},
                     "versions":{"v1":{"xid":"/documents/main/assets/one/versions/v1","self":"#/one/versions/v1","versionid":"v1","labels":{"stage":"prod"}}}}}
                    """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var collection = await source.ReadAsync(new(FederationOperation.Collection, "/documents/main/assets"));
        var selected = await source.ReadAsync(new(FederationOperation.Collection, "/documents/main/assets", new("stage", "prod")));
        await Assert.That(collection.Metadata.GetProperty("entities").GetProperty("one").GetProperty("self").GetString())
            .IsEqualTo("#/entities/one");
        await Assert.That(selected.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
    }

    [Test]
    public async Task IgnoredDocumentViewCannotBeAcceptedAsDocumentPointers()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/main/assets/item$doc", () =>
                Json("""{"xid":"/documents/main/assets/item","self":"https://example.test/api"}"""));
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity, "/documents/main/assets/item")));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    internal static async Task<FederationException> FailureAsync(Func<ValueTask<FederationReadResult>> action)
    {
        try
        {
            await action();
        }
        catch (FederationException exception)
        {
            return exception;
        }
        throw new InvalidOperationException("Expected a failed federation operation.");
    }

    internal static void Bootstrap(WebApplication app, List<string> paths, string version = "1.0-rc4",
        string capabilities = """{"available":{"entities":{"mutable":false},"model":{"mutable":false},"modelsource":{"mutable":false}},"flags":[],"pagination":false}""",
        string? capturedModelSource = null)
    {
        app.MapGet("/mount/documents/{group}/assets/{asset}/meta", (string group, string asset) =>
            Json($$"""{"xid":"/documents/{{Uri.EscapeDataString(group)}}/assets/{{Uri.EscapeDataString(asset)}}/meta","defaultversionid":"v1"}"""));
        app.MapGet("/mount/", (HttpContext context) =>
        {
            paths.Add(context.Request.Path);
            return Json($$"""{"registryid":"source","specversion":"{{version}}","xid":"/","epoch":1}""");
        });
        app.MapGet("/mount/model", (HttpContext context) =>
        {
            paths.Add(context.Request.Path);
            return Json(RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText());
        });
        app.MapGet("/mount/modelsource", (HttpContext context) =>
        {
            paths.Add(context.Request.Path);
            return Json(capturedModelSource ?? ModelSource);
        });
        app.MapGet("/mount/capabilities", (HttpContext context) =>
        {
            paths.Add(context.Request.Path);
            return Json(capabilities);
        });
    }

    internal static IResult Json(string json) => Results.Text(json, "application/json");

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
}
