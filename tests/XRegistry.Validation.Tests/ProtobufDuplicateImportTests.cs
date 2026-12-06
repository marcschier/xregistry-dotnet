// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ProtobufDuplicateImportTests
{
    private static readonly Uri RootUri = new("https://example.test/root.proto");

    [Test]
    [Arguments("Protobuf/2", 2, "'dep.proto'", "'dep.proto'")]
    [Arguments("Protobuf/2", 2, "public 'dep.proto'", "weak 'dep.proto'")]
    [Arguments("Protobuf/3", 3, "'de' 'p.proto'", "public 'dep.proto'")]
    [Arguments("gRPC/proto3", 3, "weak 'de\\x70.proto'", "'dep.proto'")]
    [Arguments("gRPC/proto3", 3, "public 'dep.proto'", "public 'dep.proto'")]
    public async Task DuplicateSourceImportsAreRejectedBeforeDependencyAcquisition(
        string format, int syntax, string first, string second)
    {
        var source = Source(format, syntax, $"import {first}; import {second};");
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        await AssertInvalidAsync(format, source, Resolve);
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("Protobuf/2", 2)]
    [Arguments("Protobuf/3", 3)]
    [Arguments("gRPC/proto3", 3)]
    public async Task DuplicateImportsInAcquiredSourceAreRejectedBeforeItsDependencies(
        string format, int syntax)
    {
        var source = Source(format, syntax, "import 'child.proto';");
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                uri is "child.proto" or "https://example.test/child.proto"
                    ? Encoding.UTF8.GetBytes("syntax='proto3'; import 'missing.proto'; import weak 'missing.proto';")
                    : null);
        }

        await AssertInvalidAsync(format, source, Resolve);
        await Assert.That(calls.SequenceEqual([
            format == "gRPC/proto3" ? "https://example.test/child.proto" : "child.proto",
            "https://example.test/child.proto"
        ])).IsTrue();
    }

    [Test]
    [Arguments("Protobuf/2", 2)]
    [Arguments("Protobuf/3", 3)]
    [Arguments("gRPC/proto3", 3)]
    public async Task SourceImportNamesRemainCaseSensitive(string format, int syntax)
    {
        var source = Source(format, syntax, "import 'dep.proto'; import 'Dep.proto';");
        var calls = new List<string>();
        ValueTask<ReadOnlyMemory<byte>?> Resolve(string uri, CancellationToken _)
        {
            calls.Add(uri);
            return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                Encoding.UTF8.GetBytes($"syntax='proto{syntax}';"));
        }

        var options = new DocumentValidationOptions { DocumentUri = RootUri, ResolveReference = Resolve };
        var validation = await new BuiltInDocumentValidator().ValidateAsync(format, source, options);
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(validation.Diagnostics).IsEmpty();

        if (format == "gRPC/proto3")
        {
            var selection = await ApiOperationDocumentResolver.ResolveAsync(format, "text/plain", source, Target(),
                RootUri, (uri, cancellationToken) => Resolve(uri, cancellationToken));
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
            await Assert.That(selection.GrpcOperation!.RequestType).IsEqualTo("Row");
        }
        else
        {
            var selection = await SchemaObjectSelector.SelectAsync(format, source, RootUri + "#Row",
                new() { Validation = options });
            await Assert.That(selection.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
            await Assert.That(selection.Selection!.TypeName).IsEqualTo("Row");
        }

        await Assert.That(calls.SequenceEqual([
            format == "gRPC/proto3" ? "https://example.test/dep.proto" : "dep.proto",
            format == "gRPC/proto3" ? "https://example.test/Dep.proto" : "Dep.proto",
            "https://example.test/dep.proto", "https://example.test/Dep.proto"
        ])).IsTrue();
    }

    [Test]
    [Arguments("Protobuf/2", 2)]
    [Arguments("Protobuf/3", 3)]
    [Arguments("gRPC/proto3", 3)]
    public async Task DuplicateSourceImportChecksRespectTheInclusiveWorkBudget(string format, int syntax)
    {
        var name = new string('a', 8192) + ".proto";
        var source = Source(format, syntax, $"import '{name}'; import '{name}';");
        var validator = new BuiltInDocumentValidator();
        long lower = 1;
        long upper = 200000;
        while (lower < upper)
        {
            var work = lower + (upper - lower) / 2;
            var result = await validator.ValidateAsync(format, source, new() { MaxWork = work });
            if (result.Status == DocumentValidationStatus.Invalid)
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("protobuf.import");
                upper = work;
            }
            else
            {
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
                lower = work + 1;
            }
        }

        var before = await validator.ValidateAsync(format, source, new() { MaxWork = lower - 1 });
        var at = await validator.ValidateAsync(format, source, new() { MaxWork = lower });
        await Assert.That(before.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/import");
        await Assert.That(at.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("protobuf.import");
    }

    private static byte[] Source(string format, int syntax, string imports) =>
        Encoding.UTF8.GetBytes($"syntax='proto{syntax}'; {imports} message Row {{}} " +
            (format == "gRPC/proto3" ? "service S { rpc Get(Row) returns(Row); }" : ""));

    private static ApiOperationReference Target() =>
        ApiOperationReference.Parse("/apigroups/g/apis/a#services/S/operations/Get");

    private static async Task AssertInvalidAsync(string format, byte[] source, DocumentReferenceResolver resolve)
    {
        var options = new DocumentValidationOptions { DocumentUri = RootUri, ResolveReference = resolve };
        var validation = await new BuiltInDocumentValidator().ValidateAsync(format, source, options);
        await Assert.That(validation.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(validation.Diagnostics.Single().Code).IsEqualTo("protobuf.import");

        if (format == "gRPC/proto3")
        {
            var selection = await ApiOperationDocumentResolver.ResolveAsync(format, "text/plain", source, Target(),
                RootUri, (uri, cancellationToken) => resolve(uri, cancellationToken));
            await Assert.That(selection.Status).IsEqualTo(ApiOperationResolutionStatus.Invalid);
            await Assert.That(selection.Diagnostic!.Code).IsEqualTo("protobuf.import");
            await Assert.That(selection.GrpcOperation).IsNull();
        }
        else
        {
            var selection = await SchemaObjectSelector.SelectAsync(format, source, RootUri + "#Row",
                new() { Validation = options });
            await Assert.That(selection.Status).IsEqualTo(SchemaObjectSelectionStatus.Invalid);
            await Assert.That(selection.Diagnostics.Single().Code).IsEqualTo("protobuf.import");
            await Assert.That(selection.Selection).IsNull();
        }
    }
}
