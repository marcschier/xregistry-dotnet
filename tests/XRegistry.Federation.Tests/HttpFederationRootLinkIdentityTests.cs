// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Federation.Tests.HttpFederationReadSourceTests;

namespace XRegistry.Federation.Tests;

public class HttpFederationRootLinkIdentityTests
{
    [Test]
    [Arguments("/mount/", "/mount/", false, FederationErrorCode.PolicyDenied)]
    [Arguments("/mount/model", "./", false, FederationErrorCode.PolicyDenied)]
    [Arguments("/mount/", "/mount", true, FederationErrorCode.UnsupportedOperation)]
    [Arguments("/mount/model", "/%6Dount/", true, FederationErrorCode.UnsupportedOperation)]
    [Arguments("/mount/model", "/elsewhere/", false, FederationErrorCode.PolicyDenied)]
    public async Task RootAssertionsNeedPolicyAndExactServingLocation(
        string responsePath, string reference, bool allow, FederationErrorCode expected)
    {
        var paths = new List<string>();
        var decisions = new List<(Uri Response, Uri Target)>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == responsePath)
                {
                    context.Response.Headers.Link = $"<{reference}>;rel=xregistry-root";
                }
                await next(context);
            });
            Bootstrap(app, paths);
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        await Check.Error(() => HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true },
            new()
            {
                CanFollowRegistryLink = (response, target) =>
                {
                    decisions.Add((response, target));
                    return allow;
                }
            }).AsTask(), expected);
        await Assert.That(decisions.Single().Response.AbsolutePath).IsEqualTo(responsePath);
        await Assert.That(decisions.Single().Target).IsEqualTo(new Uri(new Uri(root, responsePath), reference));
        await Assert.That(string.Join(",", paths)).IsEqualTo(responsePath == "/mount/" ? "/mount/" : "/mount/,/mount/model");
    }

    [Test]
    [Arguments("{}", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"specversion":null}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"specversion":42}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"specversion":""}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"specversion":"1.0-rc3"}""", FederationErrorCode.UnsupportedVersion)]
    [Arguments("""{"specversion":"future"}""", FederationErrorCode.UnsupportedVersion)]
    public async Task CoreVersionIsCheckedBeforeReadingTheModel(string fields, FederationErrorCode expected)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.MapGet("/{**path}", (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                var root = System.Text.Json.Nodes.JsonNode.Parse(fields)!.AsObject();
                root["xid"] = "/";
                return Json(root.ToJsonString());
            });
        });
        await Check.Error(() => HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true }).AsTask(), expected);
        await Assert.That(paths.Single()).IsEqualTo("/mount/");
    }

    [Test]
    [Arguments("/mount", "/mount")]
    [Arguments("/mount//", "/mount//")]
    [Arguments("/mount", "/mount/new//")]
    public async Task BootstrapRetainsTheAdvertisedPathAndUsesTheVerifiedResponseRoot(string advertised, string effective)
    {
        var paths = new List<string>();
        var prefix = effective.EndsWith('/') ? effective : effective + "/";
        await using var app = await StartAsync(app =>
        {
            app.Run(async context =>
            {
                var path = context.Request.Path.Value!;
                paths.Add(path);
                if (advertised != effective && path == advertised)
                {
                    context.Response.Redirect(effective);
                    return;
                }
                var result = path == effective ? Json("""{"registryid":"source","specversion":"1.0-rc4","xid":"/","epoch":1}""")
                    : path == prefix + "model" ? Json(RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText())
                    : path == prefix + "capabilities" ? Json("""{"available":{"modelsource":{"mutable":false}},"flags":[],"pagination":false}""")
                    : path == prefix + "modelsource" ? Json(ModelSource)
                    : Results.NotFound();
                await result.ExecuteAsync(context);
            });
        });
        var origin = new Uri(app.Urls.Single());
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(origin, advertised),
            new() { AllowLoopbackHttp = true }, new() { FollowSameRegistryRedirects = true });
        await Assert.That(paths[0]).IsEqualTo(advertised);
        await Assert.That(source.Context.Source).IsEqualTo(new Uri(origin, effective).AbsoluteUri);
        await Assert.That(paths.Skip(advertised == effective ? 1 : 2).ToArray())
            .IsEquivalentTo([prefix + "model", prefix + "capabilities", prefix + "modelsource"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments("/mount/", true)]
    [Arguments("/%6Dount/", false)]
    [Arguments("/mount", false)]
    [Arguments("/other/", false)]
    public async Task MultipleRootAssertionsMustResolveToExactlyOneString(string alternative, bool same)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/mount/")
                {
                    context.Response.Headers.Link = $"<./>;rel=xregistry-root, <{alternative}>;rel=xregistry-root";
                }
                await next(context);
            });
            Bootstrap(app, paths);
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        if (same)
        {
            using var source = await HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true });
            await Assert.That(source.Context.Source).IsEqualTo(root.AbsoluteUri);
            return;
        }
        await Check.Error(() => HttpFederationReadSource.OpenAsync(root, new() { AllowLoopbackHttp = true }).AsTask(),
            FederationErrorCode.InvalidPackage);
        await Assert.That(paths.Single()).IsEqualTo("/mount/");
    }

    [Test]
    [Arguments("127.1", false)]
    [Arguments("127.1", true)]
    [Arguments("2130706433", false)]
    [Arguments("2130706433", true)]
    [Arguments("0x7f000001", false)]
    [Arguments("0x7f000001", true)]
    [Arguments("0177.0.0.1", false)]
    [Arguments("0177.0.0.1", true)]
    public async Task ReinterpretedNumericRootLinkCannotCompleteBootstrap(string host, bool networkPath)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            AddNumericRootLink(app, "/mount/", host, networkPath);
            Bootstrap(app, paths);
        });

        FederationException? failure = null;
        try
        {
            using var source = await HttpFederationReadSource.OpenAsync(
                new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        }
        catch (FederationException exception)
        {
            failure = exception;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(paths.Count).IsEqualTo(1);
        await Assert.That(paths[0]).IsEqualTo("/mount/");
    }

    [Test]
    [Arguments("127.1", false)]
    [Arguments("127.1", true)]
    [Arguments("2130706433", false)]
    [Arguments("2130706433", true)]
    [Arguments("0x7f000001", false)]
    [Arguments("0x7f000001", true)]
    [Arguments("0177.0.0.1", false)]
    [Arguments("0177.0.0.1", true)]
    public async Task ReinterpretedNumericRootLinkCannotCompleteAnEntityRead(string host, bool networkPath)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            AddNumericRootLink(app, "/mount/documents/g/assets/a$details", host, networkPath);
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a$details", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                return Json("""{"xid":"/documents/g/assets/a","self":"https://registry.example/documents/g/assets/a$details","assetid":"a"}""");
            });
        });

        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var priorRequests = paths.Count;
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity,
            "/documents/g/assets/a", representation: FederationRepresentation.ApiView)));

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(paths.Count).IsEqualTo(priorRequests + 1);
        await Assert.That(paths[^1]).IsEqualTo("/mount/documents/g/assets/a$details");
        await Assert.That(source.Observations.All(observation => observation.RequestUri.Host == "127.0.0.1")).IsTrue();
    }

    [Test]
    [Arguments("127.1", false)]
    [Arguments("127.1", true)]
    [Arguments("0x7f000001", false)]
    [Arguments("0x7f000001", true)]
    public async Task ReinterpretedNumericRootLinkCannotCompleteALaterCollectionPage(string host, bool networkPath)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/mount/documents/g/assets" && context.Request.QueryString.HasValue)
                {
                    var prefix = networkPath ? "//" : "http://";
                    context.Response.Headers.Link = $"<{prefix}{host}:{context.Connection.LocalPort}/mount/>;rel=xregistry-root";
                }
                await next(context);
            });
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets", (HttpContext context) =>
            {
                paths.Add(context.Request.Path + context.Request.QueryString);
                if (!context.Request.QueryString.HasValue)
                {
                    context.Response.Headers.Link = "<?cursor=two>;rel=next;count=2";
                    return Json("""{"one":{"xid":"/documents/g/assets/one","self":"https://registry.example/documents/g/assets/one$details","assetid":"one"}}""");
                }
                return Json("""{"two":{"xid":"/documents/g/assets/two","self":"https://registry.example/documents/g/assets/two$details","assetid":"two"}}""");
            });
        });

        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var priorRequests = paths.Count;
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Collection,
            "/documents/g/assets", representation: FederationRepresentation.ApiView)));

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(paths.Count).IsEqualTo(priorRequests + 2);
        await Assert.That(paths[^1]).IsEqualTo("/mount/documents/g/assets?cursor=two");
        await Assert.That(source.Observations.All(observation => observation.RequestUri.Host == "127.0.0.1")).IsTrue();
    }

    [Test]
    [Arguments("relative")]
    [Arguments("rooted")]
    [Arguments("absolute")]
    [Arguments("network")]
    [Arguments("unrelated")]
    public async Task MatchingRootLinksAndUnrelatedRelationsRemainUsable(string referenceKind)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/mount/")
                {
                    var port = context.Connection.LocalPort;
                    var reference = referenceKind switch
                    {
                        "relative" => "./",
                        "rooted" => "/mount/",
                        "absolute" => $"http://127.0.0.1:{port}/mount/",
                        "network" => $"//127.0.0.1:{port}/mount/",
                        _ => $"http://127.1:{port}/mount/"
                    };
                    var relation = referenceKind == "unrelated" ? "alternate" : "xregistry-root";
                    context.Response.Headers.Link = $"<{reference}>;rel={relation}";
                }
                await next(context);
            });
            Bootstrap(app, paths);
        });

        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        await Assert.That(source.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(paths.Count > 1).IsTrue();
    }

    [Test]
    [Arguments("origin", FederationErrorCode.PolicyDenied)]
    [Arguments("empty-userinfo-absolute", FederationErrorCode.PolicyDenied)]
    [Arguments("empty-userinfo-network", FederationErrorCode.PolicyDenied)]
    [Arguments("relocation", FederationErrorCode.UnsupportedOperation)]
    [Arguments("query", FederationErrorCode.InvalidPackage)]
    [Arguments("fragment", FederationErrorCode.InvalidPackage)]
    public async Task ExistingRootLinkTrustBoundariesRemainEnforced(string referenceKind, FederationErrorCode expected)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/mount/")
                {
                    var reference = referenceKind switch
                    {
                        "origin" => $"http://127.0.0.2:{context.Connection.LocalPort}/mount/",
                        "empty-userinfo-absolute" => $"http://@127.0.0.1:{context.Connection.LocalPort}/mount/",
                        "empty-userinfo-network" => $"//@127.0.0.1:{context.Connection.LocalPort}/mount/",
                        "relocation" => "/elsewhere/",
                        "query" => "/mount/?changed=1",
                        _ => "/mount/#changed"
                    };
                    context.Response.Headers.Link = $"<{reference}>;rel=xregistry-root";
                }
                await next(context);
            });
            Bootstrap(app, paths);
        });

        FederationException? failure = null;
        try
        {
            using var source = await HttpFederationReadSource.OpenAsync(
                new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        }
        catch (FederationException exception)
        {
            failure = exception;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Code).IsEqualTo(expected);
        if (expected == FederationErrorCode.PolicyDenied) { await Assert.That(failure.HttpStatusCode).IsEqualTo(200); }
        await Assert.That(paths.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("/different-resource")]
    [Arguments("#part")]
    [Arguments("https://unrelated.example/resource")]
    [Arguments("")]
    public async Task AnchoredRootLinksAreIgnoredRatherThanAppliedToTheResponse(string anchor)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/mount/")
                {
                    context.Response.Headers.Link =
                        $"<http://127.0.0.2:{context.Connection.LocalPort}/other/>;rel=xregistry-root;anchor=\"{anchor}\"";
                }
                await next(context);
            });
            Bootstrap(app, paths);
        });

        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        await Assert.That(source.SpecVersion).IsEqualTo("1.0-rc4");
        await Assert.That(paths.Count > 1).IsTrue();
    }

    [Test]
    public async Task IgnoringAnAnchoredRootLinkDoesNotHideAnUnanchoredInvalidLink()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Path == "/mount/")
                {
                    context.Response.Headers.Link =
                        "</elsewhere/>;rel=xregistry-root;anchor=\"/other\", </elsewhere/>;rel=xregistry-root";
                }
                await next(context);
            });
            Bootstrap(app, paths);
        });

        FederationException? failure = null;
        try
        {
            using var source = await HttpFederationReadSource.OpenAsync(
                new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        }
        catch (FederationException exception)
        {
            failure = exception;
        }

        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(paths.Count).IsEqualTo(1);
    }

    private static void AddNumericRootLink(WebApplication app, string target, string host, bool networkPath)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == target)
            {
                var prefix = networkPath ? "//" : "http://";
                context.Response.Headers.Link = $"<{prefix}{host}:{context.Connection.LocalPort}/mount/>;rel=xregistry-root";
            }
            await next(context);
        });
    }
}
