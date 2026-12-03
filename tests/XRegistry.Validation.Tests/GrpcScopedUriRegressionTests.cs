// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class GrpcScopedUriRegressionTests
{
    private const string ScopedRoot = "http://user@[fe80::1%251]/api/root.proto?rev=old";

    [Test]
    [Arguments("http://user@[fe80::1%251]/api/root.proto", "http://user@[fe80::1%251]/api/")]
    [Arguments("http://@[fe80::1%251]/api/root.proto", "http://@[fe80::1%251]/api/")]
    [Arguments("http://[fe80::1%251]/api/root.proto", "http://[fe80::1%251]/api/")]
    [Arguments("https://user@example.test/api/root.proto", "https://user@example.test/api/")]
    public async Task UriBasedGrpcMappingPreservesAuthorityAcrossRepeatedTransitiveImports(string root, string directory)
    {
        var calls = new List<string>();
        var bridge = directory + "sub/bridge.proto";
        var types = directory + "sub/types.proto";
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain", """
            syntax='proto3'; import 'sub/bridge.proto'; import 'sub/types.proto';
            service S { rpc Get(p.Row) returns(p.Row); }
            """u8.ToArray(), Target(), new Uri(root), (uri, _) =>
            {
                calls.Add(uri);
                var source = uri == bridge ? "syntax='proto3'; import public 'types.proto';" :
                    uri == types ? "syntax='proto3'; package p; message Row {}" :
                    throw new InvalidOperationException("Unexpected dependency: " + uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(source));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.GrpcOperation!.RequestType).IsEqualTo("p.Row");
        await Assert.That(result.GrpcOperation.ResponseType).IsEqualTo("p.Row");
        await Assert.That(calls.SequenceEqual([bridge, types])).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task GrpcSelectionDetectsScopedRootCyclesWithoutReacquisition(bool transitive, bool rootHasFragment)
    {
        var calls = new List<string>();
        var import = transitive ? "child.proto" : "?rev=old";
        var source = "syntax='proto3'; import '" + import + "'; message Row {} " +
            "service S { rpc Get(Row) returns(Row); }";
        var root = rootHasFragment ? ScopedRoot + "#stored" : ScopedRoot;
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            Encoding.UTF8.GetBytes(source), Target(), new Uri(root), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    "syntax='proto3'; import 'root.proto?rev=old';"u8.ToArray());
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.cycle");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(transitive
            ? ["http://user@[fe80::1%251]/api/child.proto"] : Array.Empty<string>())).IsTrue();
    }

    [Test]
    public async Task UriBasedGrpcMappingRetainsScopedAuthorityForQueryAndFragmentImports()
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/proto3", """
            syntax='proto3'; import '?rev=new'; import '#section';
            message Row {} service S { rpc Get(Row) returns(Row); }
            """u8.ToArray(), new DocumentValidationOptions
            {
                DocumentUri = new Uri(ScopedRoot),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>("syntax='proto3';"u8.ToArray());
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "http://user@[fe80::1%251]/api/root.proto?rev=new",
            "http://user@[fe80::1%251]/api/root.proto?rev=old#section"
        ])).IsTrue();
    }

    [Test]
    public async Task ProtobufSelectionRetainsScopedDependencyAndSharesItsRoot()
    {
        var calls = new List<string>();
        const string dependency = "http://user@[fe80::1%251]/api/child.proto";
        var result = await SchemaObjectSelector.SelectAsync("Protobuf/3", """
            syntax='proto3'; import 'child.proto';
            message Root { Child child=1; }
            """u8.ToArray(), "root.proto#Root", new SchemaObjectSelectionOptions
            {
                Validation = new DocumentValidationOptions
                {
                    DocumentUri = new Uri("http://user@[fe80::1%251]/api/root.proto"),
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == dependency
                            ? "syntax='proto3'; import 'root.proto'; message Child { Root parent=1; }"u8.ToArray()
                            : null);
                    }
                }
            });

        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(result.Selection!.TypeName).IsEqualTo("Root");
        await Assert.That(result.Selection.References.ContainsKey(dependency)).IsTrue();
        await Assert.That(calls.SequenceEqual([dependency])).IsTrue();
    }

    [Test]
    public async Task GrpcSelectionReportsDeniedScopedDependency()
    {
        var calls = new List<string>();
        var result = await ApiOperationDocumentResolver.ResolveAsync("gRPC/proto3", "text/plain",
            "syntax='proto3'; import 'child.proto'; service S {}"u8.ToArray(), Target(), new Uri(ScopedRoot),
            (uri, _) =>
            {
                calls.Add(uri);
                throw new UnauthorizedAccessException("Denied by caller policy.");
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Denied);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.denied");
        await Assert.That(result.GrpcOperation).IsNull();
        await Assert.That(calls.SequenceEqual(["http://user@[fe80::1%251]/api/child.proto"])).IsTrue();
    }

    private static ApiOperationReference Target() =>
        ApiOperationReference.Parse("/apigroups/g/apis/a#services/S/operations/Get");
}
