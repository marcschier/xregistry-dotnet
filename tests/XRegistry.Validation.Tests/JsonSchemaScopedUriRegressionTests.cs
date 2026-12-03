// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class JsonSchemaScopedUriRegressionTests
{
    private const string ScopedRoot = "http://user@[fe80::1%251]/api/root.json?rev=old";
    private const string UnscopedRoot = "http://user@[fe80::1]/api/root.json?rev=old";
    private const string ExternalTarget = """{"definitions":{"Target":{"type":"string"}}}""";

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task RelativeDependenciesRetainScopedAuthorityAndShareRepeatedReferences(string format)
    {
        foreach (var (root, query, child) in new[]
        {
            ("http://user@[fe80::1%251]/api/root.json?rev=old#stored",
                "http://user@[fe80::1%251]/api/root.json?rev=new",
                "http://user@[fe80::1%251]/api/child.json"),
            ("http://@[fe80::1%251]/api/root.json?rev=old#stored",
                "http://@[fe80::1%251]/api/root.json?rev=new",
                "http://@[fe80::1%251]/api/child.json"),
            ("http://[fe80::1%251]/api/root.json?rev=old#stored",
                "http://[fe80::1%251]/api/root.json?rev=new",
                "http://[fe80::1%251]/api/child.json"),
            ("https://user@example.test/api/root.json?rev=old#stored",
                "https://user@example.test/api/root.json?rev=new",
                "https://user@example.test/api/child.json")
        })
        {
            var calls = new List<string>();
            var result = await new BuiltInDocumentValidator().ValidateAsync(format, """
                {"allOf":[{"$ref":"?rev=new#/definitions/Target"},
                          {"$ref":"?rev=new#/definitions/Target"},
                          {"$ref":"child.json#/definitions/Target"}]}
                """u8.ToArray(), new DocumentValidationOptions
                {
                    DocumentUri = new Uri(root),
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == query || uri == child
                            ? Encoding.UTF8.GetBytes(ExternalTarget) : null);
                    }
                });

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics).IsEmpty();
            await Assert.That(calls.SequenceEqual([query, child])).IsTrue();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09", "")]
    [Arguments("JsonSchema/draft/2019-09", "#")]
    [Arguments("JsonSchema/draft/2020-12", "")]
    [Arguments("JsonSchema/draft/2020-12", "#")]
    public async Task EmptyAndFragmentOnlyIdsKeepTheScopedDependencyBase(string format, string id)
    {
        var calls = new List<string>();
        var schema = $$"""{"$id":"{{id}}","allOf":[{"$ref":"child.json#/definitions/Target"}]}""";
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(schema),
            new DocumentValidationOptions
            {
                DocumentUri = new Uri(ScopedRoot + "#stored"),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(ExternalTarget));
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["http://user@[fe80::1%251]/api/child.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task QueryOnlyIdRegistersScopedAliasAndUsesItForDependencies(string format)
    {
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, """
            {"$id":"?rev=canonical","definitions":{"Target":{"type":"integer"}},
             "allOf":[{"$ref":"?rev=canonical#/definitions/Target"},
                      {"$ref":"child.json#/definitions/Target"}]}
            """u8.ToArray(), new DocumentValidationOptions
            {
                DocumentUri = new Uri(ScopedRoot),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(ExternalTarget));
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["http://user@[fe80::1%251]/api/child.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task ScopeFreeReferenceDoesNotReuseTheScopedSourceWithoutAResolver(string format)
    {
        var schema = $$$"""
            {"definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"{{{UnscopedRoot}}}#/definitions/Target"}]}
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(schema),
            new DocumentValidationOptions { DocumentUri = new Uri(ScopedRoot) });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task SchemaSelectionAcquiresScopeFreeDocumentInsteadOfReusingScopedRoot(string format)
    {
        var calls = new List<string>();
        var schema = $$$"""
            {"definitions":{"Value":{"type":"integer"}},
             "allOf":[{"$ref":"{{{UnscopedRoot}}}#/definitions/Target"}]}
            """;
        var result = await SchemaObjectSelector.SelectAsync(format, Encoding.UTF8.GetBytes(schema),
            "root.json#/definitions/Value", new SchemaObjectSelectionOptions
            {
                Validation = new DocumentValidationOptions
                {
                    DocumentUri = new Uri(ScopedRoot),
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(uri == UnscopedRoot
                            ? Encoding.UTF8.GetBytes(ExternalTarget) : null);
                    }
                }
            });

        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(result.Selection!.JsonPointer).IsEqualTo("/definitions/Value");
        await Assert.That(result.Selection.Json!.Value.GetProperty("type").GetString()).IsEqualTo("integer");
        await Assert.That(Encoding.UTF8.GetString(result.Selection.References[UnscopedRoot].Span)).IsEqualTo(ExternalTarget);
        await Assert.That(calls.SequenceEqual([UnscopedRoot])).IsTrue();
    }
}
