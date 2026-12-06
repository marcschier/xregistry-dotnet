// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class AvroIdlUriAuthorityTests
{
    [Test]
    [Arguments("https://127.1/types.avdl")]
    [Arguments("//127.1/types.avdl")]
    [Arguments("https://2130706433/types.avdl")]
    [Arguments("https://0x7f000001/types.avdl")]
    [Arguments("https://0177.0.0.1/types.avdl")]
    public async Task NumericRegisteredNameImportsAreNotDispatchedAsIpv4(string reference)
    {
        var calls = 0;
        var result = await Resolve(reference, new Uri("https://example.test/root.avdl"), (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("types.avdl")]
    [Arguments("/types.avdl")]
    public async Task RelativeImportsPreserveTheAuthoredNumericOrigin(string reference)
    {
        var calls = 0;
        var result = await Resolve(reference, new Uri("https://127.1/root.avdl"), (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://example.test/types.avdl")]
    [Arguments("//example.test/types.avdl")]
    public async Task ExplicitAuthoritiesOverrideAnUnrepresentableNumericOrigin(string reference)
    {
        var calls = new List<string>();
        var result = await Resolve(reference, new Uri("https://127.1/root.avdl"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("response").GetString()).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual(["https://example.test/types.avdl"])).IsTrue();
    }

    [Test]
    public async Task CanonicalIpv4ImportDoesNotAliasAnOriginAuthoredAsARegisteredName()
    {
        var calls = new List<string>();
        var result = await Resolve("https://127.0.0.1/root.avdl", new Uri("https://127.1/root.avdl"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("response").GetString()).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/root.avdl"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExactAuthoredNumericRootImportsDetectCyclesWithoutReacquisition(bool transitive)
    {
        var calls = new List<string>();
        var reference = transitive ? "https://example.test/child.avdl" : "https://127.1/root.avdl";
        var result = await Resolve(reference, new Uri("https://127.1/root.avdl#stored"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                """import idl "https://127.1/root.avdl";"""u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.cycle");
        await Assert.That(calls.SequenceEqual(transitive
            ? ["https://example.test/child.avdl"] : Array.Empty<string>())).IsTrue();
    }

    private static ValueTask<ApiOperationResolutionResult> Resolve(string reference, Uri documentUri,
        ApiOperationDocumentDependencyResolver resolver)
    {
        var source = $$"""protocol Root { import idl "{{reference}}"; Row Get(); }""";
        return ApiOperationDocumentResolver.ResolveAsync("AvroIDL/1.12.0", "text/plain", Encoding.UTF8.GetBytes(source),
            ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Get"), documentUri, resolver);
    }
}
