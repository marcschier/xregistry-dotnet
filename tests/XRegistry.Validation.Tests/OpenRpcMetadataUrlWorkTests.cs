// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class OpenRpcMetadataUrlWorkTests
{
    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(1)]
    public async Task MetadataUrlScanChargesTheInclusiveWorkBudget(int delta)
    {
        const string url = "https://example.test/docs";
        using var document = JsonDocument.Parse("""{"url":"https://example.test/docs"}""");
        var budget = new ValidationContext(new() { MaxWork = url.Length + 1L + delta }, CancellationToken.None);

        if (delta < 0)
        {
            var failure = ExpectFailure(() =>
                ApiOperationDocumentResolver.ValidateOpenRpcUrl(document.RootElement, "url", "$/docs", budget));
            await Assert.That(failure.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("limit.work");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo("$/docs/url");
            return;
        }

        ApiOperationDocumentResolver.ValidateOpenRpcUrl(document.RootElement, "url", "$/docs", budget);
        if (delta > 0) { budget.Work(1, "$/remaining"); }
        var exhausted = ExpectFailure(() => budget.Work(1, "$/after"));
        await Assert.That(exhausted.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(exhausted.Diagnostic.Code).IsEqualTo("limit.work");
        await Assert.That(exhausted.Diagnostic.Path).IsEqualTo("$/after");
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate, "limit.work")]
    [Arguments(0, DocumentValidationStatus.Invalid, "document.url")]
    public async Task MetadataUrlWorkIsReservedBeforeSyntaxValidation(
        int delta, DocumentValidationStatus status, string code)
    {
        const string url = "https://example.test/a b";
        using var document = JsonDocument.Parse("""{"url":"https://example.test/a b"}""");
        var budget = new ValidationContext(new() { MaxWork = url.Length + 1L + delta }, CancellationToken.None);

        var failure = ExpectFailure(() =>
            ApiOperationDocumentResolver.ValidateOpenRpcUrl(document.RootElement, "url", "$/docs", budget));
        await Assert.That(failure.Status).IsEqualTo(status);
        await Assert.That(failure.Diagnostic.Code).IsEqualTo(code);
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("$/docs/url");
    }

    [Test]
    public async Task MetadataUrlWorkCountsDecodedCharacters()
    {
        const string url = "https://example.test/a";
        using var document = JsonDocument.Parse("""{"url":"https://example.test/\u0061"}""");
        var budget = new ValidationContext(new() { MaxWork = url.Length + 1L }, CancellationToken.None);

        ApiOperationDocumentResolver.ValidateOpenRpcUrl(document.RootElement, "url", "$/docs", budget);
        var exhausted = ExpectFailure(() => budget.Work(1, "$/after"));
        await Assert.That(exhausted.Diagnostic.Code).IsEqualTo("limit.work");
        await Assert.That(exhausted.Diagnostic.Path).IsEqualTo("$/after");
    }

    [Test]
    public async Task MetadataUrlScanHonorsCancellation()
    {
        using var document = JsonDocument.Parse("""{"url":"https://example.test/docs"}""");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var budget = new ValidationContext(new(), cancellation.Token);

        await Assert.That(() =>
            ApiOperationDocumentResolver.ValidateOpenRpcUrl(document.RootElement, "url", "$/docs", budget))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task MissingOptionalMetadataUrlDoesNotConsumeWork()
    {
        using var document = JsonDocument.Parse("{}");
        var budget = new ValidationContext(new() { MaxWork = 1 }, CancellationToken.None);

        ApiOperationDocumentResolver.ValidateOpenRpcUrl(document.RootElement, "url", "$/docs", budget);
        budget.Work(1, "$/remaining");
        var exhausted = ExpectFailure(() => budget.Work(1, "$/after"));
        await Assert.That(exhausted.Diagnostic.Code).IsEqualTo("limit.work");
        await Assert.That(exhausted.Diagnostic.Path).IsEqualTo("$/after");
    }

    [Test]
    [Arguments("method", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("method", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("method", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("inline-tag", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("inline-tag", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("inline-tag", 220, ApiOperationResolutionStatus.Indeterminate)]
    [Arguments("referenced-tag", 1, ApiOperationResolutionStatus.Selected)]
    [Arguments("referenced-tag", 160, ApiOperationResolutionStatus.Ambiguous)]
    [Arguments("referenced-tag", 220, ApiOperationResolutionStatus.Indeterminate)]
    public async Task ReusedDocumentationUrlsShareTheResolutionWorkBudget(
        string scope, int occurrences, ApiOperationResolutionStatus expected)
    {
        const string methodUri = "https://allowed.test/method";
        const string tagUri = "https://allowed.test/tag";
        var documentation = new JsonObject { ["url"] = "https://example.test/" + new string('a', 50_000) };
        var method = new JsonObject { ["name"] = "Target", ["params"] = new JsonArray() };
        byte[]? tagBytes = null;
        switch (scope)
        {
            case "method":
                method["externalDocs"] = documentation;
                break;
            case "inline-tag":
                method["tags"] = new JsonArray(new JsonObject
                {
                    ["name"] = "tag",
                    ["externalDocs"] = documentation
                });
                break;
            case "referenced-tag":
                tagBytes = Encoding.UTF8.GetBytes(new JsonObject
                {
                    ["name"] = "tag",
                    ["externalDocs"] = documentation
                }.ToJsonString());
                method["tags"] = new JsonArray(new JsonObject { ["$ref"] = tagUri });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scope));
        }

        var native = method.ToJsonString();
        var methodBytes = Encoding.UTF8.GetBytes(native);
        var methods = new JsonArray();
        for (var index = 0; index < occurrences; index++)
        {
            methods.Add((JsonNode)new JsonObject { ["$ref"] = methodUri });
        }
        var document = new JsonObject
        {
            ["openrpc"] = "1.4.0",
            ["info"] = new JsonObject { ["title"] = "API", ["version"] = "1" },
            ["methods"] = methods
        };
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("OpenRPC/1.4", "application/json",
            Encoding.UTF8.GetBytes(document.ToJsonString()),
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Target"),
            resolveReference: (uri, token) =>
            {
                token.ThrowIfCancellationRequested();
                calls.Add(uri);
                return uri switch
                {
                    methodUri => ValueTask.FromResult<ReadOnlyMemory<byte>?>(methodBytes),
                    tagUri when tagBytes is not null => ValueTask.FromResult<ReadOnlyMemory<byte>?>(tagBytes),
                    _ => throw new InvalidOperationException("Unexpected dependency " + uri)
                };
            });

        await Assert.That(result.Status).IsEqualTo(expected);
        string[] expectedCalls = scope == "referenced-tag" ? [methodUri, tagUri] : [methodUri];
        await Assert.That(calls.SequenceEqual(expectedCalls)).IsTrue();
        if (expected == ApiOperationResolutionStatus.Selected)
        {
            await Assert.That(result.Diagnostic).IsNull();
            await Assert.That(result.Operation.GetRawText()).IsEqualTo(native);
            await Assert.That(result.DocumentPath).IsEqualTo("$");
            await Assert.That(result.DocumentUri!.AbsoluteUri).IsEqualTo(methodUri);
        }
        else
        {
            await Assert.That(result.Operation.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.DocumentPath).IsNull();
            var diagnostic = result.Diagnostic ?? throw new InvalidOperationException("Expected a diagnostic.");
            await Assert.That(diagnostic.Code).IsEqualTo(
                expected == ApiOperationResolutionStatus.Ambiguous ? "selection.ambiguous" : "limit.work");
            if (expected == ApiOperationResolutionStatus.Indeterminate)
            {
                await Assert.That(diagnostic.Path).IsEqualTo(
                    scope == "inline-tag" ? "$/tags/0/externalDocs/url" : "$/externalDocs/url");
            }
        }
    }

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
