// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class AvroIdlScopedUriRegressionTests
{
    private const string ScopedRoot = "http://user@[fe80::1%251]/api/root.avdl?rev=old#stored";
    private const string UnscopedRoot = "http://user@[fe80::1]/api/root.avdl?rev=old";

    [Test]
    [Arguments("http://user@[fe80::1%251]/api/root.avdl", "http://user@[fe80::1%251]/api/")]
    [Arguments("http://@[fe80::1%251]/api/root.avdl", "http://@[fe80::1%251]/api/")]
    [Arguments("http://:test@[fe80::1%251]/api/root.avdl", "http://:test@[fe80::1%251]/api/")]
    [Arguments("http://[fe80::1%251]/api/root.avdl", "http://[fe80::1%251]/api/")]
    [Arguments("https://user@example.test/api/root.avdl", "https://user@example.test/api/")]
    public async Task SelectionRetainsAuthorityAcrossRepeatedTransitiveImports(string root, string directory)
    {
        var calls = new List<string>();
        var bridge = directory + "sub/bridge.avdl";
        var types = directory + "sub/types.avdl";
        var result = await ApiOperationDocumentResolver.ResolveAsync("AvroIDL/1.12.0", "text/plain", """
            protocol Root {
              import idl "sub/bridge.avdl";
              import idl "sub/types.avdl";
              import idl "sub/types.avdl";
              Row Get();
            }
            """u8.ToArray(), Target(), new Uri(root), (uri, _) =>
            {
                calls.Add(uri);
                var source = uri == bridge ? """import idl "types.avdl";""" :
                    uri == types ? "record Row { string value; }" :
                    throw new InvalidOperationException("Unexpected dependency: " + uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(source));
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Diagnostic).IsNull();
        await Assert.That(result.Operation.GetProperty("response").GetString()).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual([bridge, types])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SelectionDetectsScopedRootCyclesWithoutReacquisition(bool transitive)
    {
        var calls = new List<string>();
        var reference = transitive ? "child.avdl" : "root.avdl?rev=old";
        var source = $$"""protocol Root { import idl "{{reference}}"; string Get(); }""";
        var result = await ApiOperationDocumentResolver.ResolveAsync("AvroIDL/1.12.0", "text/plain",
            Encoding.UTF8.GetBytes(source), Target(), new Uri(ScopedRoot), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                    """import idl "root.avdl?rev=old";"""u8.ToArray());
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("dependency.cycle");
        await Assert.That(calls.SequenceEqual(transitive
            ? ["http://user@[fe80::1%251]/api/child.avdl"] : Array.Empty<string>())).IsTrue();
    }

    [Test]
    [Arguments("?rev=old", "http://user@[fe80::1%251]/api/?rev=old")]
    [Arguments("?rev=new", "http://user@[fe80::1%251]/api/?rev=new")]
    [Arguments("#section", "http://user@[fe80::1%251]/api/#section")]
    public async Task ValidationResolvesRepeatedImportsAgainstScopedContainingDirectory(
        string reference, string expectedUri)
    {
        var calls = new List<string>();
        var source = $$"""
            protocol Root { import schema "{{reference}}"; import schema "{{reference}}"; Row Get(); }
            """;
        var result = await new BuiltInDocumentValidator().ValidateAsync("AvroIDL/1.12.0",
            Encoding.UTF8.GetBytes(source), new DocumentValidationOptions
            {
                DocumentUri = new Uri(ScopedRoot),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(
                        """{"type":"record","name":"Row","fields":[]}"""u8.ToArray());
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([expectedUri])).IsTrue();
    }

    [Test]
    public async Task ScopeFreeImportDoesNotAliasTheScopedSource()
    {
        var calls = new List<string>();
        var source = $$"""
            protocol Root { import idl "{{UnscopedRoot}}"; Row Get(); }
            """;
        var result = await ApiOperationDocumentResolver.ResolveAsync("AvroIDL/1.12.0", "text/plain",
            Encoding.UTF8.GetBytes(source), Target(), new Uri(ScopedRoot), (uri, _) =>
            {
                calls.Add(uri);
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>("record Row {}"u8.ToArray());
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("response").GetString()).IsEqualTo("Row");
        await Assert.That(calls.SequenceEqual([UnscopedRoot])).IsTrue();
    }

    [Test]
    public async Task MissingScopeFreeImportDoesNotReuseTheScopedSource()
    {
        var source = $$"""
            protocol Root { import idl "{{UnscopedRoot}}"; string Get(); }
            """;
        var result = await ApiOperationDocumentResolver.ResolveAsync("AvroIDL/1.12.0", "text/plain",
            Encoding.UTF8.GetBytes(source), Target(), new Uri(ScopedRoot));

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Indeterminate);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("reference.unresolved");
    }

    private static ApiOperationReference Target() =>
        ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Get");
}
