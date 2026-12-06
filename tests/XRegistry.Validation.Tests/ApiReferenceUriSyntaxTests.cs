// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class ApiReferenceUriSyntaxTests
{
    private static readonly string[] s_registryPointerTokens = ["apigroups", "g", "apis", "a"];

    [Test]
    [Arguments("apigroups/g/apis/a")]
    [Arguments("../apigroups/g/apis/a")]
    [Arguments("//example.test/apigroups/g/apis/a")]
    [Arguments("/apigroups/g/apis/a%GG")]
    [Arguments("/apigroups/g/apis/a?doc")]
    [Arguments("/apigroups/g/apis")]
    [Arguments("/apigroups/g/apis/a/versions")]
    [Arguments("/apigroups/g/apis/a/meta")]
    [Arguments("/apigroups/g/apis/a$details")]
    [Arguments("/apigroups/g/apis/a/versions/%2F")]
    [Arguments("https://example.test/a b")]
    public async Task EntityPrefixMustBeAnAbsoluteUrlOrRootedXid(string prefix)
    {
        await Assert.That(() => ApiOperationReference.Parse(prefix + "#operations/Get")).Throws<FormatException>();
    }

    [Test]
    [Arguments("/apigroups/g%3A1/apis/a/versions/2")]
    [Arguments("https://example.test/catalog/apigroups/g/apis/a$details")]
    public async Task ValidEntityPrefixIsPreservedBeforeOperationDecoding(string prefix)
    {
        var parsed = ApiOperationReference.Parse(prefix + "#operations/Get%3A1");
        await Assert.That(parsed.EntityReference).IsEqualTo(prefix);
        await Assert.That(parsed.Selector.Tokens.SequenceEqual(["operations", "Get:1"])).IsTrue();
    }

    [Test]
    public async Task RawNewlineMustNotBeAcceptedInAnOperationLocator()
    {
        await Assert.That(() => ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Get\n"))
            .Throws<FormatException>();
    }

    [Test]
    public async Task PercentEscapeMustNotAcceptWhitespaceAsAHexDigit()
    {
        await Assert.That(() => ApiOperationReference.Parse("/apigroups/g/apis/a#operations/Get% A"))
            .Throws<FormatException>();
    }

    [Test]
    [Arguments(0x00)]
    [Arguments(0x01)]
    [Arguments(0x09)]
    [Arguments(0x0a)]
    [Arguments(0x0d)]
    [Arguments(0x1f)]
    [Arguments(0x20)]
    [Arguments(0x22)]
    [Arguments(0x3c)]
    [Arguments(0x3e)]
    [Arguments(0x5b)]
    [Arguments(0x5c)]
    [Arguments(0x5d)]
    [Arguments(0x5e)]
    [Arguments(0x60)]
    [Arguments(0x7b)]
    [Arguments(0x7c)]
    [Arguments(0x7d)]
    [Arguments(0x7f)]
    [Arguments(0x80)]
    public async Task RawNonFragmentCharactersAreRejectedInEveryReferenceForm(int codePoint)
    {
        var character = (char)codePoint;
        var references = new[]
        {
            $"/apigroups/g/apis/a#operations/Get{character}",
            $"/apigroups/g/apis/a#/paths/~1test/get{character}",
            $"#/apigroups/g/apis/a:operations/Get{character}",
            $"#/apigroups/g{character}/apis/a:operations/Get"
        };

        foreach (var reference in references)
        {
            await Assert.That(() => ApiOperationReference.Parse(reference)).Throws<FormatException>();
        }
    }

    [Test]
    [Arguments("%")]
    [Arguments("%0")]
    [Arguments("%GG")]
    [Arguments("%0g")]
    [Arguments("%g0")]
    [Arguments("%+0")]
    [Arguments("%-1")]
    [Arguments("% 1")]
    [Arguments("%1 ")]
    [Arguments("%\t1")]
    [Arguments("%1\t")]
    [Arguments("%\n1")]
    public async Task PercentEscapesRequireTwoAsciiHexDigitsInBothReferenceForms(string invalidEscape)
    {
        var references = new[]
        {
            $"/apigroups/g/apis/a#operations/Get{invalidEscape}",
            $"#/apigroups/g/apis/a:operations/Get{invalidEscape}",
            $"#/apigroups/g{invalidEscape}/apis/a:operations/Get"
        };

        foreach (var reference in references)
        {
            await Assert.That(() => ApiOperationReference.Parse(reference)).Throws<FormatException>();
        }
    }

    [Test]
    [Arguments("%00", "\0")]
    [Arguments("%09", "\t")]
    [Arguments("%0A", "\n")]
    [Arguments("%20", " ")]
    [Arguments("%22", "\"")]
    [Arguments("%3C", "<")]
    [Arguments("%3E", ">")]
    [Arguments("%5B", "[")]
    [Arguments("%5C", "\\")]
    [Arguments("%5D", "]")]
    [Arguments("%5E", "^")]
    [Arguments("%60", "`")]
    [Arguments("%7B", "{")]
    [Arguments("%7C", "|")]
    [Arguments("%7D", "}")]
    [Arguments("%7F", "\u007f")]
    [Arguments("%C2%80", "\u0080")]
    [Arguments("%23", "#")]
    [Arguments("%3A", ":")]
    [Arguments("%252F", "%2F")]
    public async Task PercentEncodedFragmentDataIsDecodedOnceInBothReferenceForms(string encoded, string decoded)
    {
        var ordinary = ApiOperationReference.Parse($"/apigroups/g/apis/a#operations/Get{encoded}");
        var documentView = ApiOperationReference.Parse($"#/apigroups/g{encoded}/apis/a:operations/Get{encoded}");

        await Assert.That(ordinary.Selector.Tokens[^1]).IsEqualTo("Get" + decoded);
        await Assert.That(documentView.Selector.Tokens[^1]).IsEqualTo("Get" + decoded);
        await Assert.That(documentView.RegistryEntityPointer![1]).IsEqualTo("g" + decoded);
    }

    [Test]
    public async Task RawRfcFragmentDelimitersAndTildeEscapesRemainValid()
    {
        const string token = "aAZ09-._!$&'()*+,;=:@?";
        var reference = ApiOperationReference.Parse($"/apigroups/g/apis/a#operations/{token}~0~1");

        await Assert.That(reference.Selector.Kind).IsEqualTo(ApiOperationSelectorKind.Operation);
        await Assert.That(reference.Selector.Tokens[^1]).IsEqualTo(token + "~/");
    }

    [Test]
    [Arguments("/%61pigroups/g/apis/a")]
    [Arguments("%2Fapigroups%2Fg%2Fapis%2Fa")]
    [Arguments("/apigroups%2Fg/apis/a")]
    public async Task DocumentViewRecognizesPercentEncodedRegistryPointerPrefix(string encodedPointer)
    {
        var reference = ApiOperationReference.Parse($"#{encodedPointer}:operations/Get");

        await Assert.That(reference.EntityReference).IsNull();
        await Assert.That(reference.RegistryEntityPointer!.SequenceEqual(s_registryPointerTokens))
            .IsTrue();
        await Assert.That(reference.Selector.Tokens[^1]).IsEqualTo("Get");
    }

    [Test]
    public async Task DocumentViewSeparatesBeforeDecodingEncodedPointerAndSelectorData()
    {
        var reference = ApiOperationReference.Parse("#%2Fapigroups%2Fg%3A1%2Fapis%2Fa:operations/Get%3A1");

        await Assert.That(reference.RegistryEntityPointer![1]).IsEqualTo("g:1");
        await Assert.That(reference.Selector.Tokens[^1]).IsEqualTo("Get:1");
    }

    [Test]
    [Arguments("#%2Fother%2Fg%2Fapis%2Fa:operations/Get")]
    [Arguments("#%2Fapigroups%2Fg%2Fapis%2Fa")]
    [Arguments("#%2Fapigroups%2Fg%2Fapis%2Fa:")]
    [Arguments("#%2Fapigroups%2Fg%2Fapis%2Fa%3Aoperations/Get")]
    public async Task DocumentViewStillRequiresApiPointerAndLiteralSeparator(string reference)
    {
        await Assert.That(() => ApiOperationReference.Parse(reference)).Throws<FormatException>();
    }

    [Test]
    [Arguments("OpenAPI/3.0", "openapi", "3.0.4")]
    [Arguments("OpenAPI/3.1", "openapi", "3.1.1")]
    [Arguments("Swagger/2.0", "swagger", "2.0")]
    public async Task SupportedHttpProfilesSelectJsonPointerOperations(string format, string versionField, string version)
    {
        var document = $$"""
            {
              "{{versionField}}": "{{version}}",
              "paths": {
                "/test": {
                  "get": {
                    "responses": {
                      "200": { "description": "ok" }
                    }
                  }
                }
              }
            }
            """;
        var reference = ApiOperationReference.Parse("/apigroups/g/apis/a#/paths/~1test/get");

        var result = await ApiOperationDocumentResolver.ResolveAsync(format, "application/json",
            Encoding.UTF8.GetBytes(document), reference);

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Selected);
        await Assert.That(result.Operation.GetProperty("responses").GetProperty("200").GetProperty("description").GetString())
            .IsEqualTo("ok");
    }

    [Test]
    [Arguments("OpenRPC/1.4", "application/json")]
    [Arguments("AvroProtocol/1.12.0", "application/json")]
    [Arguments("Smithy/2.0", "application/json")]
    [Arguments("gRPC/proto3", "text/plain")]
    [Arguments("GraphQL/September2025", "text/plain")]
    [Arguments("WSDL/1.1", "application/xml")]
    [Arguments("WSDL/2.0", "application/xml")]
    public async Task OtherSupportedProfilesRejectJsonPointerSelectors(string format, string contentType)
    {
        var acquisitionCount = 0;
        var reference = ApiOperationReference.Parse("/apigroups/g/apis/a#/paths/~1test/get");
        var result = await ApiOperationDocumentResolver.ResolveAsync(format, contentType, "{}"u8.ToArray(), reference,
            resolveReference: (_, _) =>
            {
                acquisitionCount++;
                return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
            });

        await Assert.That(result.Status).IsEqualTo(ApiOperationResolutionStatus.Unsupported);
        await Assert.That(result.Diagnostic!.Code).IsEqualTo("selector.unsupported");
        await Assert.That(acquisitionCount).IsEqualTo(0);
    }

    [Test]
    [Arguments("%C0%AF")]
    [Arguments("%E2%28%A1")]
    [Arguments("%ED%A0%80")]
    [Arguments("%F4%90%80%80")]
    [Arguments("%FF")]
    [Arguments("%C3")]
    public async Task InvalidPercentEncodedUtf8RemainsRejected(string invalidUtf8)
    {
        await Assert.That(() => ApiOperationReference.Parse($"/apigroups/g/apis/a#operations/Get{invalidUtf8}"))
            .Throws<FormatException>();
        await Assert.That(() => ApiOperationReference.Parse($"#/apigroups/g{invalidUtf8}/apis/a:operations/Get"))
            .Throws<FormatException>();
    }
}
