// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class CatalogDescriptiveReferenceTests
{
    [Test]
    [Arguments("weburl")]
    [Arguments("authority")]
    public async Task MissingAndUnresolvedDescriptiveReferencesStayDistinct(string attribute)
    {
        var absent = CatalogDescription.Parse("{}"u8.ToArray());
        await Assert.That(CatalogDescriptiveReferences.Resolve(absent, attribute)).IsNull();
        var description = CatalogDescription.Parse("""{"weburl":"../site","authority":"organizations/team"}"""u8.ToArray());
        var result = CatalogDescriptiveReferences.Resolve(description, attribute);
        await Assert.That(result!.ResolvedValue).IsNull();
        await Assert.That(result.OriginalValue).IsEqualTo(attribute == "weburl" ? "../site" : "organizations/team");
    }

    [Test]
    [Arguments("HTTPS://EXAMPLE.test/%7eA?q=%2F")]
    [Arguments("https://127.1/catalog")]
    [Arguments("https://2130706433/catalog")]
    [Arguments("https://0x7f000001/catalog")]
    [Arguments("urn:example:owner")]
    [Arguments("x:a")]
    public async Task AbsoluteDescriptiveReferencesRetainTheirExactSpelling(string value)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject { ["authority"] = value }.ToJsonString());
        var description = CatalogDescription.Parse(bytes);
        var result = CatalogDescriptiveReferences.Resolve(description, "authority");
        await Assert.That(result!.OriginalValue).IsEqualTo(value);
        await Assert.That(result.ResolvedValue).IsEqualTo(value);
    }

    [Test]
    [Arguments("https://catalog.test/root?query")]
    [Arguments("https://catalog.test/root#fragment")]
    [Arguments("https://user@catalog.test/root")]
    [Arguments("file:///catalog")]
    [Arguments("relative/catalog")]
    public async Task RelativeResolutionRejectsInvalidOrCredentialBearingCatalogRoots(string root)
    {
        var description = CatalogDescription.Parse("""{"weburl":"site"}"""u8.ToArray());
        var error = await Assert.That(() => CatalogDescriptiveReferences.Resolve(description, "weburl",
            new Uri(root, UriKind.RelativeOrAbsolute))).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task CatalogReferenceBudgetsAndCancellationAreExplicit()
    {
        var description = CatalogDescription.Parse("""{"weburl":"a"}"""u8.ToArray());
        var result = CatalogDescriptiveReferences.Resolve(description, "weburl", maxUtf8Bytes: 1);
        await Assert.That(result!.OriginalValue).IsEqualTo("a");
        var error = await Assert.That(() => CatalogDescriptiveReferences.Resolve(description, "weburl", maxUtf8Bytes: 0))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(() => CatalogDescriptiveReferences.Resolve(description, "xregurl")).Throws<ArgumentException>();
        await Assert.That(() => CatalogDescriptiveReferences.Resolve(description, "weburl",
            cancellationToken: new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task RelativeDescriptiveUrlsUseOnlyTheExplicitCatalogRootAsADirectory()
    {
        var description = CatalogDescription.Parse("""
            {"weburl":"about/%7eteam?x=%2F","authority":"../organizations/team",
             "xregurl":"https://advertised.invalid/target"}
            """u8.ToArray());
        var root = new Uri("https://catalog.test/api/catalog");

        var web = CatalogDescriptiveReferences.Resolve(description, "weburl", root);
        var authority = CatalogDescriptiveReferences.Resolve(description, "authority", root);

        await Assert.That(web!.OriginalValue).IsEqualTo("about/%7eteam?x=%2F");
        await Assert.That(web.ResolvedValue).IsEqualTo("https://catalog.test/api/catalog/about/~team?x=%2F");
        await Assert.That(authority!.ResolvedValue).IsEqualTo("https://catalog.test/api/organizations/team");
        await Assert.That(description.Data.GetProperty("weburl").GetString()).IsEqualTo("about/%7eteam?x=%2F");
        await Assert.That(description.Select(new(["http"])).Endpoint).IsEqualTo("https://advertised.invalid/target");
    }

    [Test]
    [Arguments("weburl", "https://127.1/catalog", "about?x=%2F#section", "https://127.1/catalog/about?x=%2F#section")]
    [Arguments("authority", "https://2130706433/catalog/", "../teams", "https://2130706433/teams")]
    [Arguments("weburl", "https://0x7f000001:8443/catalog", "about", "https://0x7f000001:8443/catalog/about")]
    [Arguments("authority", "https://127.0.0.1/catalog", "about", "https://127.0.0.1/catalog/about")]
    [Arguments("weburl", "https://127.1.example/catalog", "about", "https://127.1.example/catalog/about")]
    public async Task RelativeDescriptiveReferencesRetainTheirAuthoredAuthority(
        string attribute, string root, string reference, string expected)
    {
        var description = DescriptionForReference(attribute, reference);
        var unresolved = CatalogDescriptiveReferences.Resolve(description, attribute);
        var resolved = CatalogDescriptiveReferences.Resolve(description, attribute, new Uri(root));

        await Assert.That(unresolved!.OriginalValue).IsEqualTo(reference);
        await Assert.That(unresolved.ResolvedValue).IsNull();
        await Assert.That(resolved!.OriginalValue).IsEqualTo(reference);
        await Assert.That(resolved.ResolvedValue).IsEqualTo(expected);
        await Assert.That(description.Data.GetProperty(attribute).GetString()).IsEqualTo(reference);
    }

    [Test]
    [Arguments("https://127.1/catalog", "//other.example/exact", "https://other.example/exact")]
    [Arguments("https://catalog.example/catalog", "//127.1/exact", "https://127.1/exact")]
    [Arguments("https://catalog.example/catalog", "//127.0.0.1/exact", "https://127.0.0.1/exact")]
    public async Task NetworkPathDescriptiveReferencesUseTheirOwnAuthority(string root, string reference, string expected)
    {
        var description = DescriptionForReference("weburl", reference);
        var resolved = CatalogDescriptiveReferences.Resolve(description, "weburl", new Uri(root));

        await Assert.That(resolved!.OriginalValue).IsEqualTo(reference);
        await Assert.That(resolved.ResolvedValue).IsEqualTo(expected);
        await Assert.That(description.Data.GetProperty("weburl").GetString()).IsEqualTo(reference);
    }

    [Test]
    public async Task DescriptiveReferenceLimitCountsTheResolvedAuthoredAuthority()
    {
        const string expected = "https://2130706433/catalog/about";
        var description = DescriptionForReference("weburl", "about");
        var root = new Uri("https://2130706433/catalog");
        var limit = System.Text.Encoding.UTF8.GetByteCount(expected);
        var failure = await Assert.That(() => CatalogDescriptiveReferences.Resolve(description, "weburl", root, limit - 1))
            .Throws<FederationException>() ?? throw new InvalidOperationException("Expected the resolved reference limit.");
        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        var resolved = CatalogDescriptiveReferences.Resolve(description, "weburl", root, limit);
        await Assert.That(resolved!.ResolvedValue).IsEqualTo(expected);
        await Assert.That(resolved.OriginalValue).IsEqualTo("about");
    }

    [Test]
    [Arguments("https://catalog.test/root", "https://catalog.test/root/about")]
    [Arguments("https://catalog.test/root/", "https://catalog.test/root/about")]
    [Arguments("https://catalog.test/root//", "https://catalog.test/root//about")]
    public async Task ExplicitEmptyRootPathSegmentsAreNotRemovedDuringResolution(string root, string expected)
    {
        var description = CatalogDescription.Parse("""{"weburl":"about"}"""u8.ToArray());
        var result = CatalogDescriptiveReferences.Resolve(description, "weburl", new Uri(root));
        await Assert.That(result!.ResolvedValue).IsEqualTo(expected);
    }

    private static CatalogDescription DescriptionForReference(string attribute, string reference) =>
        CatalogDescription.Parse(System.Text.Encoding.UTF8.GetBytes(
            new System.Text.Json.Nodes.JsonObject { [attribute] = reference }.ToJsonString()));
}
