// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Http;
using static XRegistry.Federation.Tests.HttpFederationReadSourceTests;

namespace XRegistry.Federation.Tests;

public class HttpFederationCompletionTests
{
    [Test]
    [Arguments(FederationRepresentation.ApiView)]
    [Arguments(FederationRepresentation.DocumentView)]
    public async Task HttpEntityEnvelopesHonorTheConfiguredDepth(FederationRepresentation representation)
    {
        const string xid = "/documents/g/assets/a";
        const string apiSelf = "https://registry.example/mount" + xid + "$details";
        var deep = new string('[', 70) + "1.2300e+4" + new string(']', 70);
        var self = representation == FederationRepresentation.DocumentView ? "#" : apiSelf;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid + (representation == FederationRepresentation.DocumentView ? "$doc" : "$details"), () => Json(
                $$"""{"xid":"{{xid}}","assetid":"a","self":"{{self}}","opaque":""" + deep + "}"));
        });
        var mount = new Uri(new Uri(app.Urls.Single()), "/mount/");
        using var source = await HttpFederationReadSource.OpenAsync(mount,
            new() { AllowLoopbackHttp = true }, new() { Limits = new(maxJsonDepth: 96) });
        var request = new FederationReadRequest(FederationOperation.Entity, xid, representation: representation);
        var result = await source.ReadAsync(request);
        var entity = result.Metadata.GetProperty("entity");
        await Assert.That(entity.GetProperty("opaque").GetRawText()).IsEqualTo(deep);
        await Assert.That(entity.GetProperty("self").GetString())
            .IsEqualTo(representation == FederationRepresentation.DocumentView ? "#/entity" : apiSelf);
    }

    [Test]
    [Arguments("metaurl", false, false)]
    [Arguments("metaurl", true, false)]
    [Arguments("metaurl", true, true)]
    [Arguments("versionsurl", false, false)]
    [Arguments("versionsurl", true, false)]
    [Arguments("versionsurl", true, true)]
    [Arguments("defaultversionurl", false, false)]
    [Arguments("defaultversionurl", true, false)]
    [Arguments("defaultversionurl", true, true)]
    [Arguments("self", true, false)]
    public async Task DocumentViewPreservesUninlinedNavigationWithoutFollowingItButRequiresPointersForIncludedTargets(
        string property, bool included, bool wrongFragment)
    {
        const string xid = "/documents/g/assets/a";
        var link = wrongFragment ? "#" : "https://not-authorized.invalid/never-follow";
        var entity = new JsonObject { ["xid"] = xid, ["assetid"] = "a", ["self"] = "#" };
        var meta = new JsonObject { ["xid"] = xid + "/meta", ["self"] = "#/meta", ["defaultversionid"] = "v1" };
        if (property == "defaultversionurl")
        {
            meta[property] = link;
            entity["meta"] = meta;
        }
        else
        {
            entity[property] = link;
        }
        if (included)
        {
            if (property == "metaurl") { entity["meta"] = meta; }
            if (property is "versionsurl" or "defaultversionurl")
            {
                entity["versions"] = new JsonObject
                {
                    ["v1"] = new JsonObject
                    {
                        ["xid"] = xid + "/versions/v1",
                        ["versionid"] = "v1",
                        ["self"] = "#/versions/v1"
                    }
                };
            }
        }
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a$doc", () => Json(entity.ToJsonString()));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var observations = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Entity, xid);
        if (included)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var result = await source.ReadAsync(request);
            var captured = result.Metadata.GetProperty("entity");
            await Assert.That(captured.GetProperty("self").GetString()).IsEqualTo("#/entity");
            var navigation = property == "defaultversionurl" ? captured.GetProperty("meta") : captured;
            await Assert.That(navigation.GetProperty(property).GetString()).IsEqualTo(link);
        }
        await Assert.That(source.Observations.Count).IsEqualTo(observations + 1);
    }

    [Test]
    [Arguments(true, "#/assets", false, "#/entity/assets")]
    [Arguments(true, "#", false, null)]
    [Arguments(true, "#/assets", true, null)]
    [Arguments(false, "https://example.test/opaque?cursor=%41", false, "https://example.test/opaque?cursor=%41")]
    public async Task DocumentViewCollectionPointersIdentifyOnlyTheirIncludedMaps(
        bool inlined, string link, bool wrongMember, string? expected)
    {
        const string xid = "/documents/g";
        var entity = new JsonObject { ["xid"] = xid, ["self"] = "#", ["assetsurl"] = link };
        if (inlined)
        {
            entity["assets"] = new JsonObject
            {
                ["a"] = new JsonObject
                {
                    ["xid"] = wrongMember ? "/documents/g/assets/b" : "/documents/g/assets/a",
                    ["self"] = "#/assets/a"
                }
            };
        }
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid + "$doc", () => Json(entity.ToJsonString()));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Entity, xid);
        if (expected is null)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(wrongMember
                ? FederationErrorCode.InvalidPackage : FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("assetsurl").GetString()).IsEqualTo(expected);
        }
        await Assert.That(source.Observations.Count).IsEqualTo(before + 1);
    }

    [Test]
    [Arguments("""{"a":{"self":"#/assets/a"},"A":{"self":"#/assets/A"}}""", "invalid or colliding Core ID")]
    [Arguments("""{"bad key":{"self":"#/assets/bad%20key"}}""", "invalid or colliding Core ID")]
    [Arguments("[]", "object keyed by Core IDs")]
    public async Task InlinedDocumentViewCollectionsRejectMalformedMemberKeys(string members, string error)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/g$doc", () =>
                Json($$"""{"xid":"/documents/g","self":"#","assetsurl":"#/assets","assets":{{members}}}"""));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity, "/documents/g")));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains(error);
    }

    [Test]
    [Arguments("{}", "0", null)]
    [Arguments("""{"a":{"self":"#/assets/a"}}""", "1", null)]
    [Arguments("""{"a":{"self":"#/assets/a"}}""", "2", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("{}", "\"0\"", FederationErrorCode.InvalidPackage)]
    [Arguments("{}", "-1", FederationErrorCode.InvalidPackage)]
    public async Task SuppliedInlinedCollectionCountMustMatchItsMap(
        string members, string count, FederationErrorCode? error)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/g$doc", () =>
                Json($$"""{"xid":"/documents/g","self":"#","assetscount":{{count}},"assets":{{members}}}"""));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Entity, "/documents/g");
        if (error is { } expected)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("assetscount").GetRawText()).IsEqualTo(count);
        }
    }

    [Test]
    [Arguments("/documents/g", "/documents/g$doc", "documentid", "\"other\"", FederationRepresentation.DocumentView)]
    [Arguments("/documents/g/assets/a", "/documents/g/assets/a$doc", "assetid", "\"other\"", FederationRepresentation.DocumentView)]
    [Arguments("/documents/g/assets/a/meta", "/documents/g/assets/a/meta$doc", "assetid", "42", FederationRepresentation.DocumentView)]
    [Arguments("/documents/g/assets/a/versions/v1", "/documents/g/assets/a/versions/v1$doc", "versionid", "\"V1\"", FederationRepresentation.DocumentView)]
    [Arguments("/documents/g/assets/a", "/documents/g/assets/a$details", "assetid", "\"other\"", FederationRepresentation.ApiView)]
    [Arguments("/documents/g/assets/a/versions/v1", "/documents/g/assets/a/versions/v1$details", "versionid", "\"V1\"", FederationRepresentation.ApiView)]
    public async Task SuppliedMetadataIdentifiersMustMatchTheTypedPosition(
        string xid, string path, string member, string id, FederationRepresentation representation)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + path, () => Json($$"""{"xid":"{{xid}}","self":"#","{{member}}":{{id}}}"""));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity, xid, representation: representation)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains(member + " must match");
    }

    [Test]
    [Arguments("""{"doc":true}""", false)]
    [Arguments("""["doc",false]""", true)]
    public async Task MalformedEnabledFlagsDoNotAuthorizeDocumentView(string flags, bool inlined)
    {
        var caps = $$"""{"flags":{{flags}}}""";
        await using var app = await StartAsync(app =>
        {
            if (!inlined)
            {
                Bootstrap(app, [], capabilities: caps);
                return;
            }
            var model = RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText();
            app.MapGet("/mount/", () => Json($$$"""
                {"xid":"/","specversion":"1.0-rc4","model":{{{model}}},"capabilities":{{{caps}}}}
                """));
        });
        var failure = await Assert.That(async () =>
        {
            using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
                new() { AllowLoopbackHttp = true });
        }).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("array of strings");
    }

    [Test]
    [Arguments("checked", null)]
    [Arguments("unadvertised", FederationErrorCode.UnsupportedOperation)]
    [Arguments("wrong-self", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("wrong-count", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("wrong-registry", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("omitted-collection", FederationErrorCode.InconsistentSnapshot)]
    public async Task AdvertisedRegistryExportChecksLocalPointersWithoutClaimingASnapshot(
        string scenario, FederationErrorCode? error)
    {
        var exportRequests = 0;
        var otherRequests = 0;
        var effective = RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText();
        await using var app = await StartAsync(app =>
        {
            var available = scenario == "unadvertised" ? "{}" : """{"export":{}}""";
            app.MapGet("/mount/", () => Json($$$"""
                {"registryid":"test","xid":"/","specversion":"1.0-rc4","model":{{{effective}}},"capabilities":{"available":{{{available}}}}}
                """));
            app.MapGet("/mount/export", () =>
            {
                exportRequests++;
                var registry = scenario == "wrong-registry" ? "other" : "test";
                var self = scenario == "wrong-self" ? "#/documents/elsewhere" : "#/documents/g";
                var count = scenario == "wrong-count" ? 2 : 1;
                var assetsUrl = scenario == "omitted-collection" ? "#/documents/g/assets" : "/mount/documents/g/assets";
                return Json($$$"""
                    {"registryid":"{{{registry}}}","specversion":"1.0-rc4","xid":"/","self":"#",
                     "documentscount":{{{count}}},"documentsurl":"#/documents",
                     "documents":{"g":{"xid":"/documents/g","self":"{{{self}}}","documentid":"g","assetsurl":"{{{assetsUrl}}}"}} }
                    """);
            });
            app.MapGet("/mount/documents/g/assets", () =>
            {
                otherRequests++;
                return Results.NotFound();
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        if (error is null)
        {
            var result = await source.ReadExportAsync();
            var root = result.Metadata.GetProperty("entity");
            await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("#/entity");
            await Assert.That(root.GetProperty("documentsurl").GetString()).IsEqualTo("#/entity/documents");
            var group = root.GetProperty("documents").GetProperty("g");
            await Assert.That(group.GetProperty("self").GetString()).IsEqualTo("#/entity/documents/g");
            await Assert.That(group.GetProperty("assetsurl").GetString()).IsEqualTo("/mount/documents/g/assets");
            await Assert.That(source.Context.IsImmutable).IsFalse();
        }
        else
        {
            var failure = await Assert.That(async () => await source.ReadExportAsync()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(error.Value);
        }
        await Assert.That(exportRequests).IsEqualTo(scenario == "unadvertised" ? 0 : 1);
        await Assert.That(otherRequests).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "metaurl", "#/meta")]
    [Arguments(false, "defaultversionurl", "#/versions/v1")]
    [Arguments(true, "defaultversionurl", "#")]
    public async Task DocumentViewRejectsLocalNavigationToAnOmittedMetaOrDefault(
        bool standaloneMeta, string member, string target)
    {
        const string xid = "/documents/g/assets/a";
        var path = standaloneMeta ? xid + "/meta" : xid;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + path + "$doc", () =>
            {
                var root = new JsonObject { ["xid"] = path, ["self"] = "#" };
                if (!standaloneMeta && member == "defaultversionurl")
                {
                    root["meta"] = new JsonObject { ["self"] = "#/meta", ["defaultversionid"] = "v1", [member] = target };
                }
                else { root[member] = target; }
                return Json(root.ToJsonString());
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity, path)));
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(failure.Message).Contains(member);
        await Assert.That(failure.Message).Contains("target omitted");
    }

    [Test]
    [Arguments("""{"modelsource":{},"MODELSOURCE":{"mutable":false}}""", true)]
    [Arguments("""{"export":{},"EXPORT":{"mutable":false}}""", false)]
    [Arguments("""{"modelsource":true}""", false)]
    [Arguments("""{"modelsource":{"mutable":"false"}}""", true)]
    [Arguments("""["modelsource"]""", false)]
    public async Task MalformedAvailableCapabilitiesCannotAuthorizeOptionalReads(string available, bool inlined)
    {
        var caps = $$"""{"available":{{available}}}""";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            if (!inlined)
            {
                Bootstrap(app, requests, capabilities: caps);
                return;
            }
            var model = RegistryModel.Compile(RegistryJson.Parse(ModelSource)).EffectiveModel.RootElement.GetRawText();
            app.MapGet("/mount/", () => Json($$$"""
                {"xid":"/","specversion":"1.0-rc4","model":{{{model}}},"capabilities":{{{caps}}}}
                """));
            app.MapGet("/mount/modelsource", () =>
            {
                requests.Add("/mount/modelsource");
                return Json(ModelSource);
            });
        });
        var failure = await Assert.That(async () =>
        {
            using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
                new() { AllowLoopbackHttp = true });
        }).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(failure.Message).Contains("capability available");
        await Assert.That(requests.Contains("/mount/modelsource")).IsFalse();
    }

    [Test]
    [Arguments("disabled", FederationErrorCode.PolicyDenied)]
    [Arguments("follow", null)]
    [Arguments("loop", FederationErrorCode.LimitExceeded)]
    [Arguments("hop-limit", FederationErrorCode.LimitExceeded)]
    [Arguments("outside", FederationErrorCode.PolicyDenied)]
    [Arguments("caller-denied", FederationErrorCode.PolicyDenied)]
    [Arguments("wrong-xid", FederationErrorCode.InvalidPackage)]
    public async Task MetadataRedirectsRequireOptInAndStayWithinTheSelectedRegistry(
        string scenario, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a";
        const string original = "/mount" + xid + "$doc";
        const string target = "/mount/documents/g/representation";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet(original, (HttpContext context) =>
            {
                requests.Add(context.Request.Path + context.Request.QueryString);
                context.Response.Headers.Location = scenario switch
                {
                    "loop" => original,
                    "outside" => "/elsewhere/representation",
                    _ => "../representation?cursor=%41"
                };
                return Results.StatusCode(307);
            });
            app.MapGet(target, (HttpContext context) =>
            {
                requests.Add(context.Request.Path + context.Request.QueryString);
                if (scenario == "hop-limit")
                {
                    context.Response.Headers.Location = "/mount/third";
                    return Results.StatusCode(308);
                }
                return scenario == "wrong-xid"
                    ? Json("""{"xid":"/documents/g/assets/b","self":"#"}""")
                    : Json("""{"xid":"/documents/g/assets/a","self":"#"}""");
            });
        });
        var credentials = 0;
        var admissions = new List<(string Source, string Target)>();
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new()
            {
                AllowLoopbackHttp = true,
                AuthorizationProvider = (_, _) =>
                {
                    credentials++;
                    return ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(null);
                }
            },
            new()
            {
                FollowSameRegistryRedirects = scenario != "disabled",
                CanFollowRegistryLink = (from, to) =>
                {
                    admissions.Add((from.PathAndQuery, to.PathAndQuery));
                    return scenario != "caller-denied";
                },
                Limits = new FederationReadLimits(maxHops: 1)
            });
        var before = credentials;
        var request = new FederationReadRequest(FederationOperation.Entity, xid);
        if (error is { } expected)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(expected);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
        }
        var followed = scenario is "follow" or "wrong-xid" or "hop-limit";
        await Assert.That(string.Join('|', requests)).IsEqualTo(
            followed ? original + "|" + target + "?cursor=%41" : original);
        await Assert.That(credentials - before).IsEqualTo(followed ? 2 : 1);
        if (scenario == "caller-denied")
        {
            await Assert.That(admissions.Single()).IsEqualTo((original, target + "?cursor=%41"));
        }
    }

    [Test]
    [Arguments(true, true, true)]
    [Arguments(true, false, true)]
    [Arguments(false, true, true)]
    [Arguments(false, false, true)]
    [Arguments(true, true, false)]
    [Arguments(false, true, false)]
    public async Task ApiViewSelfSuffixFollowsTheResourceModel(bool hasDocument, bool correct, bool sameEntity)
    {
        var xid = hasDocument ? "/documents/g/assets/a/versions/v1" : "/categories/g/registries/a";
        var path = "/mount" + xid + (hasDocument ? "$details" : "");
        var linkXid = sameEntity ? xid : hasDocument ? "/documents/g/assets/a/versions/V1" : "/categories/g/registries/A";
        var self = "https://registry.example/public" + linkXid + (hasDocument == correct ? "$details" : "");
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            var entity = new JsonObject { ["xid"] = xid, ["self"] = self };
            if (hasDocument) { entity["documenturl"] = "https://registry.example/public" + linkXid; }
            app.MapGet(path, () => Json(entity.ToJsonString()));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Entity, xid, representation: FederationRepresentation.ApiView);
        if (correct && sameEntity)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo(self);
        }
        else
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(source.Observations.Count).IsEqualTo(before + 1);
    }

    [Test]
    [Arguments("local", null)]
    [Arguments("external", null)]
    [Arguments("mismatch", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("missing", FederationErrorCode.InvalidPackage)]
    [Arguments("missing-self", FederationErrorCode.InvalidPackage)]
    [Arguments("missing-both", FederationErrorCode.InvalidPackage)]
    [Arguments("document-view", FederationErrorCode.InvalidPackage)]
    public async Task DocumentLocatorIsRequiredOnlyInTheDocumentBearingApiView(string variant, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        const string url = "https://registry.example" + xid;
        var doc = variant == "document-view";
        var value = new JsonObject { ["xid"] = xid, ["self"] = doc ? "#" : url + "$details" };
        if (variant is "external" or "mismatch") { value["asseturl"] = "https://example.test/doc"; }
        if (variant is "missing-self" or "missing-both") { value.Remove("self"); }
        if (variant is not ("missing" or "missing-both")) { value["documenturl"] = variant == "external" ? "https://example.test/doc" : url; }
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid + (doc ? "$doc" : "$details"), () => Json(value.ToJsonString()));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Entity, xid,
            representation: doc ? FederationRepresentation.DocumentView : FederationRepresentation.ApiView);
        if (error is { } code) { await Check.Error(() => source.ReadAsync(request).AsTask(), code); }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("documenturl").GetString())
                .IsEqualTo(value["documenturl"]!.GetValue<string>());
        }
    }

    [Test]
    public async Task DocumentViewDoesNotRequireADocFlag()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths, capabilities: """{"available":{"modelsource":{}},"flags":["future-extension"]}""");
            app.MapGet("/mount/documents/g/assets/a$doc", () => Json("""
                {"xid":"/documents/g/assets/a","assetid":"a","self":"#"}
                """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Entity, "/documents/g/assets/a"));
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
    }

    [Test]
    [Arguments(false, FederationErrorCode.InvalidPackage)]
    [Arguments(true, FederationErrorCode.InconsistentSnapshot)]
    public async Task CaseCollidingCollectionMembersAreNotACompleteCoreCollection(
        bool splitPages, FederationErrorCode expected)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets", (HttpContext context) =>
            {
                if (!splitPages)
                {
                    return Json("""
                        {"a":{"xid":"/documents/g/assets/a","self":"https://registry.example/documents/g/assets/a$details","assetid":"a"},
                         "A":{"xid":"/documents/g/assets/A","self":"https://registry.example/documents/g/assets/A$details","assetid":"A"}}
                        """);
                }
                if (context.Request.Query["page"] == "two")
                {
                    return Json("""{"A":{"xid":"/documents/g/assets/A","self":"https://registry.example/documents/g/assets/A$details","assetid":"A"}}""");
                }
                context.Response.Headers.Link = "<?page=two>;rel=next;count=2";
                return Json("""{"a":{"xid":"/documents/g/assets/a","self":"https://registry.example/documents/g/assets/a$details","assetid":"a"}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Collection,
            "/documents/g/assets", representation: FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(expected);
    }

    [Test]
    [Arguments("stage", "", "/documents/empty")]
    [Arguments("stage", "null", "/documents/literal")]
    [Arguments("stage", "CAF\u00c9", "/documents/composed")]
    [Arguments("stage", "CAFE\u0301", "/documents/decomposed")]
    [Arguments("release.channel", "STABLE", "/documents/dotted")]
    [Arguments("release", "stable", null)]
    public async Task HttpCollectionSelectionKeepsLabelKeysAndValuesLiteral(
        string key, string value, string? expected)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, [], capabilities: """{"flags":null}""");
            app.MapGet("/mount/documents", () => Json("""
                {
                  "absent":{"xid":"/documents/absent"},
                  "empty":{"xid":"/documents/empty","labels":{"stage":""}},
                  "literal":{"xid":"/documents/literal","labels":{"stage":"null"}},
                  "composed":{"xid":"/documents/composed","labels":{"stage":"caf\u00e9"}},
                  "decomposed":{"xid":"/documents/decomposed","labels":{"stage":"cafe\u0301"}},
                  "dotted":{"xid":"/documents/dotted","labels":{"release.channel":"stable"}}
                }
                """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents", new(key, value),
            FederationRepresentation.ApiView);
        if (expected is null)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.NotFound);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(expected);
        }
        await Assert.That(source.Observations.Count).IsEqualTo(before + 1);
        await Assert.That(source.Observations[^1].RequestUri.PathAndQuery).IsEqualTo("/mount/documents");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentViewSelectionValidatesNonmatchingMembers(bool corrupt)
    {
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            var otherSelf = corrupt ? "#/a" : "#/b";
            app.MapGet("/mount/documents$doc", () => Json($$$"""
                {
                  "a":{"xid":"/documents/a","self":"#/a","labels":{"stage":"prod"}},
                  "b":{"xid":"/documents/b","self":"{{{otherSelf}}}","labels":{"stage":"test"}}
                }
                """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents", new("stage", "prod"));
        if (corrupt)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo("/documents/a");
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
        }
    }

    [Test]
    [Arguments("true", "false", null)]
    [Arguments("false", "false", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("true", "true", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("\"true\"", "false", FederationErrorCode.InvalidPackage)]
    public async Task DocumentViewLabelSelectionUsesTheExplicitDefaultVersionMetadata(
        string selectedMarker, string otherMarker, FederationErrorCode? error)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets$doc", () => Json($$$$$"""
                {"a":{"xid":"/documents/g/assets/a","assetid":"a","self":"#/a",
                  "meta":{"xid":"/documents/g/assets/a/meta","assetid":"a","self":"#/a/meta","defaultversionid":"v1"},
                  "versions":{
                    "v1":{"xid":"/documents/g/assets/a/versions/v1","versionid":"v1","self":"#/a/versions/v1",
                          "isdefault":{{{{{selectedMarker}}}}},"labels":{"stage":"production"}},
                    "v2":{"xid":"/documents/g/assets/a/versions/v2","versionid":"v2","self":"#/a/versions/v2",
                          "isdefault":{{{{{otherMarker}}}}},"labels":{"stage":"development"}}
                  }}}
                """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents/g/assets", new("stage", "PRODUCTION"));
        if (error is { } expected)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(expected);
            return;
        }
        var result = await source.ReadAsync(request);
        await Assert.That(result.SelectedXid).IsEqualTo("/documents/g/assets/a");
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("versions").GetProperty("v1").GetProperty("labels")
            .GetProperty("stage").GetString()).IsEqualTo("production");
        await Assert.That(source.LastCapture!.VersionXids.Order(StringComparer.Ordinal)
            .SequenceEqual(["/documents/g/assets/a/versions/v1", "/documents/g/assets/a/versions/v2"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentViewAliasSelectionRejectsRetargetingDuringLabelProjection(bool retargeted)
    {
        const string xid = "/documents/g/assets/alias";
        const string original = "/documents/g/assets/original";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/g/assets$doc", (HttpContext context) =>
            {
                requests.Add(context.Request.Path + context.Request.QueryString);
                return Json($$$"""
                    {"alias":{"xid":"{{{xid}}}","self":"#/alias","meta":{"xid":"{{{xid}}}/meta","self":"#/alias/meta",
                      "xref":"{{{original}}}"
                    }}
                    }
                    """);
            });
            app.MapGet("/mount" + xid + "$details", (HttpContext context) =>
            {
                requests.Add(context.Request.Path);
                return Json($$$"""{"xid":"{{{xid}}}","self":"https://registry.example{{{xid}}}$details","documenturl":"https://registry.example{{{xid}}}","versionid":"v1","labels":{"stage":"prod"}}""");
            });
            app.MapGet("/mount" + xid + "/meta", (HttpContext context) =>
            {
                requests.Add(context.Request.Path);
                var target = retargeted ? "/documents/g/assets/new" : original;
                return Json($$"""{"xid":"{{xid}}/meta","xref":"{{target}}"}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents/g/assets", new("stage", "prod"));
        if (retargeted)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            var entity = result.Metadata.GetProperty("entity");
            await Assert.That(entity.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(original);
            await Assert.That(entity.TryGetProperty("versions", out _)).IsFalse();
        }
        await Assert.That(string.Join('|', requests)).IsEqualTo(
            "/mount/documents/g/assets$doc|/mount" + xid + "$details|/mount" + xid + "/meta");
    }

    [Test]
    [Arguments(404, "not_found", FederationErrorCode.Unavailable)]
    [Arguments(503, "busy", FederationErrorCode.Unavailable)]
    [Arguments(403, "access_denied", FederationErrorCode.PolicyDenied)]
    public async Task DocumentViewSelectionDoesNotTreatFailedMemberMetadataAsAbsence(
        int status, string type, FederationErrorCode expected)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets$doc", () => Json("""
                {"a":{"xid":"/documents/g/assets/a","assetid":"a","self":"#/a"}}
                """));
            app.MapGet("/mount/documents/g/assets/a$details", () => Results.Text(
                $$"""{"type":"#{{type}}","detail":"member metadata unavailable"}""",
                "application/problem+json", statusCode: status));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Collection,
            "/documents/g/assets", new("stage", "production"))));
        await Assert.That(error.Code).IsEqualTo(expected);
        await Assert.That(error.HttpStatusCode).IsEqualTo(status);
        await Assert.That(error.HttpProblemDetails.GetProperty("type").GetString()).IsEqualTo("#" + type);
        await Assert.That(source.Observations.Count(entry => entry.SelectedXid == "/documents/g/assets/a")).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExplicitVersionReadDoesNotAcceptADifferentCaseVersion(bool document)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        var responses = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid, (HttpContext context) =>
            {
                responses++;
                context.Response.Headers["xRegistry-versionid"] = "V1";
                return Results.Bytes([1], "application/octet-stream");
            });
            app.MapGet("/mount" + xid + "$details", () =>
            {
                responses++;
                return Json("""{"xid":"/documents/g/assets/a/versions/V1","versionid":"V1"}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var failure = await FailureAsync(() => source.ReadAsync(new(
            document ? FederationOperation.Document : FederationOperation.Entity, xid,
            representation: FederationRepresentation.ApiView)));
        await Assert.That(failure.Code).IsEqualTo(
            document ? FederationErrorCode.InconsistentSnapshot : FederationErrorCode.InvalidPackage);
        if (document) { await Assert.That(failure.HttpStatusCode).IsEqualTo(200); }
        await Assert.That(responses).IsEqualTo(1);
        await Assert.That(source.Observations[^1].RequestUri.AbsolutePath)
            .IsEqualTo("/mount" + xid + (document ? "" : "$details"));
    }

    [Test]
    [Arguments("/documents/g/assets/a/versions/v%3A1", "a", true, null)]
    [Arguments("/documents/g/assets/b/versions/v%3A1", "a", true, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("/documents/g/assets/a/versions/v%3A1", "A", true, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("https://example.test/versions/v1", "a", true, FederationErrorCode.InvalidPackage)]
    [Arguments("/documents/g/assets/b/versions/v%3A1", "a", false, FederationErrorCode.InconsistentSnapshot)]
    public async Task RawDocumentIdentityChecksAllSuppliedCoreIdentityHeaders(
        string reportedXid, string reportedResourceId, bool raw, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a/versions/v%3A1";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/g/assets/a/versions/v:1", (HttpContext context) =>
            {
                context.Response.Headers["xRegistry-xid"] = RegistryHeaderEncoding.Encode(reportedXid);
                context.Response.Headers["xRegistry-assetid"] = reportedResourceId;
                context.Response.Headers["xRegistry-versionid"] = "v%3A1";
                if (raw) { return Results.Bytes([1], "application/octet-stream"); }
                context.Response.Headers.Location = "https://example.test/document";
                return Results.StatusCode(303);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Document, xid);
        if (error is { } expected)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(expected);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(raw ? 200 : 303);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("01");
        }
        await Assert.That(source.Observations.Count).IsEqualTo(before + (error is null ? 3 : 2));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CaptureIncludesOnlyReturnedVersionsAndIgnoresOpaqueVersionMaps(bool select)
    {
        const string collection = "/categories/g/registries";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + collection, () => Json("""
                {"one":{"xid":"/categories/g/registries/one","self":"https://registry.example/categories/g/registries/one",
                  "labels":{"area":"east"},"versionid":"v:1","versions":{"v:1":{},"v2":{}},
                  "extension":{"versions":{"unrelated":{}}}},
                 "two":{"xid":"/categories/g/registries/two","self":"https://registry.example/categories/g/registries/two",
                  "labels":{"area":"west"},"versionid":"v3"}}
                """));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        await source.ReadAsync(new(FederationOperation.Collection, collection,
            select ? new("area", "east") : null, FederationRepresentation.ApiView));
        var expected = new List<string> { collection + "/one/versions/v%3A1", collection + "/one/versions/v2" };
        if (!select) { expected.Add(collection + "/two/versions/v3"); }
        await Assert.That(source.LastCapture!.VersionXids.Order(StringComparer.Ordinal).SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task LiveRecheckDetectsAChangedNonmatchingPageEvenWhenSelectionIsStable()
    {
        var reads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents", (HttpContext context) =>
            {
                reads++;
                if (!context.Request.QueryString.HasValue)
                {
                    context.Response.Headers.Link = "<?next>;rel=next";
                    return Json("""{"one":{"xid":"/documents/one","labels":{"area":"east"}}}""");
                }
                var label = reads == 2 ? "west" : "north";
                return Json($$$$"""{"two":{"xid":"/documents/two","labels":{"area":"{{{{label}}}}"}}}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true }, new() { RecheckLiveCapture = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Collection,
            "/documents", new("area", "east"), FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(reads).IsEqualTo(4);
        await Assert.That(source.LastCapture!.SelectedXid).IsNull();
    }

    [Test]
    [Arguments("stable", null, 2)]
    [Arguments("bytes", FederationErrorCode.InconsistentSnapshot, 2)]
    [Arguments("etag", FederationErrorCode.InconsistentSnapshot, 2)]
    [Arguments("default", FederationErrorCode.InconsistentSnapshot, 1)]
    [Arguments("denied", FederationErrorCode.PolicyDenied, 2)]
    [Arguments("budget", FederationErrorCode.LimitExceeded, 1)]
    public async Task LiveRecheckVerifiesDependentRepresentationsWithoutRetryingFailures(
        string scenario, FederationErrorCode? expected, int documentReads)
    {
        const string resource = "/documents/g/assets/a";
        var meta = 0;
        var documents = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + resource + "/meta", () =>
            {
                var id = ++meta > 2 && scenario == "default" ? "v2" : "v1";
                return Json($$"""{"xid":"{{resource}}/meta","defaultversionid":"{{id}}"}""");
            });
            app.MapGet("/mount" + resource + "/versions/{id}", (HttpContext http) =>
            {
                documents++;
                if (documents > 1 && scenario == "denied") { return Results.StatusCode(403); }
                http.Response.Headers.ETag = documents > 1 && scenario == "etag" ? "\"other\"" : "\"first\"";
                return Results.Bytes(documents > 1 && scenario == "bytes" ? [2] : [1], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true }, new()
            {
                RecheckLiveCapture = true,
                Limits = new(maxRequests: scenario == "budget" ? 7 : 10)
            });
        var request = new FederationReadRequest(FederationOperation.Document, resource);
        if (expected is { } code)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(code);
            await Assert.That(source.LastCapture!.IsComplete).IsFalse();
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(resource + "/versions/v1");
            await Assert.That(source.LastCapture!.ObservationCount).IsEqualTo(6);
            await Assert.That(result.Context.IsImmutable).IsFalse();
        }
        await Assert.That(documents).IsEqualTo(documentReads);
    }

    [Test]
    public async Task SameVersionWithUnchangedMetaCanStillFailARepresentationRecheck()
    {
        const string resource = "/documents/g/assets/a";
        const string version = resource + "/versions/v1";
        var changed = false;
        var conditions = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + version, (HttpContext http) =>
            {
                var tag = changed ? "\"second\"" : "\"first\"";
                var condition = http.Request.Headers.IfMatch.ToString();
                conditions.Add(condition);
                http.Response.Headers.ETag = tag;
                if (condition.Length != 0 && condition != tag) { return Results.StatusCode(412); }
                return Results.Bytes(changed ? [2] : [1], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var first = await source.ReadAsync(new(FederationOperation.Document, resource));
        var tag = source.Observations.Single(item => item.SelectedXid == version).ETag!;
        changed = true;
        var error = await FailureAsync(() => source.ReadDocumentIfMatchAsync(first.SelectedXid, tag));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(error.HttpStatusCode).IsEqualTo(412);
        await Assert.That(source.LastCapture!.IsComplete).IsFalse();
        await Assert.That(source.LastCapture.VersionXids).IsEmpty();
        var second = await source.ReadAsync(new(FederationOperation.Document, resource));
        await Assert.That(source.LastCapture!.VersionXids.Single()).IsEqualTo(version);
        await Assert.That(second.SelectedXid).IsEqualTo(first.SelectedXid);
        await Assert.That(await DirectoryMappingTests.ReadHex(first.Document!)).IsEqualTo("01");
        await Assert.That(await DirectoryMappingTests.ReadHex(second.Document!)).IsEqualTo("02");
        await Assert.That(conditions.SequenceEqual(["", "\"first\"", ""])).IsTrue();
        await Assert.That(source.Context.IsImmutable).IsFalse();
    }

    [Test]
    public async Task CrossOriginReadRedirectStopsBeforeAnotherCredentialDecisionOrRequest()
    {
        var contacts = 0;
        await using var other = await StartAsync(app => app.Run(context =>
        {
            Interlocked.Increment(ref contacts);
            return Task.CompletedTask;
        }));
        var credentials = new List<Uri>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount/documents/g", (HttpContext http) =>
            {
                http.Response.Headers.SetCookie = "scope=local; Path=/";
                http.Response.Headers.Location = new Uri(new Uri(other.Urls.Single()), "/mount/documents/g").AbsoluteUri;
                return Results.StatusCode(307);
            });
        });
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        using var source = await HttpFederationReadSource.OpenAsync(root,
            new()
            {
                AllowLoopbackHttp = true,
                AuthorizationProvider = (uri, _) =>
                {
                    credentials.Add(uri);
                    return ValueTask.FromResult<System.Net.Http.Headers.AuthenticationHeaderValue?>(new("Bearer", "local-only"));
                }
            }, new() { FollowSameRegistryRedirects = true });
        var before = credentials.Count;
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Entity, "/documents/g",
            representation: FederationRepresentation.ApiView)));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(credentials.Count).IsEqualTo(before + 1);
        await Assert.That(credentials.All(uri => uri.Authority == root.Authority)).IsTrue();
        await Assert.That(contacts).IsZero();
    }

    [Test]
    [Arguments(200, "\"pinned\"", true)]
    [Arguments(200, null, false)]
    [Arguments(200, "\"changed\"", false)]
    [Arguments(200, "W/\"pinned\"", false)]
    [Arguments(200, "repeated", false)]
    [Arguments(206, "\"pinned\"", false)]
    [Arguments(303, "\"pinned\"", false)]
    [Arguments(304, "\"pinned\"", false)]
    [Arguments(307, "\"pinned\"", false)]
    [Arguments(412, "\"pinned\"", false)]
    [Arguments(412, "uncodable-problem", false)]
    public async Task ConditionalRawVersionReadNeverMovesItsValidatorOrReturnsUnconfirmedBytes(
        int status, string? replyEtag, bool succeeds)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        const string route = "/mount" + xid;
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet(route, (HttpContext http) =>
            {
                requests.Add(http.Request.Path + "|" + http.Request.Headers.IfMatch);
                if (replyEtag == "uncodable-problem")
                {
                    http.Response.Headers.ContentEncoding = "unsupported";
                    return Results.Text("""{"type":"#precondition_failed"}""", "application/problem+json", statusCode: status);
                }
                if (replyEtag == "repeated")
                {
                    http.Response.Headers.Append("ETag", "\"pinned\"");
                    http.Response.Headers.Append("ETag", "\"pinned\"");
                }
                else if (replyEtag is not null) { http.Response.Headers.ETag = replyEtag; }
                if (status is 303 or 307) { http.Response.Headers.Location = route[..^1] + "2"; }
                return status == 200 ? Results.Bytes([0, 255], "application/octet-stream") : Results.StatusCode(status);
            });
            app.MapGet(route[..^1] + "2", (HttpContext http) =>
            {
                requests.Add(http.Request.Path);
                return Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true },
            new() { FollowSameRegistryRedirects = true });
        var before = source.Observations.Count;
        await Assert.That(async () => await source.ReadDocumentIfMatchAsync("/documents/g/assets/a", "\"pinned\""))
            .Throws<ArgumentException>();
        await Assert.That(async () => await source.ReadDocumentIfMatchAsync(xid, "W/\"pinned\""))
            .Throws<ArgumentException>();
        await Assert.That(source.Observations.Count).IsEqualTo(before);
        ValueTask<FederationReadResult> Read() => source.ReadDocumentIfMatchAsync(xid, "\"pinned\"");
        if (succeeds)
        {
            var result = await Read();
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
        }
        else
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(status == 304 ? FederationErrorCode.Unavailable : FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(status);
        }
        await Assert.That(requests.Single()).IsEqualTo(route + "|\"pinned\"");
        await Assert.That(source.Observations.Count).IsEqualTo(before + (succeeds ? 3 : 2));
    }

    [Test]
    [Arguments(null, null)]
    [Arguments("inline; filename=a", null)]
    [Arguments("attachment; filename=\"\\a\"", null)]
    [Arguments("attachment; FILENAME=\"a\"", null)]
    [Arguments("attachment; filename=v1", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("attachment; filename=A", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("attachment; filename=\"path/a\"", FederationErrorCode.InvalidPackage)]
    [Arguments("attachment; filename=a; FILENAME=a", FederationErrorCode.InvalidPackage)]
    [Arguments("attachment; filename*=UTF-8''a", FederationErrorCode.InvalidPackage)]
    public async Task RawVersionContentDispositionUsesTheCoreResourceId(string? disposition, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid, (HttpContext http) =>
            {
                if (disposition is not null) { http.Response.Headers.ContentDisposition = disposition; }
                return Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        ValueTask<FederationReadResult> Read() => source.ReadAsync(new(FederationOperation.Document, xid));
        if (error is null)
        {
            await Assert.That(await DirectoryMappingTests.ReadHex((await Read()).Document!)).IsEqualTo("00FF");
        }
        else
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(error.Value);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
            await Assert.That(failure.Message).Contains("Content-Disposition");
        }
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("application/example+json; profile=\"sensor\"", true)]
    [Arguments("application/*", false)]
    [Arguments("not a media type", false)]
    [Arguments("application/json; charset=utf-8; CHARSET=ascii", false)]
    public async Task RawDocumentPreservesOnlyValidSuppliedContentType(string? type, bool valid)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid, async (HttpContext context) =>
            {
                if (type is not null) { context.Response.Headers.ContentType = type; }
                await context.Response.Body.WriteAsync(new byte[] { 0, 255 }, context.RequestAborted);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Document, xid);
        if (!valid)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
            return;
        }
        var result = await source.ReadAsync(request);
        await Assert.That(result.Document!.ContentType).IsEqualTo(type);
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document)).IsEqualTo("00FF");
    }

    [Test]
    [Arguments(null, true)]
    [Arguments("https://external.example.test/document", false)]
    [Arguments("../external-document", false)]
    public async Task RawExactVersionCannotReturnInlineBytesWithAnExternalDocumentUrl(string? documentUrl, bool accepted)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, requests);
            app.MapGet("/mount" + xid, (HttpContext http) =>
            {
                requests.Add(http.Request.Path);
                if (documentUrl is not null) { http.Response.Headers["xRegistry-asseturl"] = documentUrl; }
                return Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var count = requests.Count;
        ValueTask<FederationReadResult> Read() => source.ReadAsync(new(FederationOperation.Document, xid));
        if (accepted)
        {
            await Assert.That(await DirectoryMappingTests.ReadHex((await Read()).Document!)).IsEqualTo("00FF");
        }
        else
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
            await Assert.That(failure.Message).Contains("local bytes and an external Document URL");
        }
        await Assert.That(requests.Count).IsEqualTo(count + 1);
    }

    [Test]
    [Arguments("raw", null)]
    [Arguments("details", FederationErrorCode.InvalidPackage)]
    [Arguments("details-header", null)]
    [Arguments("wrong-details-header", FederationErrorCode.InvalidPackage)]
    [Arguments("relative", FederationErrorCode.InvalidPackage)]
    [Arguments("query", FederationErrorCode.InvalidPackage)]
    [Arguments("other", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("redirect-other", FederationErrorCode.InconsistentSnapshot)]
    public async Task RawVersionSelfHeaderMustIdentifyTheSelectedVersion(string scenario, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        const string route = "/mount" + xid;
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, requests);
            app.MapGet(route, (HttpContext http) =>
            {
                requests.Add(http.Request.Path);
                var exact = $"{http.Request.Scheme}://{http.Request.Host}{route}";
                if (scenario is "details-header" or "wrong-details-header")
                {
                    http.Response.Headers["xRegistry-detailsurl"] = scenario == "details-header" ? exact + "$details" : exact;
                }
                http.Response.Headers["xRegistry-self"] = scenario switch
                {
                    "relative" => route,
                    "query" => exact + "?doc",
                    "details" => exact + "$details",
                    "other" or "redirect-other" => exact[..^1] + "2",
                    _ => exact
                };
                return scenario == "redirect-other" ? Results.StatusCode(303) :
                    Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var count = requests.Count;
        ValueTask<FederationReadResult> Read() => source.ReadAsync(new(FederationOperation.Document, xid));
        if (error is null)
        {
            var result = await Read();
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
        }
        else
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(error.Value);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(scenario == "redirect-other" ? 303 : 200);
            await Assert.That(failure.Message).Contains(scenario == "wrong-details-header" ? "xRegistry-detailsurl" : "xRegistry-self");
        }
        await Assert.That(requests.Count).IsEqualTo(count + 1);
    }

    [Test]
    [Arguments(null, false, null)]
    [Arguments("v1", false, null)]
    [Arguments("/mount/documents/g/assets/a/versions/v%31", false, null)]
    [Arguments("V1", false, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("v2", false, FederationErrorCode.InconsistentSnapshot)]
    [Arguments("v1$details", false, FederationErrorCode.InvalidPackage)]
    [Arguments("v1?doc", false, FederationErrorCode.InvalidPackage)]
    [Arguments("v1", true, FederationErrorCode.InvalidPackage)]
    public async Task RawExactVersionContentLocationMustIdentifyTheSameRepresentation(
        string? location, bool repeat, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a/versions/v1";
        var requests = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, requests);
            app.MapGet("/mount" + xid, (HttpContext http) =>
            {
                requests.Add(http.Request.Path);
                if (location is not null) { http.Response.Headers.Append("Content-Location", location); }
                if (repeat) { http.Response.Headers.Append("Content-Location", location); }
                return Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(
            new Uri(new Uri(app.Urls.Single()), "/mount/"), new() { AllowLoopbackHttp = true });
        var count = requests.Count;
        ValueTask<FederationReadResult> Read() => source.ReadAsync(new(FederationOperation.Document, xid));
        if (error is null)
        {
            var result = await Read();
            await Assert.That(result.SelectedXid).IsEqualTo(xid);
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
        }
        else
        {
            var failure = await Assert.That(async () => await Read()).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(error.Value);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        }
        await Assert.That(requests.Count).IsEqualTo(count + 1);
    }

    [Test]
    [Arguments("a/versions/v%3A1$details", null)]
    [Arguments("/mount/documents/g/assets/a/versions/v:1", null)]
    [Arguments("a/versions/V%3A1$details", FederationErrorCode.InconsistentSnapshot)]
    [Arguments("/outside/documents/g/assets/a/versions/v:1", FederationErrorCode.InvalidPackage)]
    public async Task DefaultResourceContentLocationIsCheckedWithoutFollowingIt(string location, FederationErrorCode? error)
    {
        const string xid = "/documents/g/assets/a";
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + xid + "$details", (HttpContext context) =>
            {
                context.Response.Headers.ContentLocation = location;
                return Json("""{"xid":"/documents/g/assets/a","versionid":"v:1","self":"https://registry.example/documents/g/assets/a$details","documenturl":"https://registry.example/documents/g/assets/a"}""");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var before = source.Observations.Count;
        var request = new FederationReadRequest(FederationOperation.Entity, xid, representation: FederationRepresentation.ApiView);
        if (error is { } expected)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(expected);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("versionid").GetString()).IsEqualTo("v:1");
        }
        await Assert.That(source.Observations.Count).IsEqualTo(before + 1);
    }

    [Test]
    [Arguments(false, "false", null)]
    [Arguments(true, "true", null)]
    [Arguments(true, "false", FederationErrorCode.InconsistentSnapshot)]
    [Arguments(true, "FALSE", FederationErrorCode.InvalidPackage)]
    public async Task RawDocumentDefaultMarkerCannotContradictTheSelection(
        bool defaultRead, string marker, FederationErrorCode? error)
    {
        const string resource = "/documents/g/assets/a";
        const string version = resource + "/versions/v1";
        var metadataReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + resource + "/meta", () =>
            {
                metadataReads++;
                return Json("""{"xid":"/documents/g/assets/a/meta","defaultversionid":"v1"}""");
            });
            app.MapGet("/mount" + version, (HttpContext context) =>
            {
                context.Response.Headers["xRegistry-isdefault"] = marker;
                return Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Document, defaultRead ? resource : version);
        if (error is { } expected)
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(expected);
            await Assert.That(failure.HttpStatusCode).IsEqualTo(200);
        }
        else
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(version);
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
        }
        await Assert.That(metadataReads).IsEqualTo(error is null ? 2 : 1);
    }

    [Test]
    [Arguments("v:1", true)]
    [Arguments("v%3A1", false)]
    public async Task DefaultDocumentSelectionEncodesCoreIdOnlyWhenBuildingTheVersionUrl(string defaultId, bool valid)
    {
        const string resource = "/documents/g/assets/a";
        const string version = resource + "/versions/v%3A1";
        var versionReads = 0;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, []);
            app.MapGet("/mount" + resource + "/meta", () =>
                Json($$"""{"xid":"{{resource}}/meta","defaultversionid":"{{defaultId}}"}"""));
            app.MapGet("/mount" + resource + "/versions/v:1", () =>
            {
                versionReads++;
                return Results.Bytes([0, 255], "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Document, resource);
        if (valid)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(version);
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
        }
        else
        {
            var failure = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        await Assert.That(versionReads).IsEqualTo(valid ? 1 : 0);
    }

    [Test]
    public async Task DocumentVersionHeadersAreDecodedBeforeComparingCoreIdentity()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a/versions/v:1", (HttpContext context) =>
            {
                context.Response.Headers["xRegistry-versionid"] = "%76%3A1";
                return Results.Bytes(new byte[] { 0, 255 }, "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Document, "/documents/g/assets/a/versions/v%3A1"));
        await Assert.That(result.SelectedXid).IsEqualTo("/documents/g/assets/a/versions/v%3A1");
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
    }

    [Test]
    [Arguments("v\"1\"")]
    [Arguments("\"v\"%31")]
    public async Task GroupedVersionHeadersAreDecodedBeforeComparingCoreIdentity(string header)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a/versions/v1", (HttpContext context) =>
            {
                context.Response.Headers["xRegistry-versionid"] = header;
                return Results.Bytes(new byte[] { 0, 255 }, "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var result = await source.ReadAsync(new(FederationOperation.Document, "/documents/g/assets/a/versions/v1"));
        await Assert.That(result.SelectedXid).IsEqualTo("/documents/g/assets/a/versions/v1");
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!)).IsEqualTo("00FF");
    }

    [Test]
    public async Task APreviouslySelectedDefaultCannotBecomeASuccessfulAbsentCapture()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a/meta", () => Json("""
                {"xid":"/documents/g/assets/a/meta","defaultversionid":"v1"}
                """));
            app.MapGet("/mount/documents/g/assets/a/versions/v1", () => Results.Text(
                """{"type":"https://github.com/xregistry/spec/blob/main/core/spec.md#not_found","detail":"removed"}""",
                "application/problem+json", statusCode: 404));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/documents/g/assets/a")));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(error.HttpStatusCode).IsEqualTo(404);
        await Assert.That(error.HttpProblemDetails.GetProperty("detail").GetString()).IsEqualTo("removed");
    }

    [Test]
    public async Task EnabledCapabilitiesReadsHonorTheSameResultBudgetAsOtherMetadata()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths));
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true }, new() { Limits = new(maxResultBytes: 1) });
        var before = paths.Count;
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Capabilities, "/")));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(paths.Count).IsEqualTo(before);
    }

    [Test]
    [Arguments("%GG", FederationErrorCode.InvalidPackage)]
    [Arguments("v1,other", FederationErrorCode.InvalidPackage)]
    [Arguments("\"v1\",other", FederationErrorCode.InvalidPackage)]
    [Arguments("other", FederationErrorCode.InconsistentSnapshot)]
    public async Task InvalidOrMismatchedVersionHeadersFailWithStructuredOutcomes(string header, FederationErrorCode expected)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a/versions/v1", (HttpContext context) =>
            {
                context.Response.Headers["xRegistry-versionid"] = header;
                return Results.Bytes(new byte[] { 0, 255 }, "application/octet-stream");
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document, "/documents/g/assets/a/versions/v1")));
        await Assert.That(error.Code).IsEqualTo(expected);
    }

    [Test]
    [Arguments("v1", true)]
    [Arguments("v2", false)]
    public async Task UninlinedDocumentViewLabelsRequireMetadataOnlyAcquisitionAtTheSameDefault(string returnedVersion, bool matches)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets$doc", () => Json("""
                {"a":{"xid":"/documents/g/assets/a","self":"#/a","meta":{"defaultversionid":"v1","self":"#/a/meta"}}}
                """));
            app.MapGet("/mount/documents/g/assets/a$details", (HttpContext context) =>
            {
                paths.Add(context.Request.Path);
                return Json($$$"""{"xid":"/documents/g/assets/a","self":"https://registry.example/documents/g/assets/a$details","documenturl":"https://registry.example/documents/g/assets/a","versionid":"{{{returnedVersion}}}","labels":{"stage":"prod"}}""");
            });
            app.MapGet("/mount/documents/g/assets/a", (Func<IResult>)(() =>
                throw new InvalidOperationException("Selection must not acquire domain bytes.")));
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Collection, "/documents/g/assets", new("stage", "prod"));
        if (matches)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
            await Assert.That(result.Metadata.GetProperty("entity").TryGetProperty("labels", out _)).IsFalse();
        }
        else
        {
            var error = await FailureAsync(() => source.ReadAsync(request));
            await Assert.That(error.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        await Assert.That(paths.Count(path => path == "/mount/documents/g/assets/a$details")).IsEqualTo(1);
    }

    [Test]
    public async Task UnresolvedModelIncludesAreAnExplicitUnsupportedCapabilityRatherThanMalformedData()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths,
            capturedModelSource: """{"$include":"https://models.example/complete"}"""));
        var error = await Assert.That(async () =>
        {
            using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
                new() { AllowLoopbackHttp = true });
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected explicit unresolved model failure.");
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(paths.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task HttpModelIncludesHonorSessionDepthBeforeAcquiringAnotherDocument(int depth, bool complete)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths,
            capturedModelSource: """{"$include":"https://models.example/first"}"""));
        var resolver = new CapturedModelResolver(nested: true);
        var root = new Uri(new Uri(app.Urls.Single()), "/mount/");
        if (complete)
        {
            using var source = await HttpFederationReadSource.OpenAsync(root,
                new() { AllowLoopbackHttp = true }, new() { ModelResolver = resolver, Limits = new(maxDepth: depth) });
            await Assert.That(source.Model.Groups["documents"].Resources["assets"].HasDocument).IsTrue();
        }
        else
        {
            var failure = await Assert.That(async () =>
            {
                using var source = await HttpFederationReadSource.OpenAsync(root,
                    new() { AllowLoopbackHttp = true }, new() { ModelResolver = resolver, Limits = new(maxDepth: depth) });
            }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected model depth rejection.");
            await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        }
        await Assert.That(resolver.Calls).IsEqualTo(depth);
        await Assert.That(resolver.Requested!.AbsoluteUri)
            .IsEqualTo(complete ? "https://models.example/complete" : "https://models.example/first");
    }

    [Test]
    public async Task ModelIncludesUseOnlyTheExplicitResolverAndShareTheSessionBudgets()
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app => Bootstrap(app, paths,
            capturedModelSource: """{"$include":"https://models.example/complete"}"""));
        var resolver = new CapturedModelResolver();
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true }, new() { ModelResolver = resolver });
        await Assert.That(resolver.Calls).IsEqualTo(1);
        await Assert.That(resolver.Requested!.AbsoluteUri).IsEqualTo("https://models.example/complete");
        await Assert.That(source.Model.Groups["documents"].Resources["assets"].HasDocument).IsTrue();
        await Assert.That(source.Model.Source.RootElement.GetProperty("$include").GetString()).IsEqualTo("https://models.example/complete");
        await Assert.That(paths.Count).IsEqualTo(4);

        var limited = new CapturedModelResolver();
        var failure = await Assert.That(async () =>
        {
            using var rejected = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
                new() { AllowLoopbackHttp = true }, new() { ModelResolver = limited, Limits = new(maxRequests: 4) });
        }).Throws<FederationException>() ?? throw new InvalidOperationException("Expected the shared request budget to reject.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(limited.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InterruptedDocumentReadsPreserveTransportFailureForExplicitAndDefaultVersions(bool capture)
    {
        var paths = new List<string>();
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a/meta", () => Json("""
                {"xid":"/documents/g/assets/a/meta","defaultversionid":"v1"}
                """));
            app.MapGet("/mount/documents/g/assets/a/versions/v1", (HttpContext context) =>
            {
                context.Abort();
                return Task.CompletedTask;
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var error = await FailureAsync(() => source.ReadAsync(new(FederationOperation.Document,
            capture ? "/documents/g/assets/a" : "/documents/g/assets/a/versions/v1")));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NotModifiedWithoutAStoredRepresentationIsAnIncompleteCapture(bool previouslyRead)
    {
        var paths = new List<string>();
        var requests = 0;
        var conditional = false;
        await using var app = await StartAsync(app =>
        {
            Bootstrap(app, paths);
            app.MapGet("/mount/documents/g/assets/a$details", (HttpContext context) =>
            {
                requests++;
                conditional |= context.Request.Headers.ContainsKey("If-None-Match") ||
                    context.Request.Headers.ContainsKey("If-Modified-Since") ||
                    context.Request.Headers.ContainsKey("If-Match") ||
                    context.Request.Headers.ContainsKey("If-Range");
                if (previouslyRead && requests == 1)
                {
                    context.Response.Headers.ETag = "W/\"observed\"";
                    return Json("""{"xid":"/documents/g/assets/a","self":"https://registry.example/documents/g/assets/a$details","assetid":"a"}""");
                }
                return Results.StatusCode(304);
            });
        });
        using var source = await HttpFederationReadSource.OpenAsync(new Uri(new Uri(app.Urls.Single()), "/mount/"),
            new() { AllowLoopbackHttp = true });
        var request = new FederationReadRequest(FederationOperation.Entity, "/documents/g/assets/a",
            representation: FederationRepresentation.ApiView);
        if (previouslyRead)
        {
            var result = await source.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo("/documents/g/assets/a");
            await Assert.That(source.Observations[^1].ETag).IsEqualTo("W/\"observed\"");
        }
        var error = await FailureAsync(() => source.ReadAsync(request));
        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(error.HttpStatusCode).IsEqualTo(304);
        await Assert.That(conditional).IsFalse();
        await Assert.That(requests).IsEqualTo(previouslyRead ? 2 : 1);
    }

    private sealed class CapturedModelResolver(bool nested = false) : IRegistryModelResolver
    {
        internal int Calls { get; private set; }
        internal Uri? Requested { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            Calls++;
            Requested = documentUri;
            return RegistryJson.Parse(nested && documentUri.AbsolutePath == "/first"
                ? """{"$include":"./complete"}""" : ModelSource);
        }
    }
}
