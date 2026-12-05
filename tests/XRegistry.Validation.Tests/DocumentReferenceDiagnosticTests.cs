// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class DocumentReferenceDiagnosticTests
{
    private const string UserInfo = "example-user" + ":" + "example-password";
    private const string Reference = "https://" + UserInfo + "@schemas.test/source?token=example-token";
    private const string Detail = "No explicitly supplied schema resolves the reference.";

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task UnresolvedJsonSchemaReferencesDoNotEchoTheirValues(string format)
    {
        string? requested = null;
        var calls = 0;
        var result = await new BuiltInDocumentValidator().ValidateAsync(format,
            Encoding.UTF8.GetBytes("{\"$ref\":\"" + Reference + "#/$defs/record\"}"),
            new()
            {
                ResolveReference = (reference, _) =>
                {
                    requested = reference;
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                },
            });

        var diagnostic = result.Diagnostics.Single();
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(diagnostic.Code).IsEqualTo("reference.unresolved");
        await Assert.That(diagnostic.Path).IsEqualTo("$/$ref");
        await Assert.That(diagnostic.Detail).IsEqualTo(Detail);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(requested).IsEqualTo(Reference);
    }

    [Test]
    public async Task UnresolvedReferenceWithoutResolverDoesNotEchoItsValue()
    {
        var result = await new BuiltInDocumentValidator().ValidateAsync("JsonSchema/draft/2020-12",
            Encoding.UTF8.GetBytes("{\"$ref\":\"" + Reference + "#/$defs/record\"}"));

        var diagnostic = result.Diagnostics.Single();
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(diagnostic.Code).IsEqualTo("reference.unresolved");
        await Assert.That(diagnostic.Path).IsEqualTo("$/$ref");
        await Assert.That(diagnostic.Detail).IsEqualTo(Detail);
    }

    [Test]
    public async Task UnresolvedSchemaSelectionDoesNotEchoTheReference()
    {
        string? requested = null;
        var result = await SchemaObjectSelector.SelectAsync("JsonSchema/draft/2020-12",
            Encoding.UTF8.GetBytes("{\"$ref\":\"" + Reference + "#/$defs/record\"}"),
            "https://schemas.test/root", new()
            {
                Validation = new()
                {
                    ResolveReference = (reference, _) =>
                    {
                        requested = reference;
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                    },
                },
            });

        var diagnostic = result.Diagnostics.Single();
        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Indeterminate);
        await Assert.That(result.Selection).IsNull();
        await Assert.That(diagnostic.Code).IsEqualTo("reference.unresolved");
        await Assert.That(diagnostic.Path).IsEqualTo("$/$ref");
        await Assert.That(diagnostic.Detail).IsEqualTo(Detail);
        await Assert.That(requested).IsEqualTo(Reference);
    }

    [Test]
    public async Task UnresolvedProtobufImportsDoNotEchoTheirNames()
    {
        string? requested = null;
        var result = await new BuiltInDocumentValidator().ValidateAsync("Protobuf/3",
            """syntax="proto3"; import "private-name.proto"; message M {}"""u8.ToArray(),
            new()
            {
                ResolveReference = (reference, _) =>
                {
                    requested = reference;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                },
            });

        var diagnostic = result.Diagnostics.Single();
        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(diagnostic.Code).IsEqualTo("reference.unresolved");
        await Assert.That(diagnostic.Path).IsEqualTo("$/import");
        await Assert.That(diagnostic.Detail).IsEqualTo(Detail);
        await Assert.That(requested).IsEqualTo("private-name.proto");
    }
}
