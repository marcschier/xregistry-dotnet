// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ProtobufJstypeDefaultCompatibilityTests
{
    [Test]
    [Arguments("Protobuf/2", "int32")]
    [Arguments("Protobuf/2", "bool")]
    [Arguments("Protobuf/2", "string")]
    [Arguments("Protobuf/2", "bytes")]
    [Arguments("Protobuf/2", "Child")]
    [Arguments("Protobuf/2", "E")]
    [Arguments("Protobuf/3", "int32")]
    [Arguments("Protobuf/3", "bool")]
    [Arguments("Protobuf/3", "string")]
    [Arguments("Protobuf/3", "bytes")]
    [Arguments("Protobuf/3", "Child")]
    [Arguments("Protobuf/3", "E")]
    [Arguments("gRPC/proto3", "int32")]
    [Arguments("gRPC/proto3", "bool")]
    [Arguments("gRPC/proto3", "string")]
    [Arguments("gRPC/proto3", "bytes")]
    [Arguments("gRPC/proto3", "Child")]
    [Arguments("gRPC/proto3", "E")]
    public async Task DefaultJsTypeIsAcceptedForNon64BitFields(string format, string type)
    {
        var source = Document(format, $"optional {type} value=1 [jstype=JS_NORMAL];");
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("Protobuf/2")]
    [Arguments("Protobuf/3")]
    [Arguments("gRPC/proto3")]
    public async Task DefaultJsTypeIsAcceptedOnOneofAndRepeatedFields(string format)
    {
        var source = Document(format,
            "oneof choice { string text=1 [jstype=JS_NORMAL]; } repeated bool flags=2 [jstype=JS_NORMAL];");
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ImportedGrpcFilesRetainDefaultJsTypeCompatibility()
    {
        var requests = 0;
        var source = """
            syntax='proto3';
            import 'dependency.proto';
            message Root { .dep.Record child=1; }
            service S { rpc Get(Root) returns (Root); }
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("gRPC/proto3",
            Encoding.UTF8.GetBytes(source), new()
            {
                ResolveReference = (reference, _) =>
                {
                    if (reference != "dependency.proto")
                    {
                        throw new InvalidOperationException("An unexpected dependency was requested.");
                    }
                    requests++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(
                        "syntax='proto3'; package dep; message Record { int32 value=1 [jstype=JS_NORMAL]; }"));
                }
            });

        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    private static string Document(string format, string field)
    {
        var syntax = format == "Protobuf/2" ? 2 : 3;
        var service = format == "gRPC/proto3" ? " service S { rpc Get(Root) returns (Root); }" : "";
        return $"syntax='proto{syntax}'; enum E {{ ZERO=0; }} message Child {{}} message Root {{ {field} }}{service}";
    }
}
