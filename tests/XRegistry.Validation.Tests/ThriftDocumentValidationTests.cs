// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public sealed class ThriftDocumentValidationTests
{
    [Test]
    [Arguments("text/plain; charset=iso-8859-1", DocumentValidationStatus.Valid)]
    [Arguments("text/plain", DocumentValidationStatus.Invalid)]
    [Arguments("application/json", DocumentValidationStatus.Unsupported)]
    public async Task BuiltInThriftValidationUsesDeclaredMediaTypeAndCharset(
        string mediaType, DocumentValidationStatus expected)
    {
        var source = System.Text.Encoding.Latin1.GetBytes("const string Greeting = 'Caf\u00e9'; service Catalog { void Read() }");
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift", source,
            new() { DocumentContentType = mediaType });
        await Assert.That(result.Status).IsEqualTo(expected);
    }

    [Test]
    [Arguments("typedef i32 Counter; struct Record { 1: Counter count }", DocumentValidationStatus.Valid, null)]
    [Arguments("struct Record { 1: Missing field }", DocumentValidationStatus.Invalid, "thrift.type")]
    [Arguments("service A extends B {} service B extends A {}", DocumentValidationStatus.Invalid, "thrift.extends")]
    public async Task ValidatesThriftDocumentsWithoutAnOperationSelector(string source,
        DocumentValidationStatus status, string? code)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("thrift", Encoding.UTF8.GetBytes(source));
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(ApiOperationDocumentResolver.Capabilities.SupportsApiDocumentValidation).IsFalse();
    }

    [Test]
    [Arguments("allowed", DocumentValidationStatus.Valid, null, 1)]
    [Arguments("missing", DocumentValidationStatus.Indeterminate, "reference.unresolved", 1)]
    [Arguments("denied", DocumentValidationStatus.Indeterminate, "dependency.denied", 1)]
    [Arguments("limited", DocumentValidationStatus.Indeterminate, "limit.references", 0)]
    public async Task ValidatesIncludesOnlyThroughTheSuppliedCallbackWithinBudget(string scenario,
        DocumentValidationStatus status, string? code, int expectedRequests)
    {
        var requests = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift",
            "include 'common.thrift' struct Record { 1: common.Counter count }"u8.ToArray(), new()
            {
                DocumentUri = new Uri("https://registry.example/idl/entry.thrift"),
                MaxReferences = scenario == "limited" ? 0 : 1,
                ResolveReference = (uri, _) =>
                {
                    requests.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(scenario switch
                    {
                        "allowed" => "typedef i64 Counter"u8.ToArray(),
                        "denied" => throw new UnauthorizedAccessException("No read grant."),
                        _ => (ReadOnlyMemory<byte>?)null
                    });
                }
            });
        await Assert.That(result.Status).IsEqualTo(status);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(code);
        await Assert.That(requests.Count).IsEqualTo(expectedRequests);
        if (expectedRequests > 0) { await Assert.That(requests.Single()).IsEqualTo("https://registry.example/idl/common.thrift"); }
    }

    [Test]
    [Arguments(3, true, DocumentValidationStatus.Indeterminate)]
    [Arguments(4, true, DocumentValidationStatus.Valid)]
    [Arguments(3, false, DocumentValidationStatus.Indeterminate)]
    [Arguments(4, false, DocumentValidationStatus.Valid)]
    public async Task CachedThriftIncludesStillCountTheirDescendantsAgainstDepth(int maxDepth, bool shorterFirst,
        DocumentValidationStatus expected)
    {
        var requests = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift",
            shorterFirst ? "include 'shared.thrift' include 'branch.thrift'"u8.ToArray()
                : "include 'branch.thrift' include 'shared.thrift'"u8.ToArray(), new()
                {
                    DocumentUri = new Uri("https://registry.example/idl/entry.thrift"),
                    MaxDepth = maxDepth,
                    ResolveReference = (uri, _) =>
                    {
                        requests.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri switch
                        {
                            "https://registry.example/idl/shared.thrift" => "include 'leaf.thrift'"u8.ToArray(),
                            "https://registry.example/idl/leaf.thrift" => "typedef i32 Counter"u8.ToArray(),
                            "https://registry.example/idl/branch.thrift" => "include 'shared.thrift'"u8.ToArray(),
                            _ => throw new InvalidOperationException("Unexpected include URI.")
                        });
                    }
                });
        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code)
            .IsEqualTo(expected == DocumentValidationStatus.Valid ? null : "limit.depth");
        await Assert.That(requests.Select(static uri => uri[(uri.LastIndexOf('/') + 1)..]).SequenceEqual(shorterFirst
            ? ["shared.thrift", "leaf.thrift", "branch.thrift"]
            : maxDepth == 3 ? ["branch.thrift", "shared.thrift"] : ["branch.thrift", "shared.thrift", "leaf.thrift"])).IsTrue();
    }

    [Test]
    [Arguments(3, false, DocumentValidationStatus.Indeterminate)]
    [Arguments(3, true, DocumentValidationStatus.Indeterminate)]
    [Arguments(4, false, DocumentValidationStatus.Valid)]
    [Arguments(4, true, DocumentValidationStatus.Valid)]
    public async Task CachedThriftTypedefsStillCountTowardsMaximumDepth(int maxDepth, bool shortestFirst,
        DocumentValidationStatus expected)
    {
        var source = shortestFirst
            ? "typedef i32 A; typedef list<A> B; typedef B C; typedef C D;"u8.ToArray()
            : "typedef C D; typedef B C; typedef list<A> B; typedef i32 A;"u8.ToArray();
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift", source, new() { MaxDepth = maxDepth });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code)
            .IsEqualTo(expected == DocumentValidationStatus.Valid ? null : "limit.depth");
    }

    [Test]
    [Arguments(3, DocumentValidationStatus.Indeterminate)]
    [Arguments(4, DocumentValidationStatus.Valid)]
    public async Task ThriftServiceInheritanceCountsAllAncestorsAgainstDepth(int maxDepth, DocumentValidationStatus expected)
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift",
            "service D extends C {} service C extends B {} service B extends A {} service A { void Get() }"u8.ToArray(),
            new() { MaxDepth = maxDepth });

        await Assert.That(result.Status).IsEqualTo(expected);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code)
            .IsEqualTo(expected == DocumentValidationStatus.Valid ? null : "limit.depth");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuiltInThriftIncludeSearchDoesNotFallBackToUriResolution(bool denied)
    {
        var sourceUri = new Uri("file:///idl/app/entry.thrift");
        var requested = new List<(Uri, string)>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift",
            "include 'common.thrift' typedef common.Counter Count"u8.ToArray(), new()
            {
                DocumentUri = sourceUri,
                ResolveReference = (_, _) => throw new InvalidOperationException("The URI resolver must not run."),
                ResolveThriftInclude = (origin, path, _) =>
                {
                    requested.Add((origin, path));
                    if (denied) { throw new UnauthorizedAccessException(); }
                    return ValueTask.FromResult<ApiOperationDependencyDocument?>(new(
                        "typedef i32 Counter"u8.ToArray(), "text/plain")
                    { EffectiveUri = "file:///idl/search/common.thrift" });
                }
            });

        await Assert.That(requested.SequenceEqual([(sourceUri, "common.thrift")])).IsTrue();
        await Assert.That(result.Status).IsEqualTo(denied ? DocumentValidationStatus.Indeterminate : DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.SingleOrDefault()?.Code).IsEqualTo(denied ? "dependency.denied" : null);
    }

    [Test]
    public async Task CancellationDoesNotWaitForAnUnresponsiveThriftIncludeResolver()
    {
        using var cancellation = new CancellationTokenSource();
        var pending = new TaskCompletionSource<ReadOnlyMemory<byte>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validation = new BuiltInDocumentValidator().ValidateAsync("Thrift",
            "include 'common.thrift' struct Record { 1: common.Counter count }"u8.ToArray(), new()
            {
                DocumentUri = new Uri("https://registry.example/idl/entry.thrift"),
                ResolveReference = (uri, _) =>
                {
                    requested.SetResult(uri);
                    return new ValueTask<ReadOnlyMemory<byte>?>(pending.Task);
                }
            }, cancellation.Token).AsTask();

        try
        {
            await Assert.That(await requested.Task.WaitAsync(TimeSpan.FromSeconds(2)))
                .IsEqualTo("https://registry.example/idl/common.thrift");
            cancellation.Cancel();
            await Assert.That(async () => await validation.WaitAsync(TimeSpan.FromSeconds(2)))
                .Throws<OperationCanceledException>();
            await Assert.That(pending.Task.IsCompleted).IsFalse();
        }
        finally
        {
            pending.TrySetResult("typedef i64 Counter"u8.ToArray());
        }
    }

    [Test]
    public async Task RejectsMalformedUtf8InBareIdlValidation()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("Thrift", new byte[] { 0xff });
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("thrift.encoding");
    }
}
