// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ProtobufUriAuthorityTests
{
    [Test]
    [Arguments("https://127.1/types.proto")]
    [Arguments("//127.1/types.proto")]
    [Arguments("https://2130706433/types.proto")]
    [Arguments("https://0x7f000001/types.proto")]
    [Arguments("https://0177.0.0.1/types.proto")]
    public async Task GrpcImportsDoNotDispatchReinterpretedNumericHosts(string reference)
    {
        var calls = 0;
        var result = await Resolve(reference, new Uri("https://example.test/root.proto"), (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; message Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("types.proto")]
    [Arguments("/types.proto")]
    public async Task GrpcRelativeImportsRespectAnAuthoredNumericOrigin(string reference)
    {
        var calls = 0;
        var result = await Resolve(reference, new Uri("https://127.1/root.proto"), (_, _) =>
        {
            calls++;
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; message Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("https://example.test/types.proto")]
    [Arguments("//example.test/types.proto")]
    public async Task GrpcExplicitAuthoritiesOverrideAnUnrepresentableOrigin(string reference)
    {
        var calls = new List<string>();
        var result = await Resolve(reference, new Uri("https://127.1/root.proto"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; message Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual(["https://example.test/types.proto"])).IsTrue();
    }

    [Test]
    public async Task GrpcCanonicalIpv4ImportDoesNotAliasTheNumericOrigin()
    {
        var calls = new List<string>();
        var result = await Resolve("https://127.0.0.1/root.proto", new Uri("https://127.1/root.proto"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; message Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/root.proto"])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GrpcExactAuthoredNumericRootImportsDetectCyclesWithoutReacquisition(bool transitive)
    {
        var calls = new List<string>();
        var reference = transitive ? "https://example.test/child.proto" : "https://127.1/root.proto";
        var result = await Resolve(reference, new Uri("https://127.1/root.proto#stored"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                "syntax='proto3'; import 'https://127.1/root.proto';"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.cycle");
        await Assert.That(calls.SequenceEqual(transitive
            ? ["https://example.test/child.proto"] : Array.Empty<string>())).IsTrue();
    }

    [Test]
    public async Task ProtobufSelectionAcquiresCanonicalIpv4InsteadOfReusingTheNumericRoot()
    {
        var calls = new List<string>();
        const string dependency = "https://127.0.0.1/root.proto";
        var result = await SchemaObjectSelector.SelectAsync("Protobuf/3", """
            syntax='proto3'; import 'https://127.0.0.1/root.proto'; message Local { Row row = 1; }
            """u8.ToArray(), "root.proto#Local", new SchemaObjectSelectionOptions
            {
                Validation = new DocumentValidationOptions
                {
                    DocumentUri = new Uri("https://127.1/root.proto"),
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; message Row {}"u8.ToArray());
                    }
                }
            });

        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(result.Selection!.TypeName).IsEqualTo("Local");
        await Assert.That(result.Selection.References.ContainsKey(dependency)).IsTrue();
        await Assert.That(calls.SequenceEqual([dependency])).IsTrue();
    }

    [Test]
    [Arguments("#section", "https://example.test/root.proto#section")]
    [Arguments("child.proto#section", "https://example.test/child.proto#section")]
    public async Task GrpcRelativeImportFragmentsReachTheExplicitResolver(string reference, string expected)
    {
        var calls = new List<string>();
        var result = await Resolve(reference, new Uri("https://example.test/root.proto"), (uri, _) =>
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3'; message Row {}"u8.ToArray());
        });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual([expected])).IsTrue();
    }

    private static ValueTask<ApiOperationResolutionResult> Resolve(string reference, Uri documentUri,
        ApiOperationDocumentDependencyResolver resolver)
    {
        var source = "syntax='proto3'; import '" + reference + "'; service S { rpc Get(Row) returns(Row); }";
        return ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain", Encoding.UTF8.GetBytes(source),
            ApiOperationReference.Parse("/apigroups/g/apis/a#services/S/operations/Get"), documentUri, resolver);
    }
}
