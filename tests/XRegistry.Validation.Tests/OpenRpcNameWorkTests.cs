// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class OpenRpcNameWorkTests
{
    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task RequiredNameChargesDecodedCharactersAtTheInclusiveWorkBoundary(int delta)
    {
        const string name = "Name";
        using var document = JsonDocument.Parse("""{"name":"Na\u006de"}""");
        var budget = new ValidationContext(new() { MaxWork = name.Length + 1L + delta }, CancellationToken.None);

        if (delta < 0)
        {
            var failure = ExpectFailure(() =>
                ApiOperationDocumentResolver.RequireOpenRpcName(document.RootElement, "$/item", "document.name", budget));
            await Assert.That(failure.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("limit.work");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo("$/item/name");
            return;
        }

        var actual = ApiOperationDocumentResolver.RequireOpenRpcName(document.RootElement, "$/item", "document.name", budget);
        await Assert.That(actual).IsEqualTo(name);
        if (delta > 0) { budget.Work(1, "$/remaining"); }
        var exhausted = ExpectFailure(() => budget.Work(1, "$/after"));
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostic.Code).IsEqualTo("limit.work");
        await Assert.That(exhausted.Diagnostic.Path).IsEqualTo("$/after");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"name":null}""")]
    [Arguments("""{"name":""}""")]
    public async Task InvalidRequiredNamesKeepTheirDiagnostic(string json)
    {
        using var document = JsonDocument.Parse(json);
        var budget = new ValidationContext(new() { MaxWork = 1 }, CancellationToken.None);
        budget.Work(1, "$/before");

        var failure = ExpectFailure(() =>
            ApiOperationDocumentResolver.RequireOpenRpcName(document.RootElement, "$/item", "document.name", budget));

        await Assert.That(failure.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("document.name");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("$/item/name");
    }

    [Test]
    public async Task RequiredNameWorkHonorsCancellation()
    {
        using var document = JsonDocument.Parse("""{"name":"Name"}""");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new ValidationContext(new(), cancellation.Token);

        await Assert.That(() =>
            ApiOperationDocumentResolver.RequireOpenRpcName(document.RootElement, "$/item", "document.name", budget))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("tag", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("tag", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("tag", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("parameter", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("parameter", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("parameter", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("result", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("result", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("result", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("pairing", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("pairing", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("pairing", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("example", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("example", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("example", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("link", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("link", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("link", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("server-variable", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("server-variable", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("server-variable", 220, ApiOperationResolutionStatus.Indeterminate)]
    public async Task ReusedContractNamesShareTheResolutionWorkBudget(
        string scope, int occurrences, ApiOperationResolutionStatus expected)
    {
        const string methodUri = "https://allowed.test/method";
        var longName = new string('a', 50_000);
        var method = new JsonObject { ["name"] = "Target", ["params"] = new JsonArray() };
        switch (scope)
        {
            case "tag":
                method["tags"] = new JsonArray(new JsonObject { ["name"] = longName });
                break;
            case "parameter":
                method["params"] = new JsonArray(new JsonObject { ["name"] = longName, ["schema"] = new JsonObject() });
                break;
            case "result":
                method["result"] = new JsonObject { ["name"] = longName, ["schema"] = new JsonObject() };
                break;
            case "pairing":
                method["examples"] = new JsonArray(new JsonObject { ["name"] = longName, ["params"] = new JsonArray() });
                break;
            case "example":
                method["examples"] = new JsonArray(new JsonObject
                {
                    ["name"] = "pair",
                    ["params"] = new JsonArray(new JsonObject { ["name"] = longName, ["value"] = 0 })
                });
                break;
            case "link":
                method["links"] = new JsonArray(new JsonObject { ["name"] = longName });
                break;
            case "server-variable":
                method["servers"] = new JsonArray(new JsonObject
                {
                    ["url"] = "https://example.test/",
                    ["variables"] = new JsonObject
                    {
                        [longName] = new JsonObject { ["default"] = "value" }
                    }
                });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scope));
        }

        var native = method.ToJsonString();
        var methodBytes = Encoding.UTF8.GetBytes(native);
        var document = Document(RepeatedReferences(methodUri, occurrences));
        var calls = 0;
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (uri != methodUri) { throw new InvalidOperationException(uri); }
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(methodBytes);
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(1);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Diagnostic).IsNull();
            await Assert.That(result.Operation.GetRawText()).IsEqualTo(native);
            await Assert.That(result.DocumentPath).IsEqualTo("$");
            await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(methodUri);
            return;
        }

        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
        var diagnostic = result.Diagnostic ?? throw new InvalidOperationException("Expected a diagnostic.");
        await Assert.That(diagnostic.Code).IsEqualTo(
            expected == ApiOperationResolutionStatus.Ambiguous ? "selection.ambiguous" : "limit.work");
        if (expected == ApiOperationResolutionStatus.Indeterminate)
        {
            var path = scope switch
            {
                "tag" => "$/tags/0/name",
                "parameter" => "$/params/0/name",
                "result" => "$/result/name",
                "pairing" => "$/examples/0/name",
                "example" => "$/examples/0/params/0/name",
                "link" => "$/links/0/name",
                "server-variable" => "$/servers/0/variables",
                _ => throw new ArgumentOutOfRangeException(nameof(scope))
            };
            await Assert.That(diagnostic.Path).IsEqualTo(path);
        }
        else
        {
            await Assert.That(diagnostic.Path).IsEqualTo("$/selector");
        }
    }

    [Test]
    [Arguments(1, ApiOperationResolutionStatus.Selected)]
    [Arguments(160, ApiOperationResolutionStatus.Invalid)]
    [Arguments(220, ApiOperationResolutionStatus.Indeterminate)]
    public async Task ReusedMethodNamesShareTheResolutionWorkBudget(
        int occurrences, ApiOperationResolutionStatus expected)
    {
        const string methodUri = "https://allowed.test/long-method";
        var otherMethod = new JsonObject { ["name"] = new string('a', 50_000), ["params"] = new JsonArray() };
        var methodBytes = Encoding.UTF8.GetBytes(otherMethod.ToJsonString());
        var methods = RepeatedReferences(methodUri, occurrences);
        var target = new JsonObject { ["name"] = "Target", ["params"] = new JsonArray() };
        var native = target.ToJsonString();
        methods.Insert(0, target);
        var document = Document(methods);
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (uri != methodUri) { throw new InvalidOperationException(uri); }
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(methodBytes);
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(1);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Diagnostic).IsNull();
            await Assert.That(result.Operation.GetRawText()).IsEqualTo(native);
            await Assert.That(result.DocumentPath).IsEqualTo("$/methods/0");
            await Assert.That(result.DocumentUri).IsNull();
            return;
        }

        var diagnostic = result.Diagnostic ?? throw new InvalidOperationException("Expected a diagnostic.");
        await Assert.That(diagnostic.Code).IsEqualTo(
            expected == ApiOperationResolutionStatus.Invalid ? "document.method_duplicate" : "limit.work");
        await Assert.That(diagnostic.Path).IsEqualTo("$/name");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
    }

    [Test]
    [Arguments(1, ApiOperationResolutionStatus.Selected)]
    [Arguments(160, ApiOperationResolutionStatus.Selected)]
    [Arguments(220, ApiOperationResolutionStatus.Indeterminate)]
    public async Task ReusedLinkTargetsShareTheResolutionWorkBudget(
        int occurrences, ApiOperationResolutionStatus expected)
    {
        const string linkUri = "https://allowed.test/link";
        var longName = new string('a', 50_000);
        var link = new JsonObject { ["method"] = longName };
        var linkBytes = Encoding.UTF8.GetBytes(link.ToJsonString());
        var target = new JsonObject
        {
            ["name"] = "Target",
            ["params"] = new JsonArray(),
            ["links"] = RepeatedReferences(linkUri, occurrences)
        };
        var native = target.ToJsonString();
        var document = Document(new JsonArray(target, new JsonObject
        {
            ["name"] = longName,
            ["params"] = new JsonArray()
        }));
        var calls = 0;

        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()), Reference(),
            resolveReference: (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (uri != linkUri) { throw new InvalidOperationException(uri); }
                calls++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(linkBytes);
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(calls).IsEqualTo(1);
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Diagnostic).IsNull();
            await Assert.That(result.Operation.GetRawText()).IsEqualTo(native);
            await Assert.That(result.DocumentPath).IsEqualTo("$/methods/0");
            await Assert.That(result.DocumentUri).IsNull();
            return;
        }

        var diagnostic = result.Diagnostic ?? throw new InvalidOperationException("Expected a diagnostic.");
        await Assert.That(diagnostic.Code).IsEqualTo("limit.work");
        await Assert.That(diagnostic.Path).IsEqualTo("$/method");
        await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(result.DocumentPath).IsNull();
    }

    private static JsonObject Document(JsonArray methods) => new()
    {
        ["openrpc"] = "1.4.0",
        ["info"] = new JsonObject { ["title"] = "API", ["version"] = "1" },
        ["methods"] = methods
    };

    private static JsonArray RepeatedReferences(string uri, int count)
    {
        var references = new JsonArray();
        for (var index = 0; index < count; index++)
        {
            references.Add((JsonNode)new JsonObject { ["$ref"] = uri });
        }
        return references;
    }

    private static ApiOperationReference Reference() =>
        ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Target");

    private static ValidationFailure ExpectFailure(Action action)
    {
        try
        {
            action();
        }
        catch (ValidationFailure failure)
        {
            return failure;
        }
        throw new InvalidOperationException("Expected a validation failure.");
    }
}
