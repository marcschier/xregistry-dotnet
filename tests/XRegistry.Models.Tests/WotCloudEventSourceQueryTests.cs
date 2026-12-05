// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class WotCloudEventSourceQueryTests
{
    [Test]
    [Arguments("https://Factory.example/a%2fb?site=north+west#f?x",
        "https://Factory.example/a%2fb?wotid=urn:thing:%252F%3B%2B;wotversion=1.0.0;site=north+west#f?x", "site=north+west")]
    [Arguments("../line?#", "../line?wotid=urn:thing:%252F%3B%2B;wotversion=1.0.0#", "")]
    [Arguments("#", "?wotid=urn:thing:%252F%3B%2B;wotversion=1.0.0#", "")]
    public async Task CompleteSourcePreservesAuthoredUriAndPlacesStandardizedParametersFirst(
        string source, string expected, string additional)
    {
        const string id = "urn:thing:%2F;+";
        var encoded = WotCloudEventSourceQuery.EncodeSource(source, id, "1.0.0");
        await Assert.That(encoded).IsEqualTo(expected);
        var parsed = WotCloudEventSourceQuery.ParseSource(encoded);
        await Assert.That(parsed.WotId).IsEqualTo(id);
        await Assert.That(parsed.VersionId).IsEqualTo("1.0.0");
        await Assert.That(parsed.AdditionalParameters).IsEqualTo(additional);
    }

    [Test]
    [Arguments("line?wotid=existing")]
    [Arguments("line?site=north;wotversion=1")]
    [Arguments("line?site=%ZZ")]
    [Arguments("line#two#fragments")]
    public async Task CompleteSourceEncoderRejectsMalformedUrisAndExistingStandardizedParameters(string source)
    {
        var failure = await Assert.That(() => WotCloudEventSourceQuery.EncodeSource(source, "urn:thing:one"))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid-source");
    }

    [Test]
    [Arguments("line?site=north#wotid=urn:thing:one")]
    [Arguments("line?wotid=urn:thing:one;site=%ZZ")]
    public async Task CompleteSourceParserRejectsMissingIdentityAndMalformedUriSyntax(string source)
    {
        var failure = await Assert.That(() => WotCloudEventSourceQuery.ParseSource(source)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid-source");
    }

    [Test]
    public async Task CompleteSourceChecksCombinedQueryAndCompleteReferenceLimits()
    {
        var wotId = new string('a', 16_376);
        var queryTooLong = await Assert.That(() => WotCloudEventSourceQuery.EncodeSource("line?ab", wotId))
            .Throws<RegistryException>();
        await Assert.That(queryTooLong!.Diagnostic.Code).IsEqualTo("limit.source-query");

        var prefix = new string('x', 32_768 - "?wotid=x".Length);
        var atLimit = WotCloudEventSourceQuery.EncodeSource(prefix, "x");
        await Assert.That(WotCloudEventSourceQuery.ParseSource(atLimit).WotId).IsEqualTo("x");
        var sourceTooLong = await Assert.That(() => WotCloudEventSourceQuery.EncodeSource(prefix + "x", "x"))
            .Throws<RegistryException>();
        await Assert.That(sourceTooLong!.Diagnostic.Code).IsEqualTo("limit.source-uri");
    }

    [Test]
    [Arguments("wotid=urn:fabrikam:lamp:42", null, "")]
    [Arguments("wotid=urn:fabrikam:lamp:42;wotversion=1.0.0;site=north%2Fsouth", "1.0.0", "site=north%2Fsouth")]
    [Arguments("wotid=urn:fabrikam:lamp:42;site=+%ZZ&x=y", null, "site=+%ZZ&x=y")]
    [Arguments("wotid=urn:fabrikam:lamp:42;WotVersion=5", null, "WotVersion=5")]
    public async Task SourceQueryRetainsExactSelectionAndUninterpretedAdditionalParameters(
        string query, string? versionId, string additional)
    {
        var result = WotCloudEventSourceQuery.Parse(query);
        await Assert.That(result.WotId).IsEqualTo("urn:fabrikam:lamp:42");
        await Assert.That(result.VersionId).IsEqualTo(versionId);
        await Assert.That(result.AdditionalParameters).IsEqualTo(additional);
    }

    [Test]
    public async Task SourceValuesDecodeExactlyOnceWithoutFormQuerySemantics()
    {
        var result = WotCloudEventSourceQuery.Parse("wotid=a%252F%3b%3D%26%2B%23%20%C3%A9;wotversion=v%2B1");
        await Assert.That(result.WotId).IsEqualTo("a%2F;=&+# \u00e9");
        await Assert.That(result.VersionId).IsEqualTo("v+1");
    }

    [Test]
    public async Task BothSourceValuesDecodeOnceWhileAdditionalParametersRemainOpaque()
    {
        const string additional = "site=+%20&x=y;flag;empty=;WotId=%253B;value=a=b";
        var result = WotCloudEventSourceQuery.Parse(
            "wotid=urn:thing:%252F%3b;wotversion=v%252F%2b;" + additional);

        await Assert.That(result.WotId).IsEqualTo("urn:thing:%2F;");
        await Assert.That(result.VersionId).IsEqualTo("v%2F+");
        await Assert.That(result.AdditionalParameters).IsEqualTo(additional);
    }

    [Test]
    public async Task ProducerEncodingPreservesRequiredCharactersAndUsesUppercaseUtf8Escapes()
    {
        const string safe = "aAZ09-._~!$'()*,:@/?";
        var encoded = WotCloudEventSourceQuery.Encode(safe + "%;=&+# \u00e9", "v+1");
        await Assert.That(encoded).IsEqualTo("wotid=" + safe + "%25%3B%3D%26%2B%23%20%C3%A9;wotversion=v%2B1");
        var decoded = WotCloudEventSourceQuery.Parse(encoded);
        await Assert.That(decoded.WotId).IsEqualTo(safe + "%;=&+# \u00e9");
        await Assert.That(decoded.VersionId).IsEqualTo("v+1");
    }

    [Test]
    [Arguments("")]
    [Arguments("wotid")]
    [Arguments("wotid=")]
    [Arguments("WotId=x")]
    [Arguments("%77otid=x")]
    [Arguments("site=x;wotid=y")]
    [Arguments("wotversion=1;wotid=x")]
    [Arguments("wotid=x;wotid=x")]
    [Arguments("wotid=x;wotversion=1;wotversion=1")]
    [Arguments("wotid=x;site=y;wotversion=1")]
    [Arguments("wotid=x;wotversion=")]
    [Arguments("wotid=x;wotversion")]
    [Arguments("wotid=x+y")]
    [Arguments("wotid=x&y")]
    [Arguments("wotid=x=y")]
    [Arguments("wotid=x#y")]
    [Arguments("wotid=x y")]
    [Arguments("wotid=%")]
    [Arguments("wotid=%0")]
    [Arguments("wotid=%GG")]
    [Arguments("wotid=%FF")]
    [Arguments("wotid=%C0%AF")]
    [Arguments("wotid=%ED%A0%80")]
    [Arguments("wotid=%F4%90%80%80")]
    [Arguments("wotid=urn:test:thing;wotversion=v+1")]
    [Arguments("wotid=urn:test:thing;wotversion=v&1")]
    [Arguments("wotid=urn:test:thing;wotversion=v=1")]
    [Arguments("wotid=urn:test:thing;wotversion=v#1")]
    [Arguments("wotid=urn:test:thing;wotversion=v%")]
    [Arguments("wotid=urn:test:thing;wotversion=v%GG")]
    [Arguments("wotid=urn:test:thing;wotversion=%C3%28")]
    [Arguments("wotid=urn:test:thing;wotversion=%ED%A0%80")]
    public async Task InvalidStandardizedSourceParametersFailExplicitly(string query)
    {
        RegistryException? error = null;
        try
        {
            WotCloudEventSourceQuery.Parse(query);
        }
        catch (RegistryException exception)
        {
            error = exception;
        }
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid-source");
        await Assert.That(error.Diagnostic.Path).IsEqualTo("/source");
    }

    [Test]
    [Arguments("", null)]
    [Arguments("id", "")]
    [Arguments("\uD800", null)]
    public async Task ProducerRejectsEmptyValuesAndInvalidUnicode(string wotId, string? versionId)
    {
        RegistryException? error = null;
        try
        {
            WotCloudEventSourceQuery.Encode(wotId, versionId);
        }
        catch (RegistryException exception)
        {
            error = exception;
        }
        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid-source");
    }

    [Test]
    public async Task SourceQueryLengthBoundariesApplyToEncodedAndRawQueries()
    {
        var value = new string('a', 16_378);
        var encoded = WotCloudEventSourceQuery.Encode(value);
        await Assert.That(encoded.Length).IsEqualTo(16_384);
        await Assert.That(WotCloudEventSourceQuery.Parse(encoded).WotId).IsEqualTo(value);
        foreach (var encode in new[] { false, true })
        {
            RegistryException? error = null;
            try
            {
                if (encode)
                {
                    WotCloudEventSourceQuery.Encode(value + "a");
                }
                else
                {
                    WotCloudEventSourceQuery.Parse(encoded + "a");
                }
            }
            catch (RegistryException exception)
            {
                error = exception;
            }
            await Assert.That(error).IsNotNull();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("limit.source-query");
        }
    }

    [Test]
    public async Task ProducerLengthLimitCountsUtf8PercentEncodedCharacters()
    {
        const int maximum = 16_384;
        const string prefix = "urn:example:";
        var remaining = maximum - "wotid=".Length - prefix.Length;
        var count = remaining / 6;
        var padding = new string('a', remaining % 6);
        var value = prefix + new string('\u00e9', count) + padding;
        var expected = "wotid=" + prefix + string.Concat(Enumerable.Repeat("%C3%A9", count)) + padding;

        var encoded = WotCloudEventSourceQuery.Encode(value);

        await Assert.That(encoded).IsEqualTo(expected);
        await Assert.That(encoded.Length).IsEqualTo(maximum);
        await Assert.That(WotCloudEventSourceQuery.Parse(encoded).WotId).IsEqualTo(value);
        var failure = await Assert.That(() => WotCloudEventSourceQuery.Encode(value + "a"))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected the encoded query limit.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("limit.source-query");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/source");
    }

    [Test]
    public async Task ConsumerLengthLimitIncludesUninterpretedAdditionalParameters()
    {
        const int maximum = 16_384;
        const string prefix = "wotid=urn:example:thing;wotversion=1.0.0;site=";
        var site = new string('a', maximum - prefix.Length);
        var query = prefix + site;

        var parsed = WotCloudEventSourceQuery.Parse(query);

        await Assert.That(query.Length).IsEqualTo(maximum);
        await Assert.That(parsed.WotId).IsEqualTo("urn:example:thing");
        await Assert.That(parsed.VersionId).IsEqualTo("1.0.0");
        await Assert.That(parsed.AdditionalParameters).IsEqualTo("site=" + site);
        var failure = await Assert.That(() => WotCloudEventSourceQuery.Parse(query + "a"))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected the raw query limit.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("limit.source-query");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/source");
    }
}
