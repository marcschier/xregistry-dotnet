// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Validation.Tests;

public class JsonSchemaUriAuthorityTests
{
    private const string External = """{"definitions":{"Target":{"type":"string"}}}""";

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task NumericReferencesDoNotDispatchDifferentIpv4Hosts(string format)
    {
        foreach (var (reference, origin) in new[]
        {
            ("https://127.1/other.json#/definitions/Target", "https://example.test/root.json"),
            ("//127.1/other.json#/definitions/Target", "https://example.test/root.json"),
            ("//user@127.1:8080/other.json#/definitions/Target", "https://example.test/root.json"),
            ("https://2130706433/other.json#/definitions/Target", "https://example.test/root.json"),
            ("https://0x7f000001/other.json#/definitions/Target", "https://example.test/root.json"),
            ("child.json#/definitions/Target", "https://127.1/root.json"),
            ("?rev=next#/definitions/Target", "https://127.1/root.json")
        })
        {
            var schema = $$$"""{"allOf":[{"$ref":"{{{reference}}}"}]}""";
            var calls = new List<string>();
            var result = await Validate(format, schema, origin, calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task CapturedNumericRootCanBeReferencedWithoutReacquisition(string format)
    {
        foreach (var reference in new[] { "#/definitions/Target", "https://127.1/root.json#/definitions/Target" })
        {
            var schema = $$$"""
                {"definitions":{"Target":{"type":"string"}},"allOf":[{"$ref":"{{{reference}}}"}]}
                """;
            var calls = new List<string>();
            var result = await Validate(format, schema, "https://127.1/root.json#stored", calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics).IsEmpty();
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task NumericRootPathsAreNormalizedWithoutChangingTheirAuthority(string format)
    {
        var schema = """
            {"definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://127.1/base/root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, "https://127.1/base/part/../root.json#stored", calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task CapturedIpvFutureIdentifierResolvesWithoutReacquisition(string format)
    {
        var schema = """
            {"$id":"https://[v1.a:~]/base/root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://[v1.a:~]/base/root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task IpvFutureResourceLookupIgnoresSchemeAndHostCaseOnly(string format)
    {
        var schema = """
            {"$id":"HTTPS://user@[VF.Host:~]:8080/Api/Root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://user@[vf.host:~]:8080/Api/Root.json#/definitions/Target"},
                      {"$ref":"https://User@[vf.host:~]:8080/Api/Root.json#/definitions/Target"},
                      {"$ref":"https://user@[vf.host:~]:8080/api/Root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://User@[vf.host:~]:8080/Api/Root.json",
            "https://user@[vf.host:~]:8080/api/Root.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task IpvFutureIdentifiersThatDifferOnlyInHostCaseConflict(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"https://[VF.Host:~]/value.json","type":"string"},
               "Second":{"$id":"https://[vf.host:~]/value.json","type":"integer"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, "https://example.test/root.json", calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task RegisteredNameResourceLookupIgnoresSchemeAndHostCaseOnly(string format)
    {
        var schema = """
            {"$id":"HTTPS://user@EXAMPLE.TEST:8080/Api/Root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://user@example.test:8080/Api/Root.json#/definitions/Target"},
                      {"$ref":"https://User@example.test:8080/Api/Root.json#/definitions/Target"},
                      {"$ref":"https://user@example.test:8080/api/Root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://User@example.test:8080/Api/Root.json",
            "https://user@example.test:8080/api/Root.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task RegisteredNameIdentifiersThatDifferOnlyInHostCaseConflict(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"HTTPS://EXAMPLE.TEST/value.json","type":"string"},
               "Second":{"$id":"https://example.test/value.json","type":"integer"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task PercentEncodedRegisteredNameLookupNormalizesOnlyTheHost(string format)
    {
        var schema = """
            {"$id":"https://user@%45XAMPLE%2etest:8080/Api/Root.json?Rev=old",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://user@example.test:8080/Api/Root.json?Rev=old#/definitions/Target"},
                      {"$ref":"https://User@example.test:8080/Api/Root.json?Rev=old#/definitions/Target"},
                      {"$ref":"https://user@example.test:8080/api/Root.json?Rev=old#/definitions/Target"},
                      {"$ref":"https://user@example.test:8080/Api/Root.json?rev=old#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://User@example.test:8080/Api/Root.json?Rev=old",
            "https://user@example.test:8080/api/Root.json?Rev=old",
            "https://user@example.test:8080/Api/Root.json?rev=old"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task HttpResourceLookupNormalizesPortsAndEmptyPaths(string format)
    {
        foreach (var (identifier, reference) in new[]
        {
            ("http://example.test", "http://example.test:/"),
            ("http://example.test:080", "http://EXAMPLE.test/"),
            ("https://User@example.test:00443?Revision=One", "https://User@EXAMPLE.test/?Revision=One"),
            ("https://example.test:00081/root.json", "https://example.test:81/root.json"),
            ("https://example.test:000/root.json", "https://example.test:0/root.json"),
            ("https://[v1.a]:443/root.json", "https://[V1.A]/root.json"),
            ("https://user@[2001:DB8::1]:00443/root.json", "https://user@[2001:db8::1]/root.json"),
            ("https://%45xample.test:443/root.json", "https://example.test/root.json")
        })
        {
            var schema = $$$"""
                {"$id":"{{{identifier}}}","definitions":{"Target":{"type":"string"}},
                 "allOf":[{"$ref":"{{{reference}}}#/definitions/Target"}]}
                """;
            var calls = new List<string>();
            var result = await Validate(format, schema, null, calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics).IsEmpty();
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EquivalentHttpPortAndEmptyPathIdentifiersConflict(string format)
    {
        foreach (var (first, second) in new[]
        {
            ("http://example.test:", "http://example.test:00080/"),
            ("https://%45xample.test:0443", "https://EXAMPLE.test/"),
            ("https://example.test:00081/value.json", "https://example.test:81/value.json"),
            ("https://[v1.a]:443/value.json", "https://[V1.A]/value.json")
        })
        {
            var schema = $$$"""
                {"definitions":{
                   "First":{"$id":"{{{first}}}","type":"string"},
                   "Second":{"$id":"{{{second}}}","type":"integer"}}
                }
                """;
            var calls = new List<string>();
            var result = await Validate(format, schema, null, calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task HttpResourceKeysPreserveUserInfoNondefaultPortsAndQueries(string format)
    {
        var schema = """
            {"$id":"https://User@example.test:443?Revision=One",
             "allOf":[{"$ref":"https://user@example.test/?Revision=One#/definitions/Target"},
                      {"$ref":"https://User@example.test:444/?Revision=One#/definitions/Target"},
                      {"$ref":"https://User@example.test/?revision=One#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://user@example.test/?Revision=One",
            "https://User@example.test:444/?Revision=One",
            "https://User@example.test/?revision=One"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task HttpResourceKeysKeepEmptyQueriesAndSchemesDistinct(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"http://example.test","type":"string"},
               "Second":{"$id":"http://example.test:?","type":"integer"},
               "Third":{"$id":"https://example.test","type":"boolean"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task LiteralDotSegmentsIdentifyTheCapturedResource(string format)
    {
        foreach (var (identifier, reference) in new[]
        {
            ("https://example.test/a/../root.json", "https://example.test/root.json"),
            ("https://example.test/a/./root.json", "https://example.test/a/root.json"),
            ("https://example.test/a//../root.json", "https://example.test/a/root.json"),
            ("https://example.test/../../root.json", "https://example.test/root.json"),
            ("https://example.test/a/..", "https://example.test/"),
            ("https://example.test/a/.?Revision=One", "https://example.test/a/?Revision=One")
        })
        {
            var schema = $$$"""
                {"$id":"{{{identifier}}}","definitions":{"Target":{"type":"string"}},
                 "allOf":[{"$ref":"{{{reference}}}#/definitions/Target"}]}
                """;
            var calls = new List<string>();
            var result = await Validate(format, schema, null, calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics).IsEmpty();
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EquivalentLiteralDotSegmentIdentifiersConflict(string format)
    {
        foreach (var (first, second) in new[]
        {
            ("https://example.test/a/../value.json", "https://example.test/value.json"),
            ("https://example.test/a/.", "https://example.test/a/")
        })
        {
            var schema = $$$"""
                {"definitions":{
                   "First":{"$id":"{{{first}}}","type":"string"},
                   "Second":{"$id":"{{{second}}}","type":"integer"}}
                }
                """;
            var calls = new List<string>();
            var result = await Validate(format, schema, null, calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task DotSegmentResourceKeysPreserveOtherPathSegmentsAndQueries(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"https://example.test/a/.../leaf?value=/../","type":"string"},
               "Second":{"$id":"https://example.test/a/leaf?value=/../","type":"integer"},
               "Third":{"$id":"https://example.test/a//leaf","type":"boolean"},
               "Fourth":{"$id":"https://example.test/a/leaf","type":"null"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EquivalentPercentEncodedRegisteredNameIdentifiersConflict(string format)
    {
        foreach (var (first, second) in new[]
        {
            ("https://%45XAMPLE%2etest/value.json", "https://example.test/value.json"),
            ("https://exa%2Fmple.test/value.json", "https://exa%2fmple.test/value.json"),
            ("https://%C3%84.example/value.json", "https://%c3%84.example/value.json")
        })
        {
            var schema = $$$"""
                {"definitions":{
                   "First":{"$id":"{{{first}}}","type":"string"},
                   "Second":{"$id":"{{{second}}}","type":"integer"}}
                }
                """;
            var calls = new List<string>();
            var result = await Validate(format, schema, null, calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
            await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task ReservedHostEscapesStayDistinctFromUnreservedHostCharacters(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"https://exa%2Fmple.test/value.json","type":"string"},
               "Second":{"$id":"https://exa.mple.test/value.json","type":"integer"}},
             "allOf":[{"$ref":"https://exa%2fmple.test/value.json"},
                      {"$ref":"https://EXA%2Emple.test/value.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EncodedNumericRegisteredNamesDoNotReuseCanonicalIpv4Resources(string format)
    {
        var schema = """
            {"$id":"https://%31%32%37.1/root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://127.1/root.json#/definitions/Target"},
                      {"$ref":"https://127.0.0.1/root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["https://127.0.0.1/root.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EncodedHostBasesPreserveTheirAuthorityForRelativeReferences(string format)
    {
        var schema = """
            {"$id":"https://User:pw@exa%2Emple.test:8080/a/b/root.json?version=1",
             "allOf":[{"$ref":"../child.json#/definitions/Target"},
                      {"$ref":"?rev=next#/definitions/Target"},
                      {"$ref":"file%2ejson#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://User:pw@exa%2Emple.test:8080/a/child.json",
            "https://User:pw@exa%2Emple.test:8080/a/b/root.json?rev=next",
            "https://User:pw@exa%2Emple.test:8080/a/b/file.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EncodedHostBaseAllowsExplicitAuthorityOverrides(string format)
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/base/root.json",
             "allOf":[{"$ref":"//Other%2Etest:8080/next.json#/definitions/Target"},
                      {"$ref":"https://normal.test/next.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://Other%2Etest:8080/next.json",
            "https://normal.test/next.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EncodedHostBaseRejectsReinterpretedNumericOverrides(string format)
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/base/root.json",
             "allOf":[{"$ref":"//127.1/next.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EncodedNumericHostBasesRetainTheirAuthoredAuthority(string format)
    {
        var schema = """
            {"$id":"https://%31%32%37.1/base/root.json",
             "allOf":[{"$ref":"child.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["https://%31%32%37.1/base/child.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EncodedHostBaseResolvesEmbeddedRelativeIdentifiersLocally(string format)
    {
        var schema = """
            {"$id":"https://EXA%2Emple.test/base/root.json",
             "definitions":{"Target":{"$id":"child.json","type":"string"}},
             "allOf":[{"$ref":"https://exa.mple.test/base/child.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("%2e")]
    [Arguments("%2E%2e")]
    [Arguments(".%2e")]
    [Arguments("%2e.")]
    public async Task EncodedHostBaseDoesNotDispatchChangedEscapedDotPaths(string segment)
    {
        var schema = $$$"""
            {"$id":"https://exa%2Emple.test/base/root.json",
             "allOf":[{"$ref":"{{{segment}}}/child.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task EncodedHostBaseWithEscapedDotAllowsAnExplicitSafeOverride()
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/base/%2e/root.json",
             "allOf":[{"$ref":"https://normal.test/next.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["https://normal.test/next.json"])).IsTrue();
    }

    [Test]
    public async Task EncodedHostBaseWithEscapedDotDoesNotDispatchRelativeReferences()
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/base/%2e/root.json",
             "allOf":[{"$ref":"child.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07", "https://exa%2Emple.test/a/%2e/root.json?old=1",
        "/safe/../child.json?next=1", "https://exa%2Emple.test/child.json?next=1")]
    [Arguments("JsonSchema/draft/2019-09", "https://user@[v1.a]:8080/a/%2e/root.json",
        "/safe/../child.json", "https://user@[v1.a]:8080/child.json")]
    [Arguments("JsonSchema/draft/2020-12", "https://%31%32%37.1:443/a/%2e/root.json",
        "/base/child.json", "https://%31%32%37.1:443/base/child.json")]
    public async Task EscapedHostBaseWithEscapedDotAllowsAbsolutePathOverrides(
        string format, string identifier, string reference, string target)
    {
        var schema = $$$"""
            {"$id":"{{{identifier}}}","allOf":[{"$ref":"{{{reference}}}#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([target])).IsTrue();
    }

    [Test]
    public async Task EscapedHostBaseWithEscapedDotResolvesAbsolutePathIdentifiersLocally()
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/a/%2e/root.json",
             "definitions":{"Target":{"$id":"/safe/../child.json","type":"string"}},
             "allOf":[{"$ref":"https://exa.mple.test/child.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task EscapedHostPathOverridesStillRejectEscapedDotSegments()
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/a/%2e/root.json",
             "allOf":[{"$ref":"/safe/%2e/child.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task OpaqueResourceLookupIgnoresSchemeCaseButPreservesTheRemainder(string format)
    {
        var schema = """
            {"$id":"URN:example:Root",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"urn:example:Root#/definitions/Target"},
                      {"$ref":"urn:example:root#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["urn:example:root"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task OpaqueIdentifiersThatDifferOnlyInSchemeCaseConflict(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"URN:example:resource","type":"string"},
               "Second":{"$id":"urn:example:resource","type":"integer"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task Ipv6ResourceLookupIgnoresSchemeAndAddressCaseOnly(string format)
    {
        var schema = """
            {"$id":"HTTPS://user@[2001:DB8::AB]:8080/Api/Root.json?Rev=old",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://user@[2001:db8::ab]:8080/Api/Root.json?Rev=old#/definitions/Target"},
                      {"$ref":"https://User@[2001:db8::ab]:8080/Api/Root.json?Rev=old#/definitions/Target"},
                      {"$ref":"https://user@[2001:db8::ab]:8080/api/Root.json?Rev=old#/definitions/Target"},
                      {"$ref":"https://user@[2001:db8::ab]:8080/Api/Root.json?rev=old#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://User@[2001:db8::ab]:8080/Api/Root.json?Rev=old",
            "https://user@[2001:db8::ab]:8080/api/Root.json?Rev=old",
            "https://user@[2001:db8::ab]:8080/Api/Root.json?rev=old"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task Ipv6IdentifiersThatDifferOnlyInAddressCaseConflict(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"HTTPS://[2001:DB8::AB]/value.json","type":"string"},
               "Second":{"$id":"https://[2001:db8::ab]/value.json","type":"integer"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task Ipv6EquivalentAddressFormsReuseCapturedResources(string format)
    {
        var schema = """
            {"$id":"https://user@[2001:0DB8:0000:0000:0000:0000:0000:00AB]:8080/Api/Root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://user@[2001:db8::ab]:8080/Api/Root.json#/definitions/Target"},
                      {"$ref":"https://user@[2001:db8::ac]:8080/Api/Root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["https://user@[2001:db8::ac]:8080/Api/Root.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task Ipv6EquivalentAddressIdentifiersConflict(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"https://[2001:0db8:0:0:0:0:0:ab]/value.json","type":"string"},
               "Second":{"$id":"https://[2001:db8::ab]/value.json","type":"integer"}}}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.duplicate_id");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/definitions/Second/$id");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task Ipv6ResourceLookupKeepsScopedAddressesDistinct(string format)
    {
        var schema = """
            {"$id":"HTTP://user@[FE80::1%251]/Api/Root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"http://user@[fe80::1%251]/Api/Root.json#/definitions/Target"},
                      {"$ref":"http://user@[fe80::1%252]/Api/Root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["http://user@[fe80::1%252]/Api/Root.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task Ipv6ResourceKeysPreserveZoneIdentifierCase(string format)
    {
        var schema = """
            {"definitions":{
               "First":{"$id":"HTTP://[FE80:0000:0000:0000:0000:0000:0000:0001%25ETH0]/value.json","type":"string"},
               "Second":{"$id":"http://[fe80::1%25eth0]/value.json","type":"integer"}},
             "allOf":[{"$ref":"http://[fe80::1%25ETH0]/value.json"},
                      {"$ref":"http://[fe80::1%25eth0]/value.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07", "URN:example:Root", "urn:example:Root", "urn:example:Other")]
    [Arguments("JsonSchema/draft/2019-09", "URN:example:Root", "urn:example:Root", "urn:example:Other")]
    [Arguments("JsonSchema/draft/2020-12", "URN:example:Root", "urn:example:Root", "urn:example:Other")]
    [Arguments("JsonSchema/draft-07", "https://%45XAMPLE%2etest/Root.json",
        "https://example.test/Root.json", "https://other.test/Other.json")]
    [Arguments("JsonSchema/draft/2019-09", "https://%45XAMPLE%2etest/Root.json",
        "https://example.test/Root.json", "https://other.test/Other.json")]
    [Arguments("JsonSchema/draft/2020-12", "https://%45XAMPLE%2etest/Root.json",
        "https://example.test/Root.json", "https://other.test/Other.json")]
    [Arguments("JsonSchema/draft-07", "HTTPS://[2001:0DB8:0:0:0:0:0:AB]/Root.json",
        "https://[2001:db8::ab]/Root.json", "https://[2001:db8::ac]/Other.json")]
    [Arguments("JsonSchema/draft/2019-09", "HTTPS://[2001:0DB8:0:0:0:0:0:AB]/Root.json",
        "https://[2001:db8::ab]/Root.json", "https://[2001:db8::ac]/Other.json")]
    [Arguments("JsonSchema/draft/2020-12", "HTTPS://[2001:0DB8:0:0:0:0:0:AB]/Root.json",
        "https://[2001:db8::ab]/Root.json", "https://[2001:db8::ac]/Other.json")]
    [Arguments("JsonSchema/draft-07", "https://example.test/base/../Root.json",
        "https://example.test/Root.json", "https://other.test/Other.json")]
    [Arguments("JsonSchema/draft/2019-09", "https://example.test/base/../Root.json",
        "https://example.test/Root.json", "https://other.test/Other.json")]
    [Arguments("JsonSchema/draft/2020-12", "https://example.test/base/../Root.json",
        "https://example.test/Root.json", "https://other.test/Other.json")]
    public async Task SchemaSelectionReusesEquivalentRootAndRetainsDistinctDependencies(
        string format, string identifier, string equivalent, string dependency)
    {
        var schema = $$$"""
            {"$id":"{{{identifier}}}","definitions":{"Value":{"type":"integer"}},
             "allOf":[{"$ref":"{{{equivalent}}}#/definitions/Value"},
                      {"$ref":"{{{dependency}}}#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await SchemaObjectSelector.SelectAsync(format, Encoding.UTF8.GetBytes(schema),
            "root.json#/definitions/Value", new SchemaObjectSelectionOptions
            {
                Validation = new DocumentValidationOptions
                {
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(External));
                    }
                }
            });

        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(result.Selection!.Json!.Value.GetProperty("type").GetString()).IsEqualTo("integer");
        await Assert.That(Encoding.UTF8.GetString(result.Selection.References[dependency].Span)).IsEqualTo(External);
        await Assert.That(calls.SequenceEqual([dependency])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task IpvFutureBaseResolvesRelativeReferencesWithItsAuthoredAuthority(string format)
    {
        var schema = """
            {"$id":"https://user@[v1.a:~]:8080/base/root.json",
             "allOf":[{"$ref":"?rev=next#/definitions/Target"},
                      {"$ref":"child.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://user@[v1.a:~]:8080/base/root.json?rev=next",
            "https://user@[v1.a:~]:8080/base/child.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task IpvFutureReferencesAndAuthorityOverridesReachTheExactTarget(string format)
    {
        var schema = """
            {"$id":"https://[v1.a:~]/base/root.json",
             "allOf":[{"$ref":"https://example.test/one.json#/definitions/Target"},
                      {"$ref":"//example.test/two.json#/definitions/Target"},
                      {"$ref":"https://[v2.name]/three.json#/definitions/Target"},
                      {"$ref":"//[v3.name]/four.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual([
            "https://example.test/one.json",
            "https://example.test/two.json",
            "https://[v2.name]/three.json",
            "https://[v3.name]/four.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task NumericOverridesOfIpvFutureBasesNeverDispatchReinterpretedHosts(string format)
    {
        var schema = """
            {"$id":"https://[v1.a]/base/root.json",
             "allOf":[{"$ref":"//127.1/other.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("%2e")]
    [Arguments("%2E%2e")]
    [Arguments(".%2e")]
    [Arguments("%2e.")]
    public async Task IpvFutureReferencesWithEscapedDotSegmentsDoNotDispatchChangedPaths(string segment)
    {
        var schema = $$$"""
            {"$id":"https://[v1.a]/base/root.json",
             "allOf":[{"$ref":"{{{segment}}}/child.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task CapturedIpvFutureIdentifierWithEscapedDotSegmentRemainsLocallyUsable()
    {
        var schema = """
            {"$id":"https://[v1.a]/base/%2e/root.json",
             "definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://[v1.a]/base/%2e/root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task IpvFutureBaseWithEscapedDotSegmentAllowsAnExplicitSafeOverride()
    {
        var schema = """
            {"$id":"https://[v1.a]/base/%2e/root.json",
             "allOf":[{"$ref":"https://example.test/child.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["https://example.test/child.json"])).IsTrue();
    }

    [Test]
    public async Task IpvFutureReferencesWithEscapedDotsWithinNamesRemainResolvable()
    {
        var schema = """
            {"$id":"https://[v1.a]/base/root.json",
             "allOf":[{"$ref":"file%2ejson#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["https://[v1.a]/base/file.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task IpvFutureVocabularyIdentifiersRemainUnresolvedAnnotations(string format)
    {
        var schema = """{"$vocabulary":{"https://[v1.a:~]/vocabulary":true},"type":"string"}""";
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task UnknownIpvFutureDialectIsUnsupportedRatherThanMalformed(string format)
    {
        var schema = """{"$schema":"https://[v1.a:~]/dialect"}""";
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Unsupported);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.dialect_unsupported");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/$schema");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task NetworkPathIdentifiersWithoutABaseAreNotAbsolute(string format)
    {
        var schema = """{"$id":"//example.test/root.json","$ref":"https://never.test/"}""";
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.id_absolute");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/$id");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("https:///missing-host")]
    [Arguments("https:/missing-authority")]
    [Arguments("//:8080/missing-host")]
    public async Task HttpReferencesWithoutAnAuthorityHostRejectBeforeAcquisition(string reference)
    {
        var schema = $$$"""{"allOf":[{"$ref":"{{{reference}}}"}]}""";
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft/2020-12", schema, "https://example.test/root.json", calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Invalid);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("schema.uri");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    public async Task RelativeIdentifierWithoutAnAbsoluteBaseDoesNotDispatchAnUnrelatedReference()
    {
        var schema = """{"$id":"nested/root.json","allOf":[{"$ref":"child.json"}]}""";
        var calls = new List<string>();
        var result = await Validate("JsonSchema/draft-07", schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task NetworkPathOverridesAnUnrepresentableAbsoluteBase(string format)
    {
        var schema = """
            {"$id":"ftp://[v1.a]/base/root.json",
             "allOf":[{"$ref":"//example.test/child.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls.SequenceEqual(["ftp://example.test/child.json"])).IsTrue();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task EmbeddedNumericAndCanonicalIpv4IdentifiersRemainDistinct(string format)
    {
        var schema = """
            {"definitions":{
               "Numeric":{"$id":"relative.json","type":"string"},
               "Ipv4":{"$id":"https://127.0.0.1/base/relative.json","type":"integer"}},
             "allOf":[{"$ref":"relative.json"},{"$ref":"https://127.0.0.1/base/relative.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, "https://127.1/base/root.json", calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task AbsoluteNumericIdentifierCanResolveWithinTheCapturedDocument(string format)
    {
        var schema = """
            {"definitions":{"Target":{"$id":"https://127.1/target.json","type":"string"}},
             "allOf":[{"$ref":"https://127.1/target.json"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, "https://example.test/root.json", calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task StandaloneNumericIdentifierCanResolveWithoutARetrievalBase(string format)
    {
        var schema = """
            {"$id":"https://127.1/root.json","definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"https://127.1/root.json#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, null, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07", "https://user@127.1:8080/base/root.json",
        "https://user@127.1:8080/base/child.json")]
    [Arguments("JsonSchema/draft/2019-09", "https://@127.1:8080/base/root.json",
        "https://@127.1:8080/base/child.json")]
    [Arguments("JsonSchema/draft/2020-12", "https://127.1:443/base/root.json",
        "https://127.1:443/base/child.json")]
    public async Task RelativeNumericIdentifierKeepsUserInfoAndPort(string format, string origin, string reference)
    {
        var schema = $$$"""
            {"definitions":{"Target":{"$id":"child.json","type":"string"}},
             "allOf":[{"$ref":"{{{reference}}}"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, origin, calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task QueryOnlyNumericIdentifierKeepsItsCapturedResourceIdentity(string format)
    {
        var schema = """
            {"$id":"?rev=canonical","definitions":{"Target":{"type":"string"}},
             "allOf":[{"$ref":"?rev=canonical#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await Validate(format, schema, "https://127.1/root.json?rev=old#stored", calls);

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
        await Assert.That(result.Diagnostics).IsEmpty();
        await Assert.That(calls).IsEmpty();
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task ExplicitSafeAuthoritiesOverrideNumericOrigins(string format)
    {
        foreach (var reference in new[]
        {
            "https://example.test/child.json#/definitions/Target",
            "//example.test/child.json#/definitions/Target"
        })
        {
            var schema = $$$"""{"allOf":[{"$ref":"{{{reference}}}"}]}""";
            var calls = new List<string>();
            var result = await Validate(format, schema, "https://127.1/root.json", calls);

            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Valid);
            await Assert.That(result.Diagnostics).IsEmpty();
            await Assert.That(calls.SequenceEqual(["https://example.test/child.json"])).IsTrue();
        }
    }

    [Test]
    [Arguments("JsonSchema/draft-07")]
    [Arguments("JsonSchema/draft/2019-09")]
    [Arguments("JsonSchema/draft/2020-12")]
    public async Task CanonicalIpv4ReferenceDoesNotReuseNumericRootDuringSelection(string format)
    {
        const string dependency = "https://127.0.0.1/root.json";
        var schema = $$$"""
            {"definitions":{"Value":{"type":"integer"}},
             "allOf":[{"$ref":"{{{dependency}}}#/definitions/Target"}]}
            """;
        var calls = new List<string>();
        var result = await SchemaObjectSelector.SelectAsync(format, Encoding.UTF8.GetBytes(schema),
            "root.json#/definitions/Value", new SchemaObjectSelectionOptions
            {
                Validation = new DocumentValidationOptions
                {
                    DocumentUri = new Uri("https://127.1/root.json#stored"),
                    ResolveReference = (uri, _) =>
                    {
                        calls.Add(uri);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(External));
                    }
                }
            });

        await Assert.That(result.Status).IsEqualTo(SchemaObjectSelectionStatus.Selected);
        await Assert.That(result.Selection!.Json!.Value.GetProperty("type").GetString()).IsEqualTo("integer");
        await Assert.That(Encoding.UTF8.GetString(result.Selection.References[dependency].Span)).IsEqualTo(External);
        await Assert.That(calls.SequenceEqual([dependency])).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NumericReferenceAuthorityWorkIsReservedBeforeResolverDispatch(bool longOrigin)
    {
        var reference = longOrigin ? "child.json" : "https://127.1/" + new string('a', 100);
        var origin = longOrigin ? "https://127.1/" + new string('a', 100) + "/root.json" : "https://example.test/root.json";
        var schema = Encoding.UTF8.GetBytes($$$"""{"allOf":[{"$ref":"{{{reference}}}"}]}""");
        var calls = 0;
        var validator = new BuiltInDocumentValidator();
        async ValueTask<DocumentValidationResult> Check(long work) =>
            await validator.ValidateAsync("JsonSchema/draft/2020-12", schema, new()
            {
                DocumentUri = new Uri(origin),
                MaxWork = work,
                ResolveReference = (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(External));
                }
            });

        long lower = 1;
        long upper = 100_000;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var result = await Check(middle);
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            if (result.Diagnostics.Single().Code == "limit.work") { lower = middle + 1; }
            else
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
                upper = middle;
            }
        }

        var before = await Check(lower - 1);
        var at = await Check(lower);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(at.Diagnostics.Single().Path).IsEqualTo("$/allOf/0/$ref");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task IpvFutureAuthorityWorkIsReservedBeforeResolverDispatch()
    {
        var authority = "[v1." + new string('a', 100) + "]";
        var schema = Encoding.UTF8.GetBytes($$$"""
            {"$id":"https://{{{authority}}}/base/root.json","$ref":"child.json"}
            """);
        var calls = 0;
        var validator = new BuiltInDocumentValidator();
        async ValueTask<DocumentValidationResult> Check(long work) =>
            await validator.ValidateAsync("JsonSchema/draft/2020-12", schema, new()
            {
                MaxWork = work,
                ResolveReference = (_, _) =>
                {
                    calls++;
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });

        long lower = 1;
        long upper = 100_000;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var result = await Check(middle);
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            if (result.Diagnostics.Single().Code == "limit.work") { lower = middle + 1; }
            else
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
                upper = middle;
            }
        }

        calls = 0;
        var before = await Check(lower - 1);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(calls).IsEqualTo(0);
        var at = await Check(lower);
        await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(at.Diagnostics.Single().Path).IsEqualTo("$/$ref");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task RegisteredNameOriginWorkIsReservedBeforeResolverDispatch()
    {
        const string shortOrigin = "https://example.test/a/root.json";
        var longOrigin = "https://example.test/" + new string('a', 120) + "/root.json";
        var schema = """{"allOf":[{"$ref":"child.json"}]}"""u8.ToArray();
        var calls = new List<string>();
        var validator = new BuiltInDocumentValidator();
        async ValueTask<DocumentValidationResult> Check(string origin, long work)
        {
            calls.Clear();
            return await validator.ValidateAsync("JsonSchema/draft/2020-12", schema, new()
            {
                DocumentUri = new Uri(origin),
                MaxWork = work,
                ResolveReference = (reference, _) =>
                {
                    calls.Add(reference);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });
        }

        async ValueTask<long> FirstDispatch(string origin)
        {
            long lower = 1;
            long upper = 100_000;
            while (lower < upper)
            {
                var middle = lower + (upper - lower) / 2;
                var result = await Check(origin, middle);
                await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
                if (result.Diagnostics.Single().Code == "limit.work")
                {
                    await Assert.That(calls).IsEmpty();
                    lower = middle + 1;
                }
                else
                {
                    await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
                    await Assert.That(calls.Count).IsEqualTo(1);
                    upper = middle;
                }
            }

            var before = await Check(origin, lower - 1);
            await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
            await Assert.That(calls).IsEmpty();
            var at = await Check(origin, lower);
            await Assert.That(at.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
            await Assert.That(calls.SequenceEqual([
                origin.Replace("root.json", "child.json", StringComparison.Ordinal)])).IsTrue();
            return lower;
        }

        var shortWork = await FirstDispatch(shortOrigin);
        var longWork = await FirstDispatch(longOrigin);
        await Assert.That(longWork - shortWork).IsEqualTo(7L * (longOrigin.Length - shortOrigin.Length));
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task RegisteredNameCaseNormalizationHasAnInclusiveWorkBudget(
        int delta, DocumentValidationStatus status)
    {
        var identifier = "HTTPS://EXAMPLE.TEST/" + new string('a', 100);
        var schema = Encoding.UTF8.GetBytes($$$"""{"$id":"{{{identifier}}}","type":"string"}""");
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new() { MaxWork = schema.Length + 2L + 4L * identifier.Length + delta });

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task HttpPortAndEmptyPathNormalizationHasAnInclusiveWorkBudget(
        int delta, DocumentValidationStatus status)
    {
        var identifier = "http://example.test:00080";
        var schema = Encoding.UTF8.GetBytes($$$"""{"$id":"{{{identifier}}}","type":"string"}""");
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new() { MaxWork = schema.Length + 2L + 4L * identifier.Length + delta });

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task LiteralDotSegmentNormalizationHasAnInclusiveWorkBudget(
        int delta, DocumentValidationStatus status)
    {
        var identifier = "http://example.test/a/../root.json";
        var schema = Encoding.UTF8.GetBytes($$$"""{"$id":"{{{identifier}}}","type":"string"}""");
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new() { MaxWork = schema.Length + 2L + 5L * identifier.Length + delta });

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    public async Task LiteralDotSegmentLookupReservesWorkBeforeResolverDispatch(int delta, bool dispatched)
    {
        var reference = "http://example.test/a/../external.json";
        var schema = Encoding.UTF8.GetBytes($$$"""{"$ref":"{{{reference}}}"}""");
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new()
            {
                MaxWork = schema.Length + 4L + 5L * reference.Length + delta,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code)
            .IsEqualTo(dispatched ? "reference.unresolved" : "limit.work");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/$ref");
        if (dispatched)
        {
            await Assert.That(calls.Count).IsEqualTo(1);
        }
        else
        {
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task OpaqueAndIpv6KeyNormalizationHaveInclusiveWorkBudgets(
        int delta, DocumentValidationStatus status)
    {
        foreach (var identifier in new[]
        {
            "URN:example:" + new string('a', 100),
            "HTTP://[2001:DB8::AB]/" + new string('a', 100)
        })
        {
            var schema = Encoding.UTF8.GetBytes($$$"""{"$id":"{{{identifier}}}","type":"string"}""");
            var result = await new BuiltInDocumentValidator().ValidateAsync(
                "JsonSchema/draft/2020-12", schema,
                new() { MaxWork = schema.Length + 2L + 4L * identifier.Length + delta });

            await Assert.That(result.Status).IsEqualTo(status);
            if (status == DocumentValidationStatus.Valid)
            {
                await Assert.That(result.Diagnostics).IsEmpty();
            }
            else
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
            }
        }
    }

    [Test]
    [Arguments(-1, DocumentValidationStatus.Indeterminate)]
    [Arguments(0, DocumentValidationStatus.Valid)]
    [Arguments(1, DocumentValidationStatus.Valid)]
    public async Task PercentEncodedHostNormalizationHasAnInclusiveWorkBudget(
        int delta, DocumentValidationStatus status)
    {
        var identifier = "https://%45xample.test/" + new string('a', 100);
        var surrogateLength = "https://xregistry.invalid/".Length + 100;
        var schema = Encoding.UTF8.GetBytes($$$"""{"$id":"{{{identifier}}}","type":"string"}""");
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new() { MaxWork = schema.Length + 4L + 8L * identifier.Length + 2L * surrogateLength + delta });

        await Assert.That(result.Status).IsEqualTo(status);
        if (status == DocumentValidationStatus.Valid)
        {
            await Assert.That(result.Diagnostics).IsEmpty();
        }
        else
        {
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("limit.work");
        }
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    public async Task PercentEncodedHostLookupReservesWorkBeforeDispatch(int delta, bool dispatched)
    {
        var reference = "https://exa%2Fmple.test/" + new string('a', 100);
        var surrogateLength = "https://xregistry.invalid/".Length + 100;
        var schema = Encoding.UTF8.GetBytes($$$"""{"$ref":"{{{reference}}}"}""");
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new()
            {
                MaxWork = schema.Length + 6L + 8L * reference.Length + 2L * surrogateLength + delta,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code)
            .IsEqualTo(dispatched ? "reference.unresolved" : "limit.work");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/$ref");
        if (dispatched)
        {
            await Assert.That(calls.SequenceEqual([reference])).IsTrue();
        }
        else
        {
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    public async Task HttpPortNormalizationReservesWorkWithoutChangingTheCallback(int delta, bool dispatched)
    {
        var reference = "http://example.test:00080";
        var schema = Encoding.UTF8.GetBytes($$$"""{"$ref":"{{{reference}}}"}""");
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new()
            {
                MaxWork = schema.Length + 4L + 4L * reference.Length + delta,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code)
            .IsEqualTo(dispatched ? "reference.unresolved" : "limit.work");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/$ref");
        if (dispatched)
        {
            await Assert.That(calls.SequenceEqual([reference])).IsTrue();
        }
        else
        {
            await Assert.That(calls).IsEmpty();
        }
    }

    [Test]
    public async Task EncodedHostBaseResolutionReservesWorkBeforeDispatch()
    {
        var directory = "https://%45xample.test/" + new string('a', 100);
        var schema = Encoding.UTF8.GetBytes($$$"""
            {"$id":"{{{directory}}}/root.json","$ref":"child.json"}
            """);
        var calls = new List<string>();
        var validator = new BuiltInDocumentValidator();

        async ValueTask<DocumentValidationResult> Check(long work)
        {
            calls.Clear();
            return await validator.ValidateAsync("JsonSchema/draft/2020-12", schema, new()
            {
                MaxWork = work,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });
        }

        long lower = 1;
        long upper = 100_000;
        var control = await Check(upper);
        await Assert.That(control.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
        await Assert.That(calls.SequenceEqual([$"{directory}/child.json"])).IsTrue();
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var result = await Check(middle);
            await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
            if (result.Diagnostics.Single().Code == "limit.work")
            {
                await Assert.That(calls).IsEmpty();
                lower = middle + 1;
            }
            else
            {
                await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
                await Assert.That(calls.SequenceEqual([$"{directory}/child.json"])).IsTrue();
                upper = middle;
            }
        }

        var before = await Check(lower - 1);
        await Assert.That(before.Diagnostics.Single().Code).IsEqualTo("limit.work");
        await Assert.That(before.Diagnostics.Single().Path).IsEqualTo("$/$ref");
        await Assert.That(calls).IsEmpty();
        foreach (var work in new[] { lower, lower + 1 })
        {
            var result = await Check(work);
            await Assert.That(result.Diagnostics.Single().Code).IsEqualTo("reference.unresolved");
            await Assert.That(calls.SequenceEqual([$"{directory}/child.json"])).IsTrue();
        }
    }

    [Test]
    [Arguments(true, 0)]
    [Arguments(false, 1)]
    public async Task EncodedHostResolutionPropagatesCancellation(bool cancelBeforeValidation, int expectedCalls)
    {
        var schema = """
            {"$id":"https://exa%2Emple.test/base/root.json",
             "allOf":[{"$ref":"one.json#/definitions/Target"},
                      {"$ref":"two.json#/definitions/Target"}]}
            """;
        using var cancellation = new CancellationTokenSource();
        if (cancelBeforeValidation) { cancellation.Cancel(); }
        var calls = new List<string>();
        await Assert.That(async () => await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", Encoding.UTF8.GetBytes(schema),
            new()
            {
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    cancellation.Cancel();
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(External));
                }
            }, cancellation.Token)).Throws<OperationCanceledException>();

        await Assert.That(calls.Count).IsEqualTo(expectedCalls);
        if (!cancelBeforeValidation)
        {
            await Assert.That(calls.SequenceEqual(["https://exa%2Emple.test/base/one.json"])).IsTrue();
        }
    }

    [Test]
    [Arguments(-1, false)]
    [Arguments(0, true)]
    [Arguments(1, true)]
    public async Task Ipv6LookupReservesWorkBeforeDispatchingTheAuthoredReference(int delta, bool dispatched)
    {
        var reference = "https://[2001:0DB8:0:0:0:0:0:AB]/" + new string('a', 100);
        var schema = Encoding.UTF8.GetBytes($$$"""{"$ref":"{{{reference}}}"}""");
        var calls = new List<string>();
        var result = await new BuiltInDocumentValidator().ValidateAsync(
            "JsonSchema/draft/2020-12", schema,
            new()
            {
                MaxWork = schema.Length + 4L + 4L * reference.Length + delta,
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(null);
                }
            });

        await Assert.That(result.Status).IsEqualTo(DocumentValidationStatus.Indeterminate);
        await Assert.That(result.Diagnostics.Single().Code)
            .IsEqualTo(dispatched ? "reference.unresolved" : "limit.work");
        await Assert.That(result.Diagnostics.Single().Path).IsEqualTo("$/$ref");
        if (dispatched)
        {
            await Assert.That(calls.SequenceEqual([reference])).IsTrue();
        }
        else
        {
            await Assert.That(calls).IsEmpty();
        }
    }

    private static ValueTask<DocumentValidationResult> Validate(string format, string schema, string? origin,
        List<string> calls) =>
        new BuiltInDocumentValidator().ValidateAsync(format, Encoding.UTF8.GetBytes(schema),
            new DocumentValidationOptions
            {
                DocumentUri = origin is null ? null : new Uri(origin),
                ResolveReference = (uri, _) =>
                {
                    calls.Add(uri);
                    return ValueTask.FromResult<ReadOnlyMemory<byte>?>(Encoding.UTF8.GetBytes(External));
                }
            });
}
