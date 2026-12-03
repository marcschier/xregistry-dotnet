// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class OpenRpcClosedObjectTests
{
    [Test]
    [Arguments(false, DocumentValidationStatus.Valid, null)]
    [Arguments(true, DocumentValidationStatus.Indeterminate, "limit.reference_depth")]
    public async Task BuiltInOpenRpcHonorsCallerDepthBeforeAcquiringAnotherMethodAlias(
        bool extraHop, DocumentValidationStatus status, string? code)
    {
        var source = """
            {"openrpc":"1.4.0","info":{"title":"Receipts","version":"1"},"methods":[{"$ref":"./1.json"}]}
            """u8.ToArray();
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4", source, new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.json"),
            MaxDepth = 5,
            ResolveReference = (uri, _) =>
            {
                calls.Add(uri);
                var name = new Uri(uri).Segments[^1];
                var index = int.Parse(name.AsSpan(0, name.Length - ".json".Length),
                    System.Globalization.CultureInfo.InvariantCulture);
                var target = index < (extraHop ? 6 : 5) ? $$"""{"$ref":"./{{index + 1}}.json"}""" :
                    """{"name":"Read","params":[],"result":{"name":"out","schema":true}}""";
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(target));
            }
        });

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(calls.Count).IsEqualTo(5);
        await Assert.That(calls[^1]).IsEqualTo("https://registry.example/apis/5.json");
    }

    [Test]
    [Arguments("known", DocumentValidationStatus.Valid, null, 2)]
    [Arguments("missing-anchor", DocumentValidationStatus.Invalid, "reference.not_found", 2)]
    [Arguments("unavailable", DocumentValidationStatus.Indeterminate, "dependency.unresolved", 2)]
    [Arguments("denied", DocumentValidationStatus.Indeterminate, "dependency.denied", 1)]
    public async Task BuiltInOpenRpcRechecksUnavailableUrisAgainstLaterDeclaredIds(
        string scenario, DocumentValidationStatus status, string? code, int expectedCalls)
    {
        var root = RootDocument();
        root["methods"]![0]!["result"] = JsonNode.Parse("""
            {"name":"out","schema":{"allOf":[{"$ref":"https://schema.example/value#known"},
                {"$ref":"https://SCHEMA.example:443/value#/properties/key"},{"$ref":"./container.json"}]}}
            """);
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4",
            Encoding.UTF8.GetBytes(root.ToJsonString()), new()
            {
                DocumentUri = new Uri("https://registry.example/apis/root.json"),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    if (uri == "https://schema.example/value")
                    {
                        if (scenario == "denied") { throw new UnauthorizedAccessException(); }
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                    }
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri switch
                    {
                        "https://registry.example/apis/container.json" => scenario switch
                        {
                            "unavailable" => "true"u8.ToArray(),
                            "missing-anchor" => """{"$id":"https://schema.example/value","properties":{"key":true}}"""u8.ToArray(),
                            _ => """{"$id":"https://schema.example/value","properties":{"key":{"$id":"#known"}}}"""u8.ToArray()
                        },
                        _ => throw new InvalidOperationException("Unexpected schema dependency URI.")
                    });
                }
            });

        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        await Assert.That(calls[0]).IsEqualTo("https://schema.example/value");
    }

    [Test]
    [Arguments("known", null)]
    [Arguments("missing", "reference.not_found")]
    [Arguments("duplicate", "schema.duplicate_id")]
    public async Task BuiltInOpenRpcReusesDeclaredIdsFromAcquiredDraftSevenDocuments(string scenario, string? code)
    {
        var root = RootDocument();
        root["methods"]![0]!["result"] = JsonNode.Parse("""
            {"name":"out","schema":{"allOf":[{"$ref":"./first.json"},{"$ref":"./second.json"}]}}
            """);
        root["methods"]![0]!["result"]!["schema"]!["allOf"]!.AsArray().Add(
            JsonNode.Parse("""{"$ref":"https://schema.example/value#/properties/key"}"""));
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4",
            Encoding.UTF8.GetBytes(root.ToJsonString()), new()
            {
                DocumentUri = new Uri("https://registry.example/apis/root.json"),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri switch
                    {
                        "https://registry.example/apis/first.json" =>
                            """{"definitions":{"item":{"$id":"https://schema.example/value","properties":{"key":{"$id":"#key"}}}}}"""u8.ToArray(),
                        "https://registry.example/apis/second.json" => scenario switch
                        {
                            "duplicate" => """{"$id":"https://SCHEMA.example:443/value"}"""u8.ToArray(),
                            "missing" => """{"$ref":"https://schema.example/value#missing"}"""u8.ToArray(),
                            _ => """{"$ref":"https://schema.example/value#key"}"""u8.ToArray()
                        },
                        _ => throw new InvalidOperationException("An already acquired schema resource must not be fetched.")
                    });
                }
            });

        await Assert.That(calls.Count).IsEqualTo(2);
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("value.json#known", null)]
    [Arguments("https://registry.example/relocated/value.json#entryOnly", "reference.not_found")]
    [Arguments("./owner.json#/components/schemas/Value/definitions/Missing", "reference.not_found")]
    public async Task BuiltInOpenRpcChecksSchemasInTheImportedDescriptorOwner(string reference, string? code)
    {
        var entry = RootDocument();
        entry["methods"] = JsonNode.Parse("""[{"$ref":"./import.json#/methods/0"}]""");
        entry["components"] = JsonNode.Parse("""
            {"schemas":{"Value":{"$id":"https://registry.example/relocated/value.json",
                                  "definitions":{"Entry":{"$id":"#entryOnly"}}}}}
            """);
        var owner = RootDocument();
        owner["methods"]![0]!["result"] = new JsonObject
        {
            ["name"] = "value",
            ["schema"] = new JsonObject { ["$ref"] = reference }
        };
        owner["components"] = JsonNode.Parse("""
            {"schemas":{
                "First":{"$ref":"value.json#known"},
                "Value":{"$id":"value.json",
                         "definitions":{"Imported":{"$id":"#known","type":"string"}}}}}
            """);
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4",
            Encoding.UTF8.GetBytes(entry.ToJsonString()), new()
            {
                DocumentUri = new Uri("https://registry.example/apis/root.json"),
                ResolveApiDocumentReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                        Encoding.UTF8.GetBytes(owner.ToJsonString()), "application/json")
                    {
                        EffectiveUri = "https://registry.example/relocated/owner.json"
                    });
                }
            });

        await Assert.That(calls.Single()).IsEqualTo("https://registry.example/apis/import.json");
        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("forward", null)]
    [Arguments("cycle", null)]
    [Arguments("missing-anchor", "reference.not_found")]
    [Arguments("non-schema", "reference.not_found")]
    [Arguments("inline", "reference.not_found")]
    [Arguments("duplicate-id", "schema.duplicate_id")]
    [Arguments("ignored-sibling-id", null)]
    public async Task BuiltInOpenRpcSharesReusableDraftSevenIdsWithinTheOwningDocument(string scenario, string? code)
    {
        var schemas = new JsonObject
        {
            ["First"] = new JsonObject
            {
                ["$ref"] = "value.json" + (scenario switch
                {
                    "missing-anchor" => "#missing",
                    "non-schema" => "#/default",
                    "cycle" => "#/definitions/Cycle",
                    _ => "#known"
                })
            },
            ["Second"] = JsonNode.Parse("""
                {"$id":"value.json","definitions":{
                    "Value":{"$id":"#known","type":"string"},
                    "Cycle":{"$ref":"#/components/schemas/First"}},
                 "default":{"type":"string"}}
                """)
        };
        schemas["Second"]!["definitions"]!["Cycle"]!["$ref"] =
            scenario == "cycle" ? "./root.json#/components/schemas/First" : "#known";
        if (scenario is "duplicate-id" or "ignored-sibling-id")
        {
            schemas["Third"] = new JsonObject { ["$id"] = "https://REGISTRY.example:443/apis/value.json" };
            if (scenario == "ignored-sibling-id") { schemas["Third"]!["$ref"] = "value.json#known"; }
        }
        var document = RootDocument();
        document["components"] = new JsonObject { ["schemas"] = schemas };
        if (scenario == "inline")
        {
            document["methods"]![0]!["result"] = JsonNode.Parse(
                """{"name":"out","schema":{"$ref":"value.json#missing"}}""");
        }
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4",
            Encoding.UTF8.GetBytes(document.ToJsonString()), new()
            {
                DocumentUri = new Uri("https://registry.example/apis/root.json"),
                ResolveReference = (_, _) => throw new InvalidOperationException("Known schema IDs must not trigger acquisition.")
            });

        await Assert.That(result.Status).IsEqualTo(code is null ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("#/components/schemas/Receipt~1Item", false, true)]
    [Arguments("#%2Fcomponents%2Fschemas%2FReceipt~1Item", false, true)]
    [Arguments("#/components/schemas/Receipt~1Item/properties/id~0value", false, true)]
    [Arguments("#/components/schemas/Receipt~1Item/properties/Missing", false, false)]
    [Arguments("#/components/schemas/Receipt~1Item/default", false, false)]
    [Arguments("#/components/schemas/Missing", false, false)]
    [Arguments("#/components/schemas/Missing", true, false)]
    [Arguments("#/definitions/Scoped", true, true)]
    [Arguments("#/definitions/Missing", true, false)]
    [Arguments("#known", true, true)]
    [Arguments("#unknown", true, false)]
    [Arguments("https://schemas.example/inline#/definitions/id", true, true)]
    [Arguments("https://schemas.example/inline#/definitions/Missing", true, false)]
    [Arguments("https://schemas.example/inline#key", true, true)]
    [Arguments("https://schemas.example/inline#unknown", true, false)]
    [Arguments("https://registry.example/apis/root.json#/components/schemas/Receipt~1Item", false, true)]
    [Arguments("https://registry.example/apis/root.json#/components/schemas/Missing", false, false)]
    public async Task BuiltInOpenRpcChecksLocalReusableSchemaReferencesOnlyInTheContainingDocumentScope(
        string reference, bool rebased, bool valid)
    {
        var target = new JsonObject { ["$ref"] = reference };
        JsonNode schema = rebased ? new JsonObject
        {
            ["$id"] = "urn:fixture:detached",
            ["definitions"] = JsonNode.Parse("""
                {"Scoped":{"$id":"#known","type":"string"},
                 "Embedded":{"$id":"https://schemas.example/inline","definitions":{"id":{"$id":"#key","type":"string"}}}}
                """),
            ["properties"] = new JsonObject { ["value"] = target }
        } : target;
        var document = RootDocument();
        document["components"] = new JsonObject
        {
            ["schemas"] = new JsonObject
            {
                ["Receipt/Item"] = JsonNode.Parse(
                    """{"type":"object","properties":{"id~value":{"type":"string"}},"default":{"type":"string"}}""")
            }
        };
        document["methods"]![0]!["result"] = new JsonObject { ["name"] = "receipt", ["schema"] = schema };
        var bytes = Encoding.UTF8.GetBytes(document.ToJsonString());
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4", bytes, new()
        {
            DocumentUri = new Uri("https://registry.example/apis/root.json"),
            ResolveReference = (_, _) => throw new InvalidOperationException("This check cannot acquire dependencies.")
        });

        await Assert.That(result.Status).IsEqualTo(valid ? DocumentValidationStatus.Valid : DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(valid ? null : "reference.not_found");
    }

    [Test]
    [Arguments("cycle", DocumentValidationStatus.Valid, null, 2)]
    [Arguments("missing", DocumentValidationStatus.Invalid, "reference.not_found", 2)]
    [Arguments("denied", DocumentValidationStatus.Indeterminate, "dependency.denied", 1)]
    [Arguments("unavailable", DocumentValidationStatus.Indeterminate, "dependency.unresolved", 1)]
    [Arguments("media", DocumentValidationStatus.Unsupported, "contenttype.unsupported", 1)]
    [Arguments("limit", DocumentValidationStatus.Indeterminate, "limit.references", 1)]
    [Arguments("pointer", DocumentValidationStatus.Invalid, "reference.pointer", 0)]
    public async Task BuiltInOpenRpcChecksExternalDraftSevenThroughCallerPolicy(
        string scenario, DocumentValidationStatus expected, string? code, int expectedCalls)
    {
        var root = RootDocument();
        root["methods"]![0]!["result"] = JsonNode.Parse(
            """{"name":"out","schema":{"$ref":"./shared.json#/definitions/value"}}""");
        if (scenario == "pointer") { root["methods"]![0]!["result"]!["schema"]!["$ref"] = "shared.json#/bad~2"; }
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4",
            Encoding.UTF8.GetBytes(root.ToJsonString()), new()
            {
                DocumentUri = new Uri("https://registry.example/apis/root.json"),
                MaxReferences = scenario == "limit" ? 1 : 32,
                ResolveReference = (_, _) => throw new InvalidOperationException("The byte-only resolver must not run."),
                ResolveApiDocumentReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return uri switch
                    {
                        "https://registry.example/apis/shared.json" when scenario == "denied" =>
                            throw new UnauthorizedAccessException("Internal policy detail."),
                        "https://registry.example/apis/shared.json" when scenario == "unavailable" =>
                            ValueTask.FromResult<ApiOperationDependencyDocument?>(null),
                        "https://registry.example/apis/shared.json" => ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                            """{"definitions":{"value":{"$ref":"child.json#known"}}}"""u8.ToArray(),
                            scenario == "media" ? "text/plain" : "application/schema+json")
                        {
                            EffectiveUri = "https://registry.example/relocated/shared.json"
                        }),
                        "https://registry.example/relocated/child.json" => ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                            scenario == "missing" ? "{}"u8.ToArray() :
                                """{"definitions":{"value":{"$id":"#known","properties":{"back":{"$ref":"./shared.json#/definitions/value"}}}}}"""u8.ToArray(),
                            "application/json")),
                        _ => throw new InvalidOperationException("Unexpected schema dependency URI.")
                    };
                }
            });

        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
    }

    [Test]
    [Arguments("application/json", "application/json", DocumentValidationStatus.Valid, 2)]
    [Arguments("application/json", "text/plain", DocumentValidationStatus.Unsupported, 1)]
    [Arguments("application/json", "application/json; charset=iso-8859-1", DocumentValidationStatus.Unsupported, 1)]
    [Arguments("application/yaml", "application/json", DocumentValidationStatus.Unsupported, 0)]
    public async Task BuiltInOpenRpcChecksDeclaredMediaAndResolvesFromEffectiveDependencyUri(
        string entryMedia, string importMedia, DocumentValidationStatus expected, int expectedCalls)
    {
        var source = """
            {"openrpc":"1.4.0","info":{"title":"Receipts","version":"1"},"methods":[{"$ref":"./read.json"}]}
            """u8.ToArray();
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("OpenRPC/1.4", source, new()
        {
            DocumentContentType = entryMedia,
            DocumentUri = new Uri("https://registry.example/apis/root.json"),
            ResolveReference = (_, _) => throw new InvalidOperationException("The byte-only resolver must not run."),
            ResolveApiDocumentReference = (uri, _) =>
            {
                calls.Add(uri);
                var response = uri switch
                {
                    "https://registry.example/apis/read.json" => new ApiOperationDependencyDocument(
                        """{"name":"Read","params":[],"result":{"$ref":"./out.json"}}"""u8.ToArray(), importMedia)
                        { EffectiveUri = "https://registry.example/relocated/read.json" },
                    "https://registry.example/relocated/out.json" => new ApiOperationDependencyDocument(
                        """{"name":"result","schema":{"type":"string"}}"""u8.ToArray(), "application/json"),
                    _ => throw new InvalidOperationException("Unexpected dependency URI.")
                };
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(response);
            }
        });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code)
            .IsEqualTo(expected == DocumentValidationStatus.Unsupported ? "contenttype.unsupported" : null);
    }

    [Test]
    [Arguments("local", DocumentValidationStatus.Valid, null, 0)]
    [Arguments("duplicate", DocumentValidationStatus.Invalid, "document.method_duplicate", 0)]
    [Arguments("denied", DocumentValidationStatus.Indeterminate, "dependency.denied", 1)]
    [Arguments("budget", DocumentValidationStatus.Indeterminate, "limit.references", 0)]
    public async Task BuiltInOpenRpcValidationChecksAllMethodsWithoutAnOperationSelector(
        string scenario, DocumentValidationStatus expected, string? code, int expectedCalls)
    {
        var document = RootDocument();
        var methods = document["methods"]!.AsArray();
        if (scenario == "duplicate") { methods.Add(methods[0]!.DeepClone()); }
        if (scenario is "denied" or "budget")
        {
            JsonNode reference = new JsonObject { ["$ref"] = "https://allowed.test/method" };
            methods.Add(reference);
        }
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync("openrpc/1.4",
            Encoding.UTF8.GetBytes(document.ToJsonString()), new()
            {
                MaxReferences = scenario == "budget" ? 0 : 32,
                ResolveReference = (_, _) =>
                {
                    calls++;
                    throw new UnauthorizedAccessException("Internal policy detail.");
                }
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(calls).IsEqualTo(expectedCalls);
    }

    [Test]
    [Arguments("root", "unexpected/a~b", "$/unexpected~1a~0b")]
    [Arguments("root", "X-private", "$/X-private")]
    [Arguments("info", "url", "$/info/url")]
    [Arguments("contact", "x_private", "$/info/contact/x_private")]
    [Arguments("license", "identifier", "$/info/license/identifier")]
    [Arguments("server", "location", "$/servers/0/location")]
    [Arguments("documentation", "address", "$/externalDocs/address")]
    public async Task UndeclaredRootMetadataFailsBeforeMethodAcquisition(
        string location, string member, string expectedPath)
    {
        var document = RootDocument();
        RootMetadata(document, location)[member] = 0;
        document["methods"] = new JsonArray(new JsonObject { ["$ref"] = "https://allowed.test/method" });
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo(expectedPath);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("root", "x-")]
    [Arguments("info", "x-note")]
    [Arguments("contact", "x-contact")]
    [Arguments("license", "x-license")]
    [Arguments("server", "x-server")]
    [Arguments("documentation", "x-documentation")]
    public async Task RootMetadataExtensionsRemainOpaque(string location, string member)
    {
        var document = RootDocument();
        RootMetadata(document, location)[member] = JsonNode.Parse(
            """{"$ref":"https://must-not-load.test/extension","values":[null,0,true]}""");
        var expectedOperation = document["methods"]![0]!.ToJsonString();
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.DocumentPath).IsEqualTo("$/methods/0");
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(expectedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("null")]
    [Arguments("true")]
    [Arguments("3")]
    [Arguments("\"literal\"")]
    [Arguments("""[{"$ref":"https://must-not-load.test/extension"}]""")]
    [Arguments("""{"$ref":"https://must-not-load.test/extension"}""")]
    public async Task ExtensionValuesAcceptAnyJsonWithoutAcquisition(string value)
    {
        var document = RootDocument();
        document["x-value"] = JsonNode.Parse(value);
        var expectedOperation = document["methods"]![0]!.ToJsonString();
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(expectedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("method-server", false, "$/methods/0/servers/0/bad~1~0")]
    [Arguments("method-server", true, "$/servers/0/bad~1~0")]
    [Arguments("method-documentation", false, "$/methods/0/externalDocs/bad~1~0")]
    [Arguments("method-documentation", true, "$/externalDocs/bad~1~0")]
    [Arguments("tag-documentation", false, "$/methods/0/tags/0/externalDocs/bad~1~0")]
    [Arguments("tag-documentation", true, "$/tags/0/externalDocs/bad~1~0")]
    [Arguments("link-server", false, "$/methods/0/links/0/server/bad~1~0")]
    [Arguments("link-server", true, "$/links/0/server/bad~1~0")]
    public async Task NestedMetadataChecksInlineAndReferencedMethods(
        string location, bool referenced, string expectedPath)
    {
        var document = MethodDocument();
        var method = document["methods"]![0]!.AsObject();
        MethodMetadata(method, location)["bad/~"] = false;
        var externalMethod = Encoding.UTF8.GetBytes(method.ToJsonString());
        if (referenced)
        {
            document["methods"] = new JsonArray(new JsonObject { ["$ref"] = "https://allowed.test/method" });
        }
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, _) =>
            {
                calls++;
                if (uri != "https://allowed.test/method") { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(externalMethod);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo(expectedPath);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(calls).IsEqualTo(referenced ? 1 : 0);
    }

    [Test]
    [Arguments("method-server")]
    [Arguments("method-documentation")]
    [Arguments("tag-documentation")]
    [Arguments("link-server")]
    public async Task NestedMetadataExtensionsRemainOpaque(string location)
    {
        var document = MethodDocument();
        var method = document["methods"]![0]!.AsObject();
        MethodMetadata(method, location)["x-private"] = JsonNode.Parse(
            """{"$ref":"https://must-not-load.test/extension"}""");
        var expectedOperation = method.ToJsonString();
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(expectedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("method", false)]
    [Arguments("method", true)]
    [Arguments("tag", false)]
    [Arguments("tag", true)]
    [Arguments("link", false)]
    [Arguments("link", true)]
    [Arguments("parameter", false)]
    [Arguments("parameter", true)]
    [Arguments("result", false)]
    [Arguments("result", true)]
    [Arguments("error", false)]
    [Arguments("error", true)]
    public async Task ContractObjectsRejectUnknownMembersInlineAndByReference(string location, bool referenced)
    {
        var document = ContractDocument();
        var method = document["methods"]![0]!.AsObject();
        var target = ContractObject(method, location);
        target["bad/~"] = null;
        var referencedObject = Encoding.UTF8.GetBytes(target.ToJsonString());
        var expectedUri = "https://allowed.test/" + location;
        if (referenced) { SetContractReference(document, method, location, expectedUri); }
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, _) =>
            {
                calls++;
                if (uri != expectedUri) { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(referencedObject);
            });

        var expectedPath = referenced ? "$/bad~1~0" : location switch
        {
            "method" => "$/methods/0/bad~1~0",
            "tag" => "$/methods/0/tags/0/bad~1~0",
            "link" => "$/methods/0/links/0/bad~1~0",
            "parameter" => "$/methods/0/params/0/bad~1~0",
            "result" => "$/methods/0/result/bad~1~0",
            "error" => "$/methods/0/errors/0/bad~1~0",
            _ => throw new ArgumentOutOfRangeException(nameof(location))
        };
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo(expectedPath);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(calls).IsEqualTo(referenced ? 1 : 0);
    }

    [Test]
    public async Task UnknownMethodMemberFailsBeforeNestedDependenciesAreAcquired()
    {
        var document = MethodDocument();
        var method = document["methods"]![0]!.AsObject();
        method["unexpected"] = false;
        method["tags"] = new JsonArray(new JsonObject { ["$ref"] = "https://must-not-load.test/tag" });
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/methods/0/unexpected");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task UnknownMemberInLaterMethodPreventsAnEarlierSelection()
    {
        var document = RootDocument();
        var later = ContractDocument()["methods"]![0]!.DeepClone().AsObject();
        later["name"] = "Later";
        ContractObject(later, "tag")["bad/~"] = 0;
        document["methods"]!.AsArray().Add((JsonNode)later);
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/methods/1/tags/0/bad~1~0");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("method")]
    [Arguments("tag")]
    [Arguments("link")]
    [Arguments("parameter")]
    [Arguments("result")]
    public async Task ContractExtensionsRemainOpaque(string location)
    {
        var document = ContractDocument();
        var method = document["methods"]![0]!.AsObject();
        ContractObject(method, location)["x-private"] =
            JsonNode.Parse("""{"$ref":"https://must-not-load.test/extension"}""");
        var expectedOperation = method.ToJsonString();
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(expectedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ErrorObjectsRejectExtensionsInlineAndByReference(bool referenced)
    {
        var document = ContractDocument();
        var method = document["methods"]![0]!.AsObject();
        var error = ContractObject(method, "error");
        error["x-private"] = true;
        var referencedObject = Encoding.UTF8.GetBytes(error.ToJsonString());
        if (referenced) { SetContractReference(document, method, "error", "https://allowed.test/error"); }
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, _) =>
            {
                calls++;
                if (uri != "https://allowed.test/error") { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(referencedObject);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo(
            referenced ? "$/x-private" : "$/methods/0/errors/0/x-private");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        await Assert.That(calls).IsEqualTo(referenced ? 1 : 0);
    }

    [Test]
    [Arguments("tag", false)]
    [Arguments("tag", true)]
    [Arguments("link", false)]
    [Arguments("link", true)]
    public async Task MetadataWithinReferencedTagsAndLinksIsChecked(string location, bool extension)
    {
        var document = MethodDocument();
        var method = document["methods"]![0]!.AsObject();
        var target = location == "tag" ? method["tags"]![0]!.AsObject() : method["links"]![0]!.AsObject();
        var metadata = location == "tag" ? target["externalDocs"]!.AsObject() : target["server"]!.AsObject();
        if (extension)
        {
            metadata["x-private"] = JsonNode.Parse("""{"$ref":"https://must-not-load.test/extension"}""");
        }
        else
        {
            metadata["bad/~"] = null;
        }
        var referencedObject = Encoding.UTF8.GetBytes(target.ToJsonString());
        var expectedUri = "https://allowed.test/" + location;
        method[location == "tag" ? "tags" : "links"] =
            new JsonArray(new JsonObject { ["$ref"] = expectedUri });
        var expectedOperation = method.ToJsonString();
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, _) =>
            {
                calls++;
                if (uri != expectedUri) { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(referencedObject);
            });

        await Assert.That(calls).IsEqualTo(1);
        if (extension)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.Operation.GetRawText()).IsEqualTo(expectedOperation);
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
            await Assert.That(result.Diagnostic.Path).IsEqualTo(
                location == "tag" ? "$/externalDocs/bad~1~0" : "$/server/bad~1~0");
            await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.DocumentPath).IsNull();
        }
    }

    [Test]
    [Arguments(1, ApiOperationResolutionStatus.Selected)]
    [Arguments(220, ApiOperationResolutionStatus.Indeterminate)]
    public async Task RepeatedReferencedServerExtensionsShareTheWorkBudget(
        int occurrences, ApiOperationResolutionStatus expected)
    {
        var document = RootDocument();
        var server = new JsonObject
        {
            ["url"] = "https://example.test/",
            ["x-" + new string('a', 50_000)] = new JsonObject
            {
                ["$ref"] = "https://must-not-load.test/extension"
            }
        };
        var method = new JsonObject
        {
            ["name"] = "Target",
            ["params"] = new JsonArray(),
            ["servers"] = new JsonArray(server)
        };
        var referencedMethod = Encoding.UTF8.GetBytes(method.ToJsonString());
        var methods = new JsonArray();
        for (var index = 0; index < occurrences; index++)
        {
            methods.Add((JsonNode)new JsonObject { ["$ref"] = "https://allowed.test/method" });
        }
        document["methods"] = methods;
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, _) =>
            {
                calls++;
                if (uri != "https://allowed.test/method") { throw new InvalidOperationException(uri); }
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(referencedMethod);
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(1);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Operation.GetRawText()).IsEqualTo(method.ToJsonString());
            await Assert.That(result.DocumentPath).IsEqualTo("$");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.work");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/servers/0");
            await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.DocumentPath).IsNull();
        }
    }

    [Test]
    public async Task OpenMetadataAndSchemaValuesRemainOpaque()
    {
        var document = RootDocument();
        document["servers"]![0]!["variables"] = JsonNode.Parse(
            """{"region":{"default":"east","extra":{"$ref":"https://must-not-load.test/variable"}}}""");
        document["components"] = JsonNode.Parse(
            """{"methods":{"unused":{"custom":true}}}""");
        document["methods"]![0]!["params"] = JsonNode.Parse(
            """[{"name":"arg","schema":{"$ref":"https://must-not-load.test/schema","extra":false}}]""");
        var expectedOperation = document["methods"]![0]!.ToJsonString();
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(expectedOperation);
        await Assert.That(calls).IsEqualTo(0);
    }

    private static ApiOperationReference Reference() =>
        ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Target");

    private static JsonObject RootDocument() => JsonNode.Parse("""
        {"openrpc":"1.4.0","info":{"title":"API","version":"1","contact":{},"license":{}},
         "servers":[{"url":"https://example.test/"}],"externalDocs":{"url":"https://example.test/docs"},
         "methods":[{"name":"Target","params":[]}]}
        """)!.AsObject();

    private static JsonObject RootMetadata(JsonObject document, string location) => location switch
    {
        "root" => document,
        "info" => document["info"]!.AsObject(),
        "contact" => document["info"]!["contact"]!.AsObject(),
        "license" => document["info"]!["license"]!.AsObject(),
        "server" => document["servers"]![0]!.AsObject(),
        "documentation" => document["externalDocs"]!.AsObject(),
        _ => throw new ArgumentOutOfRangeException(nameof(location))
    };

    private static JsonObject MethodDocument()
    {
        var document = RootDocument();
        var method = document["methods"]![0]!.AsObject();
        method["servers"] = JsonNode.Parse("""[{"url":"https://example.test/method"}]""");
        method["externalDocs"] = JsonNode.Parse("""{"url":"https://example.test/method-docs"}""");
        method["tags"] = JsonNode.Parse("""[{"name":"tag","externalDocs":{"url":"https://example.test/tag-docs"}}]""");
        method["links"] = JsonNode.Parse("""[{"server":{"url":"https://example.test/link"}}]""");
        return document;
    }

    private static JsonObject ContractDocument()
    {
        var document = MethodDocument();
        var method = document["methods"]![0]!.AsObject();
        method["params"] = JsonNode.Parse(
            """[{"name":"arg","schema":{"$ref":"https://must-not-load.test/schema"}}]""");
        method["result"] = JsonNode.Parse("""{"name":"result","schema":false}""");
        method["errors"] = JsonNode.Parse(
            """[{"code":-32700,"message":"Parse error","data":{"$ref":"https://must-not-load.test/data"}}]""");
        return document;
    }

    private static JsonObject ContractObject(JsonObject method, string location) => location switch
    {
        "method" => method,
        "tag" => method["tags"]![0]!.AsObject(),
        "link" => method["links"]![0]!.AsObject(),
        "parameter" => method["params"]![0]!.AsObject(),
        "result" => method["result"]!.AsObject(),
        "error" => method["errors"]![0]!.AsObject(),
        _ => throw new ArgumentOutOfRangeException(nameof(location))
    };

    private static void SetContractReference(JsonObject document, JsonObject method, string location, string uri)
    {
        var reference = new JsonObject { ["$ref"] = uri };
        switch (location)
        {
            case "method":
                document["methods"] = new JsonArray(reference);
                break;
            case "result":
                method["result"] = reference;
                break;
            default:
                var member = location switch
                {
                    "tag" => "tags",
                    "link" => "links",
                    "parameter" => "params",
                    "error" => "errors",
                    _ => throw new ArgumentOutOfRangeException(nameof(location))
                };
                method[member]![0] = reference;
                break;
        }
    }

    private static JsonObject MethodMetadata(JsonObject method, string location) => location switch
    {
        "method-server" => method["servers"]![0]!.AsObject(),
        "method-documentation" => method["externalDocs"]!.AsObject(),
        "tag-documentation" => method["tags"]![0]!["externalDocs"]!.AsObject(),
        "link-server" => method["links"]![0]!["server"]!.AsObject(),
        _ => throw new ArgumentOutOfRangeException(nameof(location))
    };
}
