// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ProtobufCtypeOptionTests
{
    [Test]
    [Arguments("Protobuf/2", "STRING")]
    [Arguments("Protobuf/2", "CORD")]
    [Arguments("Protobuf/3", "STRING")]
    [Arguments("Protobuf/3", "CORD")]
    [Arguments("gRPC/proto3", "STRING")]
    [Arguments("gRPC/proto3", "CORD")]
    public async Task NonRepeatedBytesAcceptSupportedCtypeValues(string format, string value)
    {
        var source = Document(format, $"optional bytes data=1 [ctype={value}];");
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("CORD")]
    [Arguments("STRING_PIECE")]
    public async Task Proto2StringFieldsAcceptDeclaredCtypeValues(string value)
    {
        var source = "syntax='proto2'; message Root { " +
            $"optional string single=1 [ctype={value}]; repeated string many=2 [ctype={value}]; }}";
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "Protobuf/2", Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("Protobuf/3", "CORD")]
    [Arguments("Protobuf/3", "STRING_PIECE")]
    [Arguments("gRPC/proto3", "CORD")]
    [Arguments("gRPC/proto3", "STRING_PIECE")]
    public async Task Proto3StringFieldsAcceptDeclaredCtypeValues(string format, string value)
    {
        var source = Document(format,
            $"string single=1 [ctype={value}]; repeated string many=2 [ctype={value}];");
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("Protobuf/2")]
    [Arguments("Protobuf/3")]
    [Arguments("gRPC/proto3")]
    public async Task NonRepeatedBytesWithoutCtypeRemainValid(string format)
    {
        var source = Document(format, "optional bytes data=1;");
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(source));

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("'CORD'")]
    [Arguments("'CO' 'RD'")]
    [Arguments("1")]
    [Arguments("UNKNOWN")]
    [Arguments("true")]
    public async Task CtypeRequiresDeclaredEnumIdentifiers(string value)
    {
        foreach (var syntax in new[] { 2, 3 })
        {
            var source = Document($"Protobuf/{syntax}", $"optional bytes data=1 [ctype={value}];");
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                $"Protobuf/{syntax}", Encoding.UTF8.GetBytes(source));

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("protobuf.option");
        }
    }

    [Test]
    [Arguments("ctype=STRING,ctype=CORD")]
    [Arguments("ctype=CORD,ctype=CORD")]
    public async Task CtypeRemainsSingularWithinAField(string options)
    {
        foreach (var syntax in new[] { 2, 3 })
        {
            var source = Document($"Protobuf/{syntax}", $"optional bytes data=1 [{options}];");
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                $"Protobuf/{syntax}", Encoding.UTF8.GetBytes(source));

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("protobuf.option");
        }
    }

    [Test]
    [Arguments("option ctype=CORD; message Root {}")]
    [Arguments("message Root { option ctype=CORD; }")]
    [Arguments("message Root { oneof choice { option ctype=CORD; bytes data=1; } }")]
    [Arguments("enum E { option ctype=CORD; ZERO=0; }")]
    [Arguments("enum E { ZERO=0 [ctype=CORD]; }")]
    [Arguments("service S { option ctype=CORD; }")]
    [Arguments("message Root {} service S { rpc Get(Root) returns (Root) { option ctype=CORD; } }")]
    public async Task CtypeIsOnlyAFieldOption(string declarations)
    {
        foreach (var syntax in new[] { 2, 3 })
        {
            var source = $"syntax='proto{syntax}'; {declarations}";
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                $"Protobuf/{syntax}", Encoding.UTF8.GetBytes(source));

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("protobuf.option_scope");
        }
    }

    [Test]
    [Arguments("CORD", DocumentValidationStatus.Valid)]
    [Arguments("UNKNOWN", DocumentValidationStatus.Invalid)]
    public async Task ImportedGrpcFilesRetainCtypeValidation(string value, DocumentValidationStatus expected)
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
                        $"syntax='proto3'; package dep; message Record {{ bytes data=1 [ctype={value}]; }}"));
                }
            });

        await Assert.That(requests).IsEqualTo(1);
        await Assert.That(result.Status).IsEqualTo(expected);
        if (expected == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics.Count).IsEqualTo(0);
        }
        else
        {
            await Assert.That(result.Diagnostics[0].Code).IsEqualTo("protobuf.option");
        }
    }

    private static string Document(string format, string field)
    {
        var syntax = format == "Protobuf/2" ? 2 : 3;
        var service = format == "gRPC/proto3" ? " service S { rpc Get(Root) returns (Root); }" : "";
        return $"syntax='proto{syntax}'; message Root {{ {field} }}{service}";
    }
}
