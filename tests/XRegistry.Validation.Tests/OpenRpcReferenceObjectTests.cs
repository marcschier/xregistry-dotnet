// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class OpenRpcReferenceObjectTests
{
    private const string Selector = "/apigroups/g/apis/a#operations/Target";
    private const string FirstUri = "https://api.example/one.json";
    private const string SecondUri = "https://api.example/two.json";
    private const string LiteralUri = "https://must-not-load.example/literal";

    [Test]
    [Arguments("""{"$ref":"https://must-not-load.example/literal","summary":"note"}""", "$/methods/0/summary")]
    [Arguments("""{"description":"note","$ref":"https://must-not-load.example/literal"}""", "$/methods/0/description")]
    [Arguments("""{"$ref":"https://must-not-load.example/literal","name":"Target","params":[]}""", "$/methods/0/name")]
    [Arguments("""{"$ref":"https://must-not-load.example/literal","x-note":{}}""", "$/methods/0/x-note")]
    [Arguments("""{"$ref":"https://must-not-load.example/literal","bad/~":0}""", "$/methods/0/bad~1~0")]
    [Arguments("""{"name":"Target","params":[{"$ref":"https://must-not-load.example/literal","summary":"note"}]}""", "$/methods/0/params/0/summary")]
    [Arguments("""{"name":"Target","params":[],"result":{"$ref":"https://must-not-load.example/literal","description":"note"}}""", "$/methods/0/result/description")]
    [Arguments("""{"name":"Target","params":[],"errors":[{"$ref":"https://must-not-load.example/literal","description":"note"}]}""", "$/methods/0/errors/0/description")]
    [Arguments("""{"name":"Target","params":[],"tags":[{"$ref":"https://must-not-load.example/literal","summary":"note"}]}""", "$/methods/0/tags/0/summary")]
    [Arguments("""{"name":"Target","params":[],"links":[{"$ref":"https://must-not-load.example/literal","x-note":null}]}""", "$/methods/0/links/0/x-note")]
    public async Task ClosedReferenceSiblingsAreInvalidWithoutAcquisition(string method, string expectedPath)
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("""{"name":"Target","params":[]}"""u8.ToArray());
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo(expectedPath);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("#named-anchor", false)]
    [Arguments("#%2Fpayload%7E2", false)]
    [Arguments("#/payload~", false)]
    [Arguments("#%2Fnames%7E1with%7E0%252F", true)]
    public async Task DependencyPointersAreCheckedBeforeRetrievalAndDecodedOnce(string fragment, bool accepted)
    {
        var calls = 0;
        var method = $$"""{"$ref":"{{FirstUri}}{{fragment}}"}""";
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector), resolveReference: (uri, _) =>
            {
                if (uri != FirstUri) { throw new InvalidOperationException("The callback must receive only the document URI."); }
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    """{"names/with~%2F":{"name":"Target","params":[]}}"""u8.ToArray());
            });
        await Assert.That(calls).IsEqualTo(accepted ? 1 : 0);
        if (accepted)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.DocumentPath).IsEqualTo("$/names~1with~0%2F");
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.pointer");
        }
    }

    [Test]
    [Arguments("application/json", true)]
    [Arguments("application/yaml", false)]
    public async Task ContentAwareOpenRpcReferencesUseTheEffectiveUriAndRequireJson(string mediaType, bool supported)
    {
        const string leaf = "https://cdn.example/relocated/leaf.json";
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument("""{"$ref":"https://api.example/one.json"}"""), ApiOperationReference.Parse(Selector),
            new Uri("https://api.example/root.json"), (uri, _) =>
            {
                requests.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(uri switch
                {
                    FirstUri => new("""{"$ref":"./leaf.json"}"""u8.ToArray(), mediaType)
                    {
                        EffectiveUri = "https://cdn.example/relocated/one.json"
                    },
                    leaf => new("""{"name":"Target","params":[]}"""u8.ToArray(), "application/json"),
                    _ => throw new InvalidOperationException(uri)
                });
            });

        if (supported)
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(leaf);
            await Assert.That(requests.SequenceEqual([FirstUri, leaf])).IsTrue();
        }
        else
        {
            await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("contenttype.unsupported");
            await Assert.That(requests.Single()).IsEqualTo(FirstUri);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RedirectAliasesCannotHideAnActiveOpenRpcReferenceCycle(bool conflicting)
    {
        const string effective = "https://cdn.example/relocated/one.json";
        const string alias = "https://cdn.example/relocated/alias.json";
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument("""{"$ref":"https://api.example/one.json"}"""), ApiOperationReference.Parse(Selector),
            new Uri("https://api.example/root.json"), (uri, _) =>
            {
                requests.Add(uri);
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(uri switch
                {
                    FirstUri => new("""{"$ref":"./alias.json"}"""u8.ToArray(), "application/json") { EffectiveUri = effective },
                    alias => new(conflicting ? """{"name":"Target","params":[]}"""u8.ToArray() :
                        """{"$ref":"./alias.json"}"""u8.ToArray(), "application/json")
                    { EffectiveUri = effective },
                    _ => throw new InvalidOperationException(uri)
                });
            });
        await Assert.That(result.Status).IsEqualTo(conflicting ? ApiOperationResolutionStatus.Invalid :
            ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(conflicting ? "dependency.inconsistent" : "dependency.cycle");
        await Assert.That(requests.SequenceEqual([FirstUri, alias])).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ResolvedOpenRpcUriCannotAlsoRedirectToADifferentDocument(bool reverse, bool moves)
    {
        const string effective = "https://api.example/retained.json";
        const string moved = "https://api.example/moved.json";
        var first = reverse ? effective : FirstUri;
        var second = reverse ? FirstUri : effective;
        var root = OpenRpcDocument($$"""
            {"$ref":"{{first}}#/methods/0"},{"$ref":"{{second}}#/methods/1"}
            """);
        var payload = """{"methods":[{"name":"Target","params":[]},{"name":"Other","params":[]}]}"""u8.ToArray();
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenRPC/1.4", "application/json",
            root, ApiOperationReference.Parse(Selector), new Uri("https://api.example/root.json"), (uri, _) =>
            {
                requests.Add(uri);
                var location = uri == FirstUri ? effective : moves ? moved : null;
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(
                    new(payload, "application/json") { EffectiveUri = location });
            });
        await Assert.That(requests.SequenceEqual([first, second])).IsTrue();
        await Assert.That(result.Status).IsEqualTo(moves ? ApiOperationResolutionStatus.Invalid : ApiOperationResolutionStatus.Selected);
        if (moves)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.inconsistent");
            await Assert.That(result.Diagnostic.Path).IsEqualTo("$/methods/1/$ref");
        }
    }

    [Test]
    public async Task ContentAwareReferencesEnforceTheByteLimitBeforeComparingRedirectRepresentations()
    {
        const string final = "https://cdn.example/shared.json";
        var root = OpenRpcDocument("""
            {"$ref":"https://api.example/one.json"},{"$ref":"https://api.example/two.json"},
            {"$ref":"https://api.example/three.json"},{"$ref":"https://api.example/four.json"}
            """);
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveWithContentTypesAsync("OpenRPC/1.4", "application/json",
            root, ApiOperationReference.Parse(Selector), new Uri("https://api.example/root.json"), (_, _) =>
            {
                var name = ++calls == 1 ? "Target" : "Other" + calls.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var prefix = Encoding.UTF8.GetBytes($$"""{"name":"{{name}}","params":[]}""");
                var bytes = new byte[ApiOperationDocumentResolver.Capabilities.MaxDocumentBytes];
                prefix.CopyTo(bytes, 0);
                bytes.AsSpan(prefix.Length).Fill((byte)' ');
                return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(bytes, "application/json")
                {
                    EffectiveUri = calls is 1 or 4 ? final : null
                });
            });

        await Assert.That(calls).IsEqualTo(4);
        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.total_bytes");
    }

    [Test]
    public async Task ReferenceChainsRejectClosedSiblingsBeforeSecondAcquisition()
    {
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument("""{"$ref":"https://api.example/one.json"}"""),
            ApiOperationReference.Parse(Selector), resolveReference: (uri, _) =>
            {
                requests.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    """{"$ref":"https://must-not-load.example/literal","summary":"note"}"""u8.ToArray());
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("document.unknown_member");
        await Assert.That(result.Diagnostic.Path).IsEqualTo("$/summary");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(requests.SequenceEqual([FirstUri])).IsTrue();
    }

    [Test]
    [Arguments("""{"name":"Target","params":[],"examples":[{"$ref":"https://must-not-load.example/literal","name":"pair","params":[]}]}""")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[],"$ref":false}]}""")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[{"$ref":"https://must-not-load.example/literal","name":"p","value":{"$ref":"https://must-not-load.example/data"}}]}]}""")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[{"name":"p","value":false,"$ref":true}]}]}""")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[],"result":{"$ref":"https://must-not-load.example/literal","name":"r","value":null}}]}""")]
    public async Task OpenExampleObjectsKeepLiteralRefWithoutAcquisition(string method)
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.DocumentPath).IsEqualTo("$/methods/0");
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(method);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"name":"Target","params":[],"examples":[{"$ref":"https://must-not-load.example/literal","name":"pair"}]}""", "document.example_params", "$/methods/0/examples/0/params")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"$ref":"https://must-not-load.example/literal","name":false,"params":[]}]}""", "document.example_pairing_name", "$/methods/0/examples/0/name")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[{"$ref":"https://must-not-load.example/literal","name":"p"}]}]}""", "document.example_value", "$/methods/0/examples/0/params/0/value")]
    [Arguments("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[],"result":{"$ref":false,"name":"","value":null}}]}""", "document.example_name", "$/methods/0/examples/0/result/name")]
    public async Task MalformedOpenExamplesAreNotTreatedAsReferences(
        string method, string expectedCode, string expectedPath)
    {
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo(expectedCode);
        await Assert.That(result.Diagnostic.Path).IsEqualTo(expectedPath);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("method", "$/methods/0/$ref")]
    [Arguments("pairing", "$/methods/0/examples/0/$ref")]
    [Arguments("example-parameter", "$/methods/0/examples/0/params/0/$ref")]
    [Arguments("example-result", "$/methods/0/examples/0/result/$ref")]
    public async Task SingleMemberReferencesRequireStringValues(string position, string expectedPath)
    {
        var method = position == "method"
            ? """{"$ref":false}"""
            : ExampleReferenceMethod(position).Replace("\"" + FirstUri + "\"", "false", StringComparison.Ordinal);
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.operation");
        await Assert.That(result.Diagnostic.Path).IsEqualTo(expectedPath);
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("method")]
    [Arguments("parameter")]
    [Arguments("result")]
    [Arguments("error")]
    [Arguments("tag")]
    [Arguments("link")]
    [Arguments("pairing")]
    [Arguments("example-parameter")]
    [Arguments("example-result")]
    public async Task PureReferencesRemainSupportedAtEveryOpenRpcPosition(string position)
    {
        var (method, target) = position switch
        {
            "method" => ("""{"$ref":"https://api.example/one.json"}""", """{"name":"Target","params":[]}"""),
            "parameter" => ("""{"name":"Target","params":[{"$ref":"https://api.example/one.json"}]}""", """{"name":"p","schema":{}}"""),
            "result" => ("""{"name":"Target","params":[],"result":{"$ref":"https://api.example/one.json"}}""", """{"name":"r","schema":true}"""),
            "error" => ("""{"name":"Target","params":[],"errors":[{"$ref":"https://api.example/one.json"}]}""", """{"code":1,"message":"Denied"}"""),
            "tag" => ("""{"name":"Target","params":[],"tags":[{"$ref":"https://api.example/one.json"}]}""", """{"name":"tag"}"""),
            "link" => ("""{"name":"Target","params":[],"links":[{"$ref":"https://api.example/one.json"}]}""", """{"name":"link"}"""),
            "pairing" => ("""{"name":"Target","params":[],"examples":[{"$ref":"https://api.example/one.json"}]}""", """{"name":"pair","params":[]}"""),
            "example-parameter" => ("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[{"$ref":"https://api.example/one.json"}]}]}""", """{"name":"p","value":null}"""),
            "example-result" => ("""{"name":"Target","params":[],"examples":[{"name":"pair","params":[],"result":{"$ref":"https://api.example/one.json"}}]}""", """{"name":"r","value":null}"""),
            _ => throw new ArgumentOutOfRangeException(nameof(position))
        };
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector), resolveReference: (uri, _) =>
            {
                requests.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(target));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.Operation.GetProperty("name").GetString()).IsEqualTo("Target");
        await Assert.That(result.DocumentPath).IsEqualTo(position == "method" ? "$" : "$/methods/0");
        await Assert.That(result.DocumentUri).IsEqualTo(position == "method" ? new Uri(FirstUri) : null);
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(position == "method" ? target : method);
        await Assert.That(requests.SequenceEqual([FirstUri])).IsTrue();
    }

    [Test]
    [Arguments("pairing")]
    [Arguments("example-parameter")]
    [Arguments("example-result")]
    public async Task OpenExampleShapePersistsThroughReferenceChains(string position)
    {
        var method = ExampleReferenceMethod(position);
        var requests = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            OpenRpcDocument(method), ApiOperationReference.Parse(Selector), resolveReference: (uri, _) =>
            {
                requests.Add(uri);
                var target = uri switch
                {
                    FirstUri => """{"$ref":"https://api.example/two.json"}""",
                    SecondUri when position == "pairing" =>
                        """{"$ref":"https://must-not-load.example/literal","name":"pair","params":[]}""",
                    SecondUri =>
                        """{"$ref":"https://must-not-load.example/literal","name":"example","value":null}""",
                    _ => throw new InvalidOperationException("Unexpected acquisition: " + uri)
                };
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(target));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.DocumentPath).IsEqualTo("$/methods/0");
        await Assert.That(result.Operation.GetRawText()).IsEqualTo(method);
        await Assert.That(requests.SequenceEqual([FirstUri, SecondUri])).IsTrue();
    }

    [Test]
    [Arguments("pairing", 64, ApiOperationResolutionStatus.Selected)]
    [Arguments("pairing", 65, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("example-parameter", 64, ApiOperationResolutionStatus.Selected)]
    [Arguments("example-parameter", 65, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("example-result", 64, ApiOperationResolutionStatus.Selected)]
    [Arguments("example-result", 65, ApiOperationResolutionStatus.Indeterminate)]
    public async Task LiteralRefAtDepthBoundaryDoesNotExtendTheChain(
        string position, int depth, ApiOperationResolutionStatus expected)
    {
        var chain = new JsonObject();
        for (var index = 0; index < depth; index++)
        {
            chain["n" + index] = index == depth - 1
                ? position == "pairing"
                    ? new JsonObject { ["name"] = "pair", ["params"] = new JsonArray(), ["$ref"] = LiteralUri }
                    : new JsonObject { ["name"] = "example", ["value"] = null, ["$ref"] = LiteralUri }
                : new JsonObject { ["$ref"] = "#/x-chain/n" + (index + 1) };
        }
        var pointer = new JsonObject { ["$ref"] = "#/x-chain/n0" };
        var pairing = new JsonObject { ["name"] = "pair", ["params"] = new JsonArray() };
        if (position == "example-parameter") { pairing["params"] = new JsonArray(pointer); }
        if (position == "example-result") { pairing["result"] = pointer; }
        var document = new JsonObject
        {
            ["openrpc"] = "1.4.0",
            ["info"] = new JsonObject { ["title"] = "API", ["version"] = "1" },
            ["methods"] = new JsonArray(new JsonObject
            {
                ["name"] = "Target",
                ["params"] = new JsonArray(),
                ["examples"] = new JsonArray(position == "pairing" ? pointer : pairing)
            }),
            ["x-chain"] = chain
        };
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), ApiOperationReference.Parse(Selector),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(0);
        if (expected == ApiOperationResolutionStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.reference_depth");
            await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
        else
        {
            await Assert.That(result.Operation.GetProperty("name").GetString()).IsEqualTo("Target");
        }
    }

    [Test]
    [Arguments(1, ApiOperationResolutionStatus.Selected)]
    [Arguments(1050, ApiOperationResolutionStatus.Indeterminate)]
    public async Task RepeatedReferencedLiteralExamplesHonorTheSharedWorkLimit(
        int occurrences, ApiOperationResolutionStatus expected)
    {
        var parameters = new JsonArray();
        for (var index = 0; index < occurrences; index++)
        {
            parameters.Add((JsonNode)new JsonObject { ["$ref"] = "#/x-example" });
        }
        var document = new JsonObject
        {
            ["openrpc"] = "1.4.0",
            ["info"] = new JsonObject { ["title"] = "API", ["version"] = "1" },
            ["methods"] = new JsonArray(new JsonObject
            {
                ["name"] = "Target",
                ["params"] = new JsonArray(),
                ["examples"] = new JsonArray(new JsonObject { ["name"] = "pair", ["params"] = parameters })
            }),
            ["x-example"] = new JsonObject
            {
                ["$ref"] = LiteralUri,
                ["name"] = new string('n', 8192),
                ["value"] = null
            }
        };
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), ApiOperationReference.Parse(Selector),
            resolveReference: (_, _) =>
            {
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(0);
        if (expected == ApiOperationResolutionStatus.Indeterminate)
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("limit.work");
            await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
        else
        {
            await Assert.That(result.Operation.GetProperty("name").GetString()).IsEqualTo("Target");
        }
    }

    [Test]
    [Arguments("OpenAPI/3.0", "3.0.4", """{"$ref":"#/components/x-operations/T","summary":"note"}""", ApiOperationResolutionStatus.Selected)]
    [Arguments("OpenAPI/3.1", "3.1.1", """{"$ref":"#/components/x-operations/T","description":"note"}""", ApiOperationResolutionStatus.Selected)]
    [Arguments("OpenAPI/3.1", "3.1.1", """{"$ref":"#/components/x-operations/T","operationId":"Target"}""", ApiOperationResolutionStatus.Indeterminate)]
    public async Task ExistingOpenApiOperationReferenceBehaviorIsUnchanged(
        string format, string version, string operation, ApiOperationResolutionStatus expected)
    {
        var document = "{\"openapi\":\"" + version + "\",\"paths\":{\"/items\":{\"get\":" + operation +
            "}},\"components\":{\"x-operations\":{\"T\":{\"operationId\":\"Target\"}}}}";
        var result = ApiOperationDocumentResolver.Resolve(format, "application/json",
            Encoding.UTF8.GetBytes(document), ApiOperationReference.Parse(Selector));

        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Operation.GetProperty("operationId").GetString()).IsEqualTo("Target");
        }
        else
        {
            await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.operation_siblings");
            await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }
    }

    [Test]
    public async Task CancellationStopsOpenExampleResolutionAfterAcquisition()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
                OpenRpcDocument(ExampleReferenceMethod("pairing")), ApiOperationReference.Parse(Selector),
                resolveReference: (_, _) =>
                {
                    calls++;
                    cancellation.Cancel();
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                        """{"$ref":"https://must-not-load.example/literal","name":"pair","params":[]}"""u8.ToArray());
                }, cancellationToken: cancellation.Token));
        await Assert.That(calls).IsEqualTo(1);
    }

    private static byte[] OpenRpcDocument(string method) =>
        Encoding.UTF8.GetBytes("""{"openrpc":"1.4.0","info":{"title":"API","version":"1"},"methods":[""" +
            method + "]}");

    private static string ExampleReferenceMethod(string position) => position switch
    {
        "pairing" => """{"name":"Target","params":[],"examples":[{"$ref":"https://api.example/one.json"}]}""",
        "example-parameter" => """{"name":"Target","params":[],"examples":[{"name":"pair","params":[{"$ref":"https://api.example/one.json"}]}]}""",
        "example-result" => """{"name":"Target","params":[],"examples":[{"name":"pair","params":[],"result":{"$ref":"https://api.example/one.json"}}]}""",
        _ => throw new ArgumentOutOfRangeException(nameof(position))
    };
}
