// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ApiUriAuthorityRegressionTests
{
    private const string OpenRpcFormat = "OpenRPC/1.4";
    private const string TargetSelector = "/apigroups/g/apis/a#operations/Target";
    private const string OpenApiOperationPath = "$/paths/~1items/get";
    private const string FragmentDocumentUri = "https://fragments.example/targets.json";
    private const string CredentialDocumentUri = "https://:sentinel-password@example.test/method.json";
    private const string SyntheticDenialMessage = "synthetic-policy-exception-sentinel";
    private const string ScopedSourceUri = "http://user@[fe80::1%251]/base/root.json?rev=old#stored";

    private static readonly Uri SourceUri = new("https://root.example/base/root.json");

    // Expected URI syntax and HTTP scheme constraints are independent of System.Uri.
    private static readonly (string Value, bool Valid)[] AuthorityCases =
    [
        // V1: bracketed IPv6 and compression.
        ("https://[2001:db8::1]/a", true),
        ("//[::1]/a", true),
        ("//[1:2:3:4:5:6:7::]/a", true),
        // V2: an embedded IPv4 address.
        ("https://[::ffff:192.0.2.128]/a", true),
        // V3: IPvFuture, including an uppercase V.
        ("https://[v1.a:~]/a", true),
        ("https://[VAf.a]/a", true),
        ("https://[Vf.authority:~]/oauth", true),
        // V4: userinfo and percent encoding in distinct components.
        ("https://u%73er@exa%6dple.test/p%2Fq?x=a%20b#f%2Fg", true),
        ("https://:test@example.test/a", true),
        ("custom://999.999.999.999/a", true),
        ("//192.168.001.001/a", true),
        ("//", true),
        ("//:443/a", true),
        ("custom://", true),
        ("http://example.test/a", true),
        ("https://@example.test/a", true),
        ("HTTPS://user%40example@example.test/a", true),
        ("https://user@[::1]:/a", true),
        // V5: empty, bounded, and arbitrarily long numeric ports.
        ("https://example.test:/a", true),
        ("//[::1]:/a", true),
        ("https://example.test:0/a", true),
        ("https://[::1]:65535/a", true),
        ("https://example.test:65536/a", true),
        ("https://[::1]:999999999999999999999999999999/a", true),
        ("https://[::1]:" + new string('9', 1024) + "/a", true),
        // V6: empty, query-only, and fragment-only references.
        ("", true),
        ("?", true),
        ("#", true),
        ("?q=/a?b#f?x/y", true),
        // V7: authority parsing must stop before the path, query, and fragment.
        ("//[::1]?p=a:b/next?x#f/?", true),
        ("https://example.test/p:a?next=//bad:port#frag/?x", true),
        // I1: nonnumeric and multiply delimited ports.
        ("//[::1]:port/a", false),
        ("//example.test:port/a", false),
        ("//example.test:80:90/a", false),
        // I2: malformed brackets and suffixes.
        ("//[::1", false),
        ("//[::1]]/a", false),
        ("//[::1]suffix/a", false),
        ("//[]/a", false),
        // I3: invalid IPv6 compression and embedded IPv4.
        ("//[2001:db8:::1]/a", false),
        ("//[1::2::3]/a", false),
        ("//[1:2:3:4:5:6:7:8::]/a", false),
        ("//[::ffff:192.0.2.999]/a", false),
        ("//[::ffff:192.0.2.01]/a", false),
        // I4: malformed IPvFuture.
        ("//[v.name]/a", false),
        ("//[vG.name]/a", false),
        ("//[v1.]/a", false),
        ("//[v1.%41]/a", false),
        // I5: raw and encoded IPv6 zone identifiers are not RFC 3986 IP literals.
        ("//[fe80::1%25eth0]/a", false),
        ("//[fe80::1%eth0]/a", false),
        ("//[fe80::1%253]/a", false),
        ("//[fe80::1%3]/a", false),
        // I6: malformed percent escapes and fragment boundaries.
        ("//exa%GGmple.test/a", false),
        ("/a#part%2", false),
        ("/a#one#two", false),
        // I7: explicit HTTP(S) references require an authority with a host.
        ("http://", false),
        ("HTTP://?q", false),
        ("http://#fragment", false),
        ("https:///a", false),
        ("https://:443/a", false),
        ("http://user@/a", false),
        ("https://user@:443/a", false),
        ("https://user@?q", false),
        ("http:/a", false),
        ("https:relative", false),
    ];

    private static readonly (string Format, string Version, bool OpenRpc)[] FragmentFormats =
    [
        (OpenRpcFormat, "1.4.0", true),
        ("Swagger/2.0", "2.0", false),
        ("OpenAPI/3.0", "3.0.4", false),
        ("OpenAPI/3.1", "3.1.1", false),
    ];

    [Test]
    public async Task OpenRpcRootServersClassifyUriReferences()
    {
        await AssertOpenRpcServerScopeAsync("root");
    }

    [Test]
    public async Task OpenRpcMethodServersClassifyUriReferences()
    {
        await AssertOpenRpcServerScopeAsync("method");
    }

    [Test]
    public async Task OpenRpcLinkServersClassifyUriReferences()
    {
        await AssertOpenRpcServerScopeAsync("link");
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4")]
    [Arguments("OpenAPI/3.1", "3.1.1")]
    public async Task OpenApiServersClassifyUriReferencesAtEveryScope(string format, string version)
    {
        foreach (var scope in new[] { "root", "path", "operation" })
        {
            foreach (var (value, valid) in AuthorityCases)
            {
                var document = HttpDocument(version);
                var pathItem = document["paths"]!["/items"]!.AsObject();
                var operation = pathItem["get"]!.AsObject();
                var servers = new JsonArray(new JsonObject { ["url"] = value });
                var expectedPath = scope switch
                {
                    "root" => "$/servers/0/url",
                    "path" => "$/paths/~1items/servers/0/url",
                    _ => "$/paths/~1items/get/servers/0/url",
                };
                if (scope == "root") { document["servers"] = servers; }
                else if (scope == "path") { pathItem["servers"] = servers; }
                else { operation["servers"] = servers; }

                var calls = new List<string>();
                var result = await ResolveWithoutDependenciesAsync(format, document, calls, SourceUri);
                if (valid)
                {
                    await AssertHttpSelectedAsync(result, OpenApiOperationPath, "inline-http");
                    await Assert.That(result.DocumentUri).IsNull();
                    if (scope == "operation")
                    {
                        await Assert.That(result.Operation.GetProperty("servers")[0].GetProperty("url").GetString())
                            .IsEqualTo(value);
                    }
                }
                else
                {
                    await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.server_url",
                        expectedPath);
                }
                await Assert.That(calls.Count).IsEqualTo(0);
            }
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4")]
    [Arguments("OpenAPI/3.1", "3.1.1")]
    public async Task OpenApiExternalDocsClassifiesUriReferences(string format, string version)
    {
        foreach (var (value, valid) in AuthorityCases)
        {
            var document = HttpDocument(version);
            document["paths"]!["/items"]!["get"]!["externalDocs"] = new JsonObject { ["url"] = value };
            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(format, document, calls, SourceUri);
            if (valid)
            {
                await AssertHttpSelectedAsync(result, OpenApiOperationPath, "inline-http");
                await Assert.That(result.DocumentUri).IsNull();
                await Assert.That(result.Operation.GetProperty("externalDocs").GetProperty("url").GetString())
                    .IsEqualTo(value);
            }
            else
            {
                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.external_docs_uri",
                    "$/paths/~1items/get/externalDocs/url");
            }
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4")]
    [Arguments("OpenAPI/3.1", "3.1.1")]
    public async Task OpenApiTermsOfServiceClassifiesUriReferences(string format, string version)
    {
        foreach (var (value, valid) in AuthorityCases)
        {
            var document = HttpDocument(version);
            document["info"]!["termsOfService"] = value;
            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(format, document, calls, SourceUri);
            if (valid)
            {
                await AssertHttpSelectedAsync(result, OpenApiOperationPath, "inline-http");
                await Assert.That(result.DocumentUri).IsNull();
            }
            else
            {
                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.info",
                    "$/info/termsOfService");
            }
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("https://[Vf.authority:~]/oauth")]
    [Arguments("https://example.test:999999999999999999999999999999/dialect")]
    [Arguments("https://example.test:65536/dialect")]
    [Arguments("custom://")]
    [Arguments("urn:example:dialect")]
    public async Task OpenApi31JsonSchemaDialectAcceptsAbsoluteUrisWithoutAcquisition(string dialect)
    {
        var document = HttpDocument("3.1.1");
        document["jsonSchemaDialect"] = dialect;
        var calls = new List<string>();
        var result = await ResolveWithoutDependenciesAsync("OpenAPI/3.1", document, calls, SourceUri);

        await AssertHttpSelectedAsync(result, OpenApiOperationPath, "inline-http");
        await Assert.That(result.DocumentUri).IsNull();
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://[::1]:port/dialect")]
    [Arguments("https://[fe80::1%253]/dialect")]
    [Arguments("http://")]
    [Arguments("hTTps:///dialect")]
    [Arguments("http://user@:443/dialect")]
    [Arguments("https:/dialect")]
    [Arguments("http:dialect")]
    [Arguments("/dialect")]
    [Arguments("//[::1]/dialect")]
    [Arguments("?dialect=1")]
    [Arguments("")]
    public async Task OpenApi31JsonSchemaDialectRejectsMalformedOrRelativeUrisBeforeSelection(string dialect)
    {
        var document = HttpDocument("3.1.1");
        document["jsonSchemaDialect"] = dialect;
        var calls = new List<string>();
        var result = await ResolveWithoutDependenciesAsync("OpenAPI/3.1", document, calls, SourceUri);

        await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.schema_dialect",
            "$/jsonSchemaDialect");
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4")]
    [Arguments("OpenAPI/3.1", "3.1.1")]
    public async Task ContentTypeResolverUsesSameAuthoritySyntaxWithoutAcquisition(string format, string version)
    {
        foreach (var (value, valid) in new[]
        {
            ("https://[Vf.authority:~]/oauth", true),
            ("custom://", true),
            ("//[::1]:port/a", false),
            ("http://", false),
        })
        {
            var document = HttpDocument(version);
            document["paths"]!["/items"]!["get"]!["servers"] =
                new JsonArray(new JsonObject { ["url"] = value });
            var calls = new List<string>();
            var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync(
                format, "application/json", JsonBytes(document), TargetReference(), SourceUri,
                (uri, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    calls.Add(uri);
                    return ValueTask.FromResult<ApiOperationDependencyDocument?>(null);
                });
            if (valid)
            {
                await AssertHttpSelectedAsync(result, OpenApiOperationPath, "inline-http");
                await Assert.That(result.DocumentUri).IsNull();
                await Assert.That(result.Operation.GetProperty("servers")[0].GetProperty("url").GetString())
                    .IsEqualTo(value);
            }
            else
            {
                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.server_url",
                    "$/paths/~1items/get/servers/0/url");
            }
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4")]
    [Arguments("OpenAPI/3.1", "3.1.1")]
    public async Task OpenApiServerTemplateDefaultsApplyHttpAuthorityRules(string format, string version)
    {
        foreach (var (template, host, valid) in new[]
        {
            ("https://{host}/", "", false),
            ("https://{host}/", "example.test", true),
            ("https://{host}/", "[::1]", true),
            ("HTTP://user@{host}:80/", "", false),
            ("custom://{host}/", "", true),
            ("//{host}/", "", true),
        })
        {
            var document = HttpDocument(version);
            document["paths"]!["/items"]!["get"]!["servers"] = new JsonArray(new JsonObject
            {
                ["url"] = template,
                ["variables"] = new JsonObject { ["host"] = new JsonObject { ["default"] = host } },
            });
            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(format, document, calls, SourceUri);

            if (valid)
            {
                await AssertHttpSelectedAsync(result, OpenApiOperationPath, "inline-http");
                var server = result.Operation.GetProperty("servers")[0];
                await Assert.That(server.GetProperty("url").GetString()).IsEqualTo(template);
                await Assert.That(server.GetProperty("variables").GetProperty("host").GetProperty("default").GetString())
                    .IsEqualTo(host);
            }
            else
            {
                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.server_url",
                    "$/paths/~1items/get/servers/0/url");
            }
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4")]
    [Arguments("OpenAPI/3.1", "3.1.1")]
    public async Task OpenApiSecurityFieldsRejectInvalidHttpAuthorities(string format, string version)
    {
        foreach (var uri in new[] { "HTTP://user@/auth", "https://:443/auth", "http:token" })
        {
            foreach (var field in new[] { "$ref", "openIdConnectUrl", "authorizationUrl", "tokenUrl", "refreshUrl" })
            {
                var scheme = field switch
                {
                    "$ref" => new JsonObject { ["$ref"] = uri },
                    "openIdConnectUrl" => new JsonObject { ["type"] = "openIdConnect", [field] = uri },
                    _ => JsonNode.Parse(
                        """{"type":"oauth2","flows":{"authorizationCode":{"authorizationUrl":"auth","tokenUrl":"token","scopes":{}}}}""")!
                        .AsObject(),
                };
                if (field is not ("$ref" or "openIdConnectUrl"))
                {
                    scheme["flows"]!["authorizationCode"]![field] = uri;
                }
                var document = HttpDocument(version);
                document["components"] = new JsonObject
                {
                    ["securitySchemes"] = new JsonObject { ["Auth"] = scheme },
                };
                var calls = new List<string>();
                var result = await ResolveWithoutDependenciesAsync(format, document, calls, SourceUri);
                var pointer = "$/components/securitySchemes/Auth/" +
                    (field is "$ref" or "openIdConnectUrl" ? "" : "flows/authorizationCode/") + field;

                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.security_uri", pointer);
                await Assert.That(calls.Count).IsEqualTo(0);
            }
        }
    }

    [Test]
    public async Task FragmentOnlyMethodReferenceUsesSourceBaseWithoutAcquisition()
    {
        var document = OpenRpcReferenceDocument("#/x-defs/chosen");
        document["x-defs"] = new JsonObject { ["chosen"] = OpenRpcMethod("fragment-local") };
        var calls = new List<string>();
        var result = await ResolveWithoutDependenciesAsync(OpenRpcFormat, document, calls, SourceUri);

        await AssertOpenRpcSelectedAsync(result, "$/x-defs/chosen", "fragment-local");
        await Assert.That(result.DocumentUri).IsNull();
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://[fe80::1%251]/base/root.json?rev=old")]
    [Arguments("http://user@[fe80::1%251]/base/root.json?rev=old#stored")]
    [Arguments("http://@[fe80::1%251]/base/root.json?rev=old#stored")]
    public async Task ScopedLocalReferencesDoNotAcquireTheSourceDocument(string source)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var target = openRpc ? "x-target" : "target";
            foreach (var prefix in new[] { "", "?rev=old" })
            {
                foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
                {
                    var document = ReferenceDocument(version, openRpc, prefix + "#/" + target);
                    document[target] = openRpc ? OpenRpcMethod("local") : HttpPathItem("local");
                    var calls = new List<string>();
                    var result = contentAware
                        ? await ApiOperationDocumentResolver.ResolveWithContentTypesAsync(format, "application/json",
                            JsonBytes(document), TargetReference(), new Uri(source), (uri, token) =>
                            {
                                token.ThrowIfCancellationRequested();
                                calls.Add(uri);
                                return ValueTask.FromResult<ApiOperationDependencyDocument?>(null);
                            })
                        : await ResolveWithoutDependenciesAsync(format, document, calls, new Uri(source));

                    if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/x-target", "local"); }
                    else { await AssertHttpSelectedAsync(result, "$/target/get", "local"); }
                    await Assert.That(result.DocumentUri).IsNull();
                    await Assert.That(calls.Count).IsEqualTo(0);
                }
            }
        }
    }

    [Test]
    [Arguments(ScopedSourceUri, "child.json#/redirect", "http://user@[fe80::1%251]/base/child.json")]
    [Arguments(ScopedSourceUri, "/other.json#/redirect", "http://user@[fe80::1%251]/other.json")]
    [Arguments(ScopedSourceUri, "?rev=new#/redirect", "http://user@[fe80::1%251]/base/root.json?rev=new")]
    [Arguments("http://user@[fe80::1%251]/base/root.json#stored", "?rev=new#/redirect",
        "http://user@[fe80::1%251]/base/root.json?rev=new")]
    [Arguments("http://@[fe80::1%251]/base/root.json?rev=old#stored", "?rev=new#/redirect",
        "http://@[fe80::1%251]/base/root.json?rev=new")]
    public async Task ScopedRelativeDependenciesRetainAuthorityAcrossReferences(
        string source, string reference, string expectedUri)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var document = ReferenceDocument(version, openRpc, reference);
                var dependency = new JsonObject
                {
                    ["redirect"] = new JsonObject { ["$ref"] = "#/target" },
                    ["target"] = openRpc ? OpenRpcMethod("dependency") : HttpPathItem("dependency"),
                };
                var calls = new List<string>();
                var result = await ResolveScopedDependencyAsync(format, document, dependency,
                    new Uri(source), expectedUri, contentAware, calls);

                if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/target", "dependency"); }
                else { await AssertHttpSelectedAsync(result, "$/target/get", "dependency"); }
                await Assert.That(result.DocumentUri!.IdnHost).IsEqualTo("fe80::1%251");
                await Assert.That(calls.Count).IsEqualTo(1);
                await Assert.That(calls[0]).IsEqualTo(expectedUri);
            }
        }
    }

    [Test]
    [Arguments(ScopedSourceUri, "http://user@[fe80::1]/base/root.json?rev=old")]
    [Arguments("http://[fe80::1%251]/base/root.json?rev=old#stored", "http://[fe80::1]/base/root.json?rev=old")]
    [Arguments("http://@[fe80::1%251]/base/root.json?rev=old#stored", "http://@[fe80::1]/base/root.json?rev=old")]
    public async Task UnscopedDocumentDoesNotAliasScopedSource(string source, string unscoped)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var target = openRpc ? "x-target" : "target";
                var document = ReferenceDocument(version, openRpc, unscoped + "#/" + target);
                document[target] = openRpc ? OpenRpcMethod("source") : HttpPathItem("source");
                var dependency = new JsonObject
                {
                    [target] = openRpc ? OpenRpcMethod("unscoped") : HttpPathItem("unscoped"),
                };
                var calls = new List<string>();
                var result = await ResolveScopedDependencyAsync(format, document, dependency,
                    new Uri(source), unscoped, contentAware, calls);

                if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/x-target", "unscoped"); }
                else { await AssertHttpSelectedAsync(result, "$/target/get", "unscoped"); }
                await Assert.That(result.DocumentUri!.IdnHost).IsEqualTo("fe80::1");
                await Assert.That(calls.Count).IsEqualTo(1);
                await Assert.That(calls[0]).IsEqualTo(unscoped);
            }
        }
    }

    [Test]
    public async Task UnscopedDocumentWithoutResolverDoesNotSelectTheScopedSource()
    {
        const string unscoped = "http://user@[fe80::1]/base/root.json?rev=old";
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var target = openRpc ? "x-target" : "target";
            var document = ReferenceDocument(version, openRpc, unscoped + "#/" + target);
            document[target] = openRpc ? OpenRpcMethod("source") : HttpPathItem("source");
            var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/json",
                JsonBytes(document), TargetReference(), new Uri(ScopedSourceUri));

            await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved",
                openRpc ? "$/methods/0/$ref" : "$/paths/~1items/$ref");
        }
    }

    [Test]
    public async Task ScopedQueryAndFragmentCycleDoesNotAcquireTheSource()
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var cycle = openRpc ? "x-cycle" : "cycle";
            var document = ReferenceDocument(version, openRpc, "?rev=old#/" + cycle);
            document[cycle] = new JsonObject { ["$ref"] = "#/" + cycle };
            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(format, document, calls, new Uri(ScopedSourceUri));

            await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate,
                "dependency.cycle", "$/" + cycle + "/$ref");
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task EmptyReferenceWithinScopedDependencyDetectsCycleWithoutReacquisition()
    {
        const string dependencyUri = "http://user@[fe80::1%251]/base/child.json";
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var document = ReferenceDocument(version, openRpc, "child.json");
                var dependency = new JsonObject { ["$ref"] = "" };
                var calls = new List<string>();
                var result = await ResolveScopedDependencyAsync(format, document, dependency,
                    new Uri(ScopedSourceUri), dependencyUri, contentAware, calls);

                await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate,
                    "dependency.cycle", "$/$ref");
                await Assert.That(calls.Count).IsEqualTo(1);
                await Assert.That(calls[0]).IsEqualTo(dependencyUri);
            }
        }
    }

    [Test]
    public async Task ScopedRelativeReferencesReuseTheSameAcquiredDocument()
    {
        const string dependencyUri = "http://user@[fe80::1%251]/base/child.json";
        var document = HttpDocument("3.1.1");
        document["paths"]!["/items"] = new JsonObject { ["$ref"] = "child.json#/first" };
        document["paths"]!["/next"] = new JsonObject { ["$ref"] = "./child.json#/second" };
        var first = HttpPathItem("other");
        first["get"]!["operationId"] = "Other";
        var dependency = new JsonObject
        {
            ["first"] = first,
            ["second"] = HttpPathItem("selected"),
        };
        var calls = new List<string>();
        var result = await ResolveScopedDependencyAsync("OpenAPI/3.1", document, dependency,
            new Uri(ScopedSourceUri), dependencyUri, false, calls);

        await AssertHttpSelectedAsync(result, "$/second/get", "selected");
        await Assert.That(result.DocumentUri!.IdnHost).IsEqualTo("fe80::1%251");
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(dependencyUri);
    }

    [Test]
    public async Task FragmentOnlyReferenceBeyondLegacyPlatformLimitDoesNotInvokeResolver()
    {
        var target = new string('a', 65_520);
        var document = OpenRpcReferenceDocument("#/x-targets/" + target);
        document["x-targets"] = new JsonObject { [target] = OpenRpcMethod("long-fragment") };
        var calls = new List<string>();
        var result = await ResolveWithoutDependenciesAsync(OpenRpcFormat, document, calls, SourceUri);

        await AssertOpenRpcSelectedAsync(result, "$/x-targets/" + target, "long-fragment");
        await Assert.That(result.DocumentUri).IsNull();
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task NetworkPathIpv6UsesContainingDocumentBase()
    {
        const string firstUri = "http://source.example/nested/method.json";
        const string secondUri = "http://[2001:db8::1]:8080/dep.json?rev=1";
        var document = OpenRpcReferenceDocument(firstUri);
        var first = new JsonObject { ["$ref"] = "//[2001:db8::1]:8080/dep.json?rev=1#/target" };
        var second = new JsonObject { ["target"] = OpenRpcMethod("from-ipv6") };
        var calls = new List<string>();

        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                var bytes = uri switch
                {
                    firstUri => JsonBytes(first),
                    secondUri => JsonBytes(second),
                    _ => throw new InvalidOperationException("Unexpected in-memory dependency URI."),
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(bytes);
            });

        await AssertOpenRpcSelectedAsync(result, "$/target", "from-ipv6");
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(secondUri);
        await Assert.That(calls.Count).IsEqualTo(2);
        await Assert.That(calls[0]).IsEqualTo(firstUri);
        await Assert.That(calls[1]).IsEqualTo(secondUri);
    }

    [Test]
    [Arguments("https://127.1/dep.json")]
    [Arguments("https://2130706433/dep.json")]
    [Arguments("https://0x7f000001/dep.json")]
    [Arguments("https://0177.0.0.1/dep.json")]
    [Arguments("https://user@127.1:8080/dep.json")]
    [Arguments("//127.1/dep.json")]
    [Arguments("//0x7f000001/dep.json")]
    public async Task NumericRegisteredNameDependenciesNeverResolveAsDifferentIpv4Hosts(string reference)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var document = ReferenceDocument(version, openRpc, reference + "#/target");
                var calls = new List<string>();
                var bytes = JsonBytes(new JsonObject
                {
                    ["target"] = openRpc ? OpenRpcMethod("unexpected") : HttpPathItem("unexpected"),
                });
                ApiOperationResolutionResult result;
                if (contentAware)
                {
                    result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync(format,
                        "application/json", JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
                        {
                            token.ThrowIfCancellationRequested();
                            calls.Add(uri);
                            return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(bytes, "application/json"));
                        });
                }
                else
                {
                    result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/json",
                        JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
                        {
                            token.ThrowIfCancellationRequested();
                            calls.Add(uri);
                            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(bytes);
                        });
                }

                await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved",
                    openRpc ? "$/methods/0/$ref" : "$/paths/~1items/$ref");
                await Assert.That(calls.Count).IsEqualTo(0);
            }
        }
    }

    [Test]
    [Arguments("https://127.0.0.1/dep.json", "https://127.0.0.1/dep.json")]
    [Arguments("//127.0.0.1/dep.json", "https://127.0.0.1/dep.json")]
    [Arguments("https://127.1.example/dep.json", "https://127.1.example/dep.json")]
    public async Task CanonicalIpv4AndOrdinaryRegisteredNameDependenciesRemainAvailable(
        string reference, string expectedUri)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var document = ReferenceDocument(version, openRpc, reference + "#/target");
            var dependency = new JsonObject
            {
                ["target"] = openRpc ? OpenRpcMethod("canonical") : HttpPathItem("canonical"),
            };
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var calls = new List<string>();
                var result = await ResolveScopedDependencyAsync(format, document, dependency, SourceUri, expectedUri,
                    contentAware, calls);
                if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/target", "canonical"); }
                else { await AssertHttpSelectedAsync(result, "$/target/get", "canonical"); }
                await Assert.That(calls.Count).IsEqualTo(1);
                await Assert.That(calls[0]).IsEqualTo(expectedUri);
            }
        }
    }

    [Test]
    public async Task RelativeDependencyRetainsAnExplicitCanonicalIpv4Base()
    {
        const string expectedUri = "https://127.0.0.1/base/dep.json";
        var document = OpenRpcReferenceDocument("dep.json#/target");
        var dependency = new JsonObject { ["target"] = OpenRpcMethod("relative") };
        var calls = new List<string>();
        var result = await ResolveScopedDependencyAsync(OpenRpcFormat, document, dependency,
            new Uri("https://127.0.0.1/base/root.json"), expectedUri, false, calls);

        await AssertOpenRpcSelectedAsync(result, "$/target", "relative");
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(expectedUri);
    }

    [Test]
    [Arguments("child.json#/target")]
    [Arguments("/dep.json#/target")]
    [Arguments("?rev=next#/target")]
    public async Task RelativeDependenciesDoNotReinterpretAnAuthoredNumericOrigin(string reference)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var document = ReferenceDocument(version, openRpc, reference);
            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(format, document, calls,
                new Uri("https://127.1/base/root.json#stored"));

            await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved",
                openRpc ? "$/methods/0/$ref" : "$/paths/~1items/$ref");
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("https://other.example/dep.json#/target")]
    [Arguments("//other.example/dep.json#/target")]
    public async Task ExplicitDependencyAuthoritiesOverrideAnAuthoredNumericOrigin(string reference)
    {
        const string expectedUri = "https://other.example/dep.json";
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var document = ReferenceDocument(version, openRpc, reference);
            var dependency = new JsonObject
            {
                ["target"] = openRpc ? OpenRpcMethod("override") : HttpPathItem("override"),
            };
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var calls = new List<string>();
                var result = await ResolveScopedDependencyAsync(format, document, dependency,
                    new Uri("https://127.1/base/root.json#stored"), expectedUri, contentAware, calls);
                if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/target", "override"); }
                else { await AssertHttpSelectedAsync(result, "$/target/get", "override"); }
                await Assert.That(calls.SequenceEqual([expectedUri])).IsTrue();
            }
        }
    }

    [Test]
    public async Task CanonicalIpv4DependencyDoesNotAliasAnAuthoredNumericOrigin()
    {
        const string expectedUri = "https://127.0.0.1/base/root.json";
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var target = openRpc ? "x-target" : "target";
            var document = ReferenceDocument(version, openRpc, expectedUri + "#/" + target);
            document[target] = openRpc ? OpenRpcMethod("root") : HttpPathItem("root");
            var dependency = new JsonObject
            {
                [target] = openRpc ? OpenRpcMethod("ipv4") : HttpPathItem("ipv4"),
            };
            foreach (var contentAware in openRpc ? new[] { false } : new[] { false, true })
            {
                var calls = new List<string>();
                var result = await ResolveScopedDependencyAsync(format, document, dependency,
                    new Uri("https://127.1/base/root.json#stored"), expectedUri, contentAware, calls);
                if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/x-target", "ipv4"); }
                else { await AssertHttpSelectedAsync(result, "$/target/get", "ipv4"); }
                await Assert.That(calls.SequenceEqual([expectedUri])).IsTrue();
            }
        }
    }

    [Test]
    [Arguments("#/target")]
    [Arguments("https://127.1/base/root.json#/target")]
    public async Task CapturedNumericOriginCanBeReferencedWithoutReacquisition(string reference)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            var target = openRpc ? "x-target" : "target";
            var authoredReference = openRpc
                ? reference.Replace("#/target", "#/x-target", StringComparison.Ordinal)
                : reference;
            var document = ReferenceDocument(version, openRpc, authoredReference);
            document[target] = openRpc ? OpenRpcMethod("local") : HttpPathItem("local");
            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(format, document, calls,
                new Uri("https://127.1/base/root.json#stored"));

            if (openRpc) { await AssertOpenRpcSelectedAsync(result, "$/x-target", "local"); }
            else { await AssertHttpSelectedAsync(result, "$/target/get", "local"); }
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvalidNetworkPathPortIsRejectedBeforeAcquisition(bool withBase)
    {
        var document = OpenRpcReferenceDocument("//[2001:db8::1]:port/dep.json#/target");
        var calls = new List<string>();
        var result = await ResolveWithoutDependenciesAsync(OpenRpcFormat, document, calls,
            withBase ? SourceUri : null);

        await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "dependency.uri", "$/methods/0/$ref");
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://")]
    [Arguments("hTTps:///dep.json")]
    [Arguments("http://:80/dep.json")]
    [Arguments("https://user@/dep.json")]
    [Arguments("http:/dep.json")]
    [Arguments("https:dep.json")]
    public async Task ExplicitHttpDependenciesRejectInvalidAuthoritiesBeforeAcquisition(string documentReference)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var source in new Uri?[] { null, SourceUri })
            {
                var document = ReferenceDocument(version, openRpc, documentReference + "#/target");
                var calls = new List<string>();
                var result = await ResolveWithoutDependenciesAsync(format, document, calls, source);

                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "dependency.uri",
                    openRpc ? "$/methods/0/$ref" : "$/paths/~1items/$ref");
                await Assert.That(calls.Count).IsEqualTo(0);
            }
        }
    }

    [Test]
    [Arguments("//")]
    [Arguments("///dep.json")]
    [Arguments("//:443/dep.json")]
    [Arguments("//user@/dep.json")]
    [Arguments("//?revision=1")]
    public async Task NetworkPathDependenciesCheckHttpAuthorityOnlyAfterBaseIsKnown(string documentReference)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var source in new Uri?[] { null, SourceUri, new Uri("http://root.example/base/root.json") })
            {
                var document = ReferenceDocument(version, openRpc, documentReference + "#/target");
                var calls = new List<string>();
                var result = await ResolveWithoutDependenciesAsync(format, document, calls, source);

                await AssertFailureAsync(result,
                    source is null ? ApiOperationResolutionStatus.Indeterminate : ApiOperationResolutionStatus.Invalid,
                    source is null ? "dependency.base_uri" : "dependency.uri",
                    openRpc ? "$/methods/0/$ref" : "$/paths/~1items/$ref");
                await Assert.That(calls.Count).IsEqualTo(0);
            }
        }
    }

    [Test]
    [Arguments("http://root.example/base/root.json", "http://user@example.test:8080/dep.json")]
    [Arguments("https://root.example/base/root.json", "https://user@example.test:8080/dep.json")]
    public async Task ValidNetworkPathWithUserInfoInheritsHttpScheme(string source, string expectedUri)
    {
        var document = OpenRpcReferenceDocument("//user@example.test:8080/dep.json#/target");
        var dependency = new JsonObject { ["target"] = OpenRpcMethod("network-path") };
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), new Uri(source), (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                if (uri != expectedUri) { throw new InvalidOperationException("Unexpected in-memory dependency URI."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(JsonBytes(dependency));
            });

        await AssertOpenRpcSelectedAsync(result, "$/target", "network-path");
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(expectedUri);
    }

    [Test]
    [Arguments("http://nested.example/method.json")]
    [Arguments("https://nested.example/method.json")]
    public async Task EmptyHostNetworkPathUsesContainingDocumentScheme(string firstUri)
    {
        var document = OpenRpcReferenceDocument(firstUri);
        var dependency = new JsonObject { ["$ref"] = "//:443/dep.json#/target" };
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), new Uri("custom://root.example/base/root.json"), (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                if (uri != firstUri) { throw new InvalidOperationException("Unexpected in-memory dependency URI."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(JsonBytes(dependency));
            });

        await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "dependency.uri", "$/$ref");
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(firstUri);
    }

    [Test]
    public async Task MaximumRepresentableAbsolutePortUsesOnlyInMemoryAcquisition()
    {
        const string expectedUri = "http://example.test:65535/dep.json";
        var document = OpenRpcReferenceDocument(expectedUri + "#/target");
        var dependency = new JsonObject { ["target"] = OpenRpcMethod("port-65535") };
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                if (uri != expectedUri) { throw new InvalidOperationException("Unexpected in-memory dependency URI."); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(JsonBytes(dependency));
            });

        await AssertOpenRpcSelectedAsync(result, "$/target", "port-65535");
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(expectedUri);
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(expectedUri);
    }

    [Test]
    public async Task UnrepresentableAbsolutePortIsIndeterminateWithoutAcquisition()
    {
        var document = OpenRpcReferenceDocument("http://example.test:65536/dep.json#/target");
        var calls = new List<string>();
        var result = await ResolveWithoutDependenciesAsync(OpenRpcFormat, document, calls, SourceUri);

        await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved",
            "$/methods/0/$ref");
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EmptyUsernameCredentialDependencyPreservesFragmentFreeUri()
    {
        // This is synthetic userinfo, not an actual credential.
        var document = OpenRpcReferenceDocument(CredentialDocumentUri + "#/target");
        var dependency = new JsonObject { ["target"] = OpenRpcMethod("credential-reference") };
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                if (uri != CredentialDocumentUri)
                {
                    throw new InvalidOperationException("Unexpected in-memory dependency URI.");
                }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(JsonBytes(dependency));
            });

        await AssertOpenRpcSelectedAsync(result, "$/target", "credential-reference");
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(CredentialDocumentUri);
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(CredentialDocumentUri);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CredentialDependencyMissingAndDeniedDiagnosticsDoNotEchoSecrets(bool denied)
    {
        var document = OpenRpcReferenceDocument(CredentialDocumentUri + "#/target");
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                if (denied) { throw new UnauthorizedAccessException(SyntheticDenialMessage); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await AssertFailureAsync(result,
            denied ? ApiOperationResolutionStatus.Denied : ApiOperationResolutionStatus.Indeterminate,
            denied ? "dependency.denied" : "dependency.unresolved", "$/methods/0/$ref");
        var detail = result.Diagnostic!.Detail;
        await Assert.That(detail.Contains("sentinel-password", StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(detail.Contains(":sentinel-password@", StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(detail.Contains(CredentialDocumentUri, StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(detail.Contains(SyntheticDenialMessage, StringComparison.Ordinal)).IsFalse();
        await Assert.That(calls.Count).IsEqualTo(1);
        await Assert.That(calls[0]).IsEqualTo(CredentialDocumentUri);
    }

    [Test]
    public async Task CredentialDependencyWithoutResolverDoesNotEchoUserInfo()
    {
        var document = OpenRpcReferenceDocument(CredentialDocumentUri + "#/target");
        var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
            JsonBytes(document), TargetReference(), SourceUri);

        await AssertFailureAsync(result, ApiOperationResolutionStatus.Indeterminate, "dependency.unresolved",
            "$/methods/0/$ref");
        var diagnostic = result.Diagnostic ?? throw new InvalidOperationException("Expected a diagnostic.");
        await Assert.That(diagnostic.Detail.Contains("sentinel-password", StringComparison.OrdinalIgnoreCase))
            .IsFalse();
        await Assert.That(diagnostic.Detail.Contains(CredentialDocumentUri, StringComparison.OrdinalIgnoreCase))
            .IsFalse();
    }

    [Test]
    [Arguments("https://[2001:db8::1]/namespace")]
    [Arguments("//[::1]/namespace")]
    [Arguments("https://[::ffff:192.0.2.128]/namespace")]
    [Arguments("https://[v1.a:~]/namespace")]
    [Arguments("https://[Vf.authority:~]/namespace")]
    [Arguments("https://example.test:/namespace")]
    [Arguments("custom://")]
    [Arguments("//")]
    [Arguments("//:443/namespace")]
    [Arguments("../namespace#Part%20Two")]
    [Arguments("?query#fragment")]
    [Arguments("#fragment")]
    [Arguments("#")]
    public async Task SmithyXmlNamespaceAcceptsGenericNetworkReferencesWithoutRetrieval(string uri)
    {
        var document = SmithyNamespaceDocument(uri);
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("Smithy/2.0", "application/json",
            JsonBytes(document), ApiOperationReference.Parse("/apigroups/g/apis/a#operations/example%23Get"),
            SourceUri, RecordNull(calls));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.DocumentPath).IsEqualTo("$/shapes/example#Get");
        await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo("https://root.example/base/root.json");
        await Assert.That(result.Operation.GetProperty("type").GetString()).IsEqualTo("operation");
        await Assert.That(result.Operation.GetProperty("input").GetProperty("target").GetString())
            .IsEqualTo("example#Input");
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("//[::1]:port/namespace")]
    [Arguments("//example.test:port/namespace")]
    [Arguments("//[2001:db8:::1]/namespace")]
    [Arguments("//[1::2::3]/namespace")]
    [Arguments("https://[fe80::1%3]/namespace")]
    [Arguments("https://[fe80::1%253]/namespace")]
    [Arguments("https://[fe80::1%25eth0]/namespace")]
    [Arguments("https://[fe80::1%eth0]/namespace")]
    [Arguments("http://")]
    [Arguments("https://:443/namespace")]
    [Arguments("HTTP:///namespace")]
    [Arguments("http:namespace")]
    [Arguments("https://user@?q")]
    public async Task SmithyXmlNamespaceRejectsInvalidHttpAuthoritiesAndMalformedReferences(string uri)
    {
        var document = SmithyNamespaceDocument(uri);
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("Smithy/2.0", "application/json",
            JsonBytes(document), ApiOperationReference.Parse("/apigroups/g/apis/a#operations/example%23Get"),
            SourceUri, RecordNull(calls));

        await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.xml_namespace",
            "$/shapes/example#Event/members/data/traits/smithy.api#xmlNamespace/uri");
        await Assert.That(calls.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("a#b")]
    [Arguments("a\\b")]
    [Arguments("a[b]")]
    [Arguments("caf\u00e9")]
    public async Task ReachedReferenceFragmentsRejectRawCharactersBeforeAcquisition(string rawSegment)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var external in new[] { false, true })
            {
                var reference = (external ? FragmentDocumentUri : "") + "#/targets/" + rawSegment;
                var document = ReferenceDocument(version, openRpc, reference);
                var calls = new List<string>();
                var result = await ResolveWithoutDependenciesAsync(format, document, calls, SourceUri);
                var openApi = format is "OpenAPI/3.0" or "OpenAPI/3.1";
                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid,
                    openApi ? "dependency.uri" : "dependency.pointer",
                    openRpc ? "$/methods/0/$ref" : "$/paths/~1items/$ref");
                await Assert.That(calls.Count).IsEqualTo(0);
            }
        }
    }

    [Test]
    [Arguments("a%23b", "a#b", "$/targets/a#b")]
    [Arguments("a%5Cb", "a\\b", "$/targets/a\\b")]
    [Arguments("a%5Bb%5D", "a[b]", "$/targets/a[b]")]
    [Arguments("caf%C3%A9", "caf\u00e9", "$/targets/caf\u00e9")]
    [Arguments("a%2523b", "a%23b", "$/targets/a%23b")]
    [Arguments("a%7E1b", "a/b", "$/targets/a~1b")]
    [Arguments("a%7E0b", "a~b", "$/targets/a~0b")]
    public async Task EncodedFragmentCharactersResolveExactlyOnceAcrossReferences(
        string encodedSegment, string targetKey, string targetPath)
    {
        foreach (var (format, version, openRpc) in FragmentFormats)
        {
            foreach (var external in new[] { false, true })
            {
                var targets = openRpc && !external ? "x-targets" : "targets";
                var reference = (external ? FragmentDocumentUri : "") + "#/" + targets + "/" + encodedSegment;
                var document = ReferenceDocument(version, openRpc, reference);
                byte[]? dependencyBytes = null;
                if (external)
                {
                    dependencyBytes = JsonBytes(new JsonObject { [targets] = FragmentTargets(openRpc, targetKey) });
                }
                else
                {
                    document[targets] = FragmentTargets(openRpc, targetKey);
                }

                var calls = new List<string>();
                var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/json",
                    JsonBytes(document), TargetReference(), SourceUri, (uri, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        calls.Add(uri);
                        if (!external || uri != FragmentDocumentUri)
                        {
                            throw new InvalidOperationException("Unexpected in-memory fragment dependency.");
                        }
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                            new ReadOnlyMemory<byte>(dependencyBytes!));
                    });

                if (openRpc)
                {
                    var expectedPath = external
                        ? targetPath
                        : targetPath.Replace("$/targets/", "$/x-targets/", StringComparison.Ordinal);
                    await AssertOpenRpcSelectedAsync(result, expectedPath, "selected-fragment");
                }
                else
                {
                    await AssertHttpSelectedAsync(result, targetPath + "/get", "selected-fragment");
                }
                if (external)
                {
                    await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(FragmentDocumentUri);
                    await Assert.That(calls.Count).IsEqualTo(1);
                    await Assert.That(calls[0]).IsEqualTo(FragmentDocumentUri);
                }
                else
                {
                    await Assert.That(result.DocumentUri).IsNull();
                    await Assert.That(calls.Count).IsEqualTo(0);
                }
            }
        }
    }

    [Test]
    [Arguments("a#b", "a%23b")]
    [Arguments("a\\b", "a%5Cb")]
    [Arguments("a[b]", "a%5Bb%5D")]
    [Arguments("caf\u00e9", "caf%C3%A9")]
    public async Task OpenRpcLinkReferencesRejectRawFragmentsAndResolveEncodedTargets(
        string rawSegment, string encodedSegment)
    {
        foreach (var external in new[] { false, true })
        {
            var prefix = external ? FragmentDocumentUri : "";
            var targetsName = external ? "targets" : "x-targets";
            var invalid = OpenRpcDocument();
            invalid["methods"]![0]!["links"] = new JsonArray(
                new JsonObject { ["$ref"] = prefix + "#/" + targetsName + "/" + rawSegment });
            var invalidCalls = new List<string>();
            var invalidResult = await ResolveWithoutDependenciesAsync(OpenRpcFormat, invalid, invalidCalls, SourceUri);

            await AssertFailureAsync(invalidResult, ApiOperationResolutionStatus.Invalid, "dependency.pointer",
                "$/methods/0/links/0/$ref");
            await Assert.That(invalidCalls.Count).IsEqualTo(0);

            var reference = prefix + "#/" + targetsName + "/" + encodedSegment;
            var valid = OpenRpcDocument();
            valid["methods"]![0]!["links"] = new JsonArray(new JsonObject { ["$ref"] = reference });
            var targets = new JsonObject
            {
                [rawSegment] = new JsonObject
                {
                    ["method"] = "Target",
                    ["server"] = new JsonObject { ["url"] = "https://[Vf.link:~]/rpc" },
                },
            };
            byte[]? dependency = null;
            if (external) { dependency = JsonBytes(new JsonObject { [targetsName] = targets }); }
            else { valid[targetsName] = targets; }
            var calls = new List<string>();
            var result = await ApiOperationDocumentResolver.ResolveAsync(OpenRpcFormat, "application/json",
                JsonBytes(valid), TargetReference(), SourceUri, (uri, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    calls.Add(uri);
                    if (!external || uri != FragmentDocumentUri)
                    {
                        throw new InvalidOperationException("Unexpected in-memory link dependency.");
                    }
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(new ReadOnlyMemory<byte>(dependency!));
                });

            await AssertOpenRpcSelectedAsync(result, "$/methods/0", "inline-rpc");
            await Assert.That(result.Operation.GetProperty("links")[0].GetProperty("$ref").GetString())
                .IsEqualTo(reference);
            await Assert.That(result.DocumentUri).IsNull();
            await Assert.That(calls.Count).IsEqualTo(external ? 1 : 0);
            if (external) { await Assert.That(calls[0]).IsEqualTo(FragmentDocumentUri); }
        }
    }

    private static async Task AssertOpenRpcServerScopeAsync(string scope)
    {
        foreach (var (value, valid) in AuthorityCases)
        {
            var document = OpenRpcDocument();
            var method = document["methods"]![0]!.AsObject();
            var server = new JsonObject { ["url"] = value };
            var expectedPath = scope switch
            {
                "root" => "$/servers/0/url",
                "method" => "$/methods/0/servers/0/url",
                _ => "$/methods/0/links/0/server/url",
            };
            if (scope == "root") { document["servers"] = new JsonArray(server); }
            else if (scope == "method") { method["servers"] = new JsonArray(server); }
            else
            {
                method["links"] = new JsonArray(new JsonObject { ["method"] = "Target", ["server"] = server });
            }

            var calls = new List<string>();
            var result = await ResolveWithoutDependenciesAsync(OpenRpcFormat, document, calls, SourceUri);
            if (valid)
            {
                await AssertOpenRpcSelectedAsync(result, "$/methods/0", "inline-rpc");
                await Assert.That(result.DocumentUri).IsNull();
                if (scope == "method")
                {
                    await Assert.That(result.Operation.GetProperty("servers")[0].GetProperty("url").GetString())
                        .IsEqualTo(value);
                }
                else if (scope == "link")
                {
                    await Assert.That(result.Operation.GetProperty("links")[0].GetProperty("method").GetString())
                        .IsEqualTo("Target");
                    await Assert.That(result.Operation.GetProperty("links")[0].GetProperty("server")
                        .GetProperty("url").GetString()).IsEqualTo(value);
                }
            }
            else
            {
                await AssertFailureAsync(result, ApiOperationResolutionStatus.Invalid, "document.server_url",
                    expectedPath);
            }
            await Assert.That(calls.Count).IsEqualTo(0);
        }
    }

    private static async Task AssertOpenRpcSelectedAsync(
        ApiOperationResolutionResult result, string path, string native)
    {
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.DocumentPath).IsEqualTo(path);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(result.Operation.GetProperty("name").GetString()).IsEqualTo("Target");
        await Assert.That(result.Operation.GetProperty("params").GetArrayLength()).IsEqualTo(0);
        await Assert.That(result.Operation.GetProperty("x-native").GetString()).IsEqualTo(native);
    }

    private static async Task AssertHttpSelectedAsync(
        ApiOperationResolutionResult result, string path, string native)
    {
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.DocumentPath).IsEqualTo(path);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("Target");
        await Assert.That(result.Operation.GetProperty("x-native").GetString()).IsEqualTo(native);
    }

    private static async Task AssertFailureAsync(ApiOperationResolutionResult result,
        ApiOperationResolutionStatus status, string code, string path)
    {
        await Assert.That(result.Status).IsEqualTo(status);
        var diagnostic = result.Diagnostic ?? throw new InvalidOperationException("Expected a diagnostic.");
        await Assert.That(diagnostic.Code).IsEqualTo(code);
        await Assert.That(diagnostic.Path).IsEqualTo(path);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(result.DocumentUri).IsNull();
    }

    private static ValueTask<ApiOperationResolutionResult> ResolveWithoutDependenciesAsync(
        string format, JsonObject document, List<string> calls, Uri? documentUri)
        => ApiOperationDocumentResolver.ResolveAsync(format, "application/json", JsonBytes(document),
            TargetReference(), documentUri, RecordNull(calls));

    private static async ValueTask<ApiOperationResolutionResult> ResolveScopedDependencyAsync(
        string format, JsonObject document, JsonObject dependency, Uri source, string expectedUri,
        bool contentAware, List<string> calls)
    {
        var bytes = JsonBytes(dependency);
        void CheckUri(string uri, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri);
            if (uri != expectedUri) { throw new InvalidOperationException("Unexpected in-memory dependency URI."); }
        }

        if (contentAware)
        {
            return await ApiOperationDocumentResolver.ResolveWithContentTypesAsync(format, "application/json",
                JsonBytes(document), TargetReference(), source, (uri, token) =>
                {
                    CheckUri(uri, token);
                    return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(bytes, "application/json"));
                });
        }

        return await ApiOperationDocumentResolver.ResolveAsync(format, "application/json",
            JsonBytes(document), TargetReference(), source, (uri, token) =>
            {
                CheckUri(uri, token);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(bytes);
            });
    }

    private static ApiOperationDocumentDependencyResolver RecordNull(List<string> calls)
        => (uri, token) =>
        {
            token.ThrowIfCancellationRequested();
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        };

    private static ApiOperationReference TargetReference() => ApiOperationReference.Parse(TargetSelector);

    private static byte[] JsonBytes(JsonNode document) => Encoding.UTF8.GetBytes(document.ToJsonString());

    private static JsonObject OpenRpcDocument() => new()
    {
        ["openrpc"] = "1.4.0",
        ["info"] = new JsonObject { ["title"] = "API", ["version"] = "1" },
        ["methods"] = new JsonArray(OpenRpcMethod("inline-rpc")),
    };

    private static JsonObject OpenRpcMethod(string native) => new()
    {
        ["name"] = "Target",
        ["params"] = new JsonArray(),
        ["x-native"] = native,
    };

    private static JsonObject OpenRpcReferenceDocument(string reference)
    {
        var document = OpenRpcDocument();
        document["methods"]![0] = new JsonObject { ["$ref"] = reference };
        return document;
    }

    private static JsonObject HttpDocument(string version) => new()
    {
        [version == "2.0" ? "swagger" : "openapi"] = version,
        ["info"] = new JsonObject { ["title"] = "API", ["version"] = "1" },
        ["paths"] = new JsonObject { ["/items"] = HttpPathItem("inline-http") },
    };

    private static JsonObject HttpPathItem(string native) => new()
    {
        ["get"] = new JsonObject { ["operationId"] = "Target", ["x-native"] = native },
    };

    private static JsonObject ReferenceDocument(string version, bool openRpc, string reference)
    {
        if (openRpc) { return OpenRpcReferenceDocument(reference); }
        var document = HttpDocument(version);
        document["paths"]!["/items"] = new JsonObject { ["$ref"] = reference };
        return document;
    }

    private static JsonObject FragmentTargets(bool openRpc, string selectedKey)
    {
        var targets = new JsonObject();
        foreach (var key in new[] { "a#b", "a%23b", "a\\b", "a[b]", "caf\u00e9", "a/b", "a~b" })
        {
            var native = key == selectedKey ? "selected-fragment" : "decoy-fragment";
            targets[key] = openRpc ? OpenRpcMethod(native) : HttpPathItem(native);
        }
        return targets;
    }

    private static JsonObject SmithyNamespaceDocument(string uri)
    {
        var document = JsonNode.Parse("""
            {"smithy":"2.0","shapes":{
              "example#Get":{"type":"operation","input":{"target":"example#Input"}},
              "example#Input":{"type":"structure","members":{
                "data":{"target":"example#Stream","traits":{"smithy.api#required":{}}}}},
              "example#Stream":{"type":"union","traits":{"smithy.api#streaming":{}},
                "members":{"event":{"target":"example#Event"}}},
              "example#Event":{"type":"structure","members":{
                "data":{"target":"example#Target","traits":{"smithy.api#xmlNamespace":{}}}}},
              "example#Target":{"type":"string"}}}
            """)!.AsObject();
        document["shapes"]!["example#Event"]!["members"]!["data"]!["traits"]!["smithy.api#xmlNamespace"] =
            new JsonObject { ["uri"] = uri, ["prefix"] = "ns" };
        return document;
    }
}
