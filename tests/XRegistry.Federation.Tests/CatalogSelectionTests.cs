// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class CatalogSelectionTests
{
    [Test]
    [Arguments("file:///C:/catalog")]
    [Arguments("file://localhost/C:/catalog")]
    [Arguments("file:///R:/team-registry")]
    [Arguments("file:///mnt/team-registry")]
    [Arguments("file:/mnt/team-registry")]
    [Arguments("file:/D:/team-registry")]
    public async Task AbsoluteFileAdvertisementsRemainSelectableAcrossPlatformUriPathForms(string endpoint)
    {
        var description = Parse($$$"""
            {"federationprofiles":[
              {"binding":"file","endpoint":"{{{endpoint}}}","parameters":{"layout":"document-tree"}},
              {"binding":"http","endpoint":"https://fallback.invalid","priority":9}]}
            """);
        var selected = description.Select(new(["file", "http"]));
        await Assert.That(selected.Name).IsEqualTo("file");
        await Assert.That(selected.Endpoint).IsEqualTo(endpoint);
        await Assert.That(selected.Parameters.GetProperty("layout").GetString()).IsEqualTo("document-tree");
    }

    [Test]
    public async Task ImplicitHttpKeepsZeroPriority()
    {
        var description = CatalogDescription.Parse(Encoding.UTF8.GetBytes("""
            {
              "xregurl": "https://example.test/Registry",
              "federationprofiles": [
                {"binding":"http","endpoint":"https://example.test/Registry","priority":5},
                {"binding":"file","endpoint":"file:///catalog","priority":2,
                 "parameters":{"layout":"document-tree"}}
              ]
            }
            """));

        var selected = description.Select(new AdvertisementSelectionOptions(["http", "file"]));

        await Assert.That(selected.Name).IsEqualTo("http");
        await Assert.That(selected.Endpoint).IsEqualTo("https://example.test/Registry");
        await Assert.That(selected.Priority).IsEqualTo(0UL);
        await Assert.That(selected.OriginalIndex).IsEqualTo(2);
        await Assert.That(selected.IsImplicit).IsTrue();
        await Assert.That(selected.Parameters.GetRawText()).IsEqualTo("{}");
        await Assert.That(description.Advertisements.Count).IsEqualTo(2);
    }

    [Test]
    public async Task RegistryAndIntermediaryIdentitiesDoNotSupplyEndpointsOrGrants()
    {
        var identityOnly = Parse("""{"registryuri":"https://identity.example/registry"}""");
        await Check.Error(() => identityOnly.Select(new(["http"])), FederationErrorCode.UnsupportedBinding);
        var description = Parse("""
            {"registryuri":"urn:target","federationprofiles":[
              {"binding":"http","endpoint":"https://router.example/a","via":"urn:Bridge"},
              {"binding":"http","endpoint":"https://router.example/b","via":"urn:\u0062ridge","priority":9}]}
            """);
        await Check.Error(() => description.Select(new(["http"])), FederationErrorCode.PolicyDenied);
        var selected = description.Select(new(["http"], expectedRegistryUri: "urn:target",
            accessPolicy: candidate => candidate.Via == "urn:bridge" ? AdvertisementAccess.Allow : AdvertisementAccess.Deny));
        await Assert.That(selected.Endpoint).IsEqualTo("https://router.example/b");
        await Assert.That(selected.Via).IsEqualTo("urn:bridge");
        await Assert.That(description.RegistryUri).IsEqualTo("urn:target");
    }

    [Test]
    public async Task CatalogDescriptionUsesExplicitOrDefaultVersion()
    {
        using var json = JsonDocument.Parse("""
            {"registryid":"schemas","meta":{"defaultversionid":"2","labels":{"tier":"resource"}},"versions":{
              "9":{"versionid":"9","xregurl":"https://other.example/registry","labels":{"tier":"alternate"}},
              "2":{"versionid":"2","labels":{"tier":"selected"},"federationprofiles":[
                {"binding":"git","endpoint":"https://git.example/catalog","parameters":{"revision":"refs/heads/main"}},
                {"binding":"http","endpoint":"https://schemas.example/registry","priority":9}]}}}
            """);
        var resource = json.RootElement;
        var current = CatalogDescription.FromResource(resource);
        var alternate = CatalogDescription.FromResource(resource, "9");

        await Assert.That(current.Data.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(current.Data.GetProperty("labels").GetProperty("tier").GetString()).IsEqualTo("selected");
        await Assert.That(current.Select(new(["http", "git"])).Endpoint).IsEqualTo("https://git.example/catalog");
        await Assert.That(current.Select(new(["http"])).Endpoint).IsEqualTo("https://schemas.example/registry");
        await Assert.That(alternate.Data.GetProperty("versionid").GetString()).IsEqualTo("9");
        await Assert.That(alternate.Data.GetProperty("labels").GetProperty("tier").GetString()).IsEqualTo("alternate");
        var selected = alternate.Select(new(["http", "git"]));
        await Assert.That(selected.IsImplicit).IsTrue();
        await Assert.That(selected.Endpoint).IsEqualTo("https://other.example/registry");
        await Check.Error(() => CatalogDescription.FromResource(resource, "missing"), FederationErrorCode.NotFound);
    }

    [Test]
    public async Task CallerChoicePrecedesPriority()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"http","endpoint":"https://first.test","priority":0},
              {"binding":"git","endpoint":"https://git.test/repo","priority":20,
               "parameters":{"revision":"refs/heads/main","path":""}},
              {"binding":"http","endpoint":"https://last.test","priority":30}]}
            """);
        await Assert.That(description.Select(new(["http", "git"], profileName: "git")).OriginalIndex)
            .IsEqualTo(1);
        await Assert.That(description.Select(new(["http", "git"], originalIndex: 2)).Endpoint)
            .IsEqualTo("https://last.test");
        await Check.Error(() => description.Select(new(["http"], profileName: "HTTP")),
            FederationErrorCode.UnsupportedBinding);
    }

    [Test]
    public async Task DuplicateAdvertisementsKeepFirst()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"http","endpoint":"https://same.test","priority":7},
              {"binding":"http","endpoint":"https://same.test","priority":7}]}
            """);
        var selected = description.Select(new(["http"]));
        await Assert.That(selected.OriginalIndex).IsEqualTo(0);
        await Assert.That(description.Advertisements.Count).IsEqualTo(2);
        await Assert.That(description.Select(new(["http"], originalIndex: 1)).OriginalIndex).IsEqualTo(1);
    }

    [Test]
    [Arguments("https://example.test/Registry/")]
    [Arguments("https://EXAMPLE.test/Registry")]
    [Arguments("https://other.test/Registry")]
    public async Task HttpConsistencyPrecedesExclusion(string endpoint)
    {
        var input = $$$"""
            {"xregurl":"https://example.test/Registry","federationprofiles":[
             {"binding":"http","endpoint":"{{{endpoint}}}"},
             {"binding":"file","endpoint":"file:///root","parameters":{"layout":"document-tree"}}]}
            """;
        await Check.Error(() => Parse(input).Select(new(["file"], profileName: "file")),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("""{"binding":"other","endpoint":"/relative"}""")]
    [Arguments("""{"binding":"other","endpoint":"urn:example:x","priority":false}""")]
    [Arguments("""{"binding":"other","endpoint":"urn:example:x","priority":0.5}""")]
    [Arguments("""{"binding":"other","endpoint":"urn:example:x","parameters":[]}""")]
    [Arguments("""{"binding":"other","endpoint":"urn:example:x","parameters":{"Bad":1}}""")]
    [Arguments("""{"binding":"other","endpoint":"urn:example:x","extra":1}""")]
    public async Task CommonFieldsAreValidatedBeforeExclusion(string candidate)
    {
        await Check.Error(() => Parse($$"""
            {"federationprofiles":[{{candidate}},{"binding":"http","endpoint":"https://ok.test"}]}
            """).Select(new(["http"])), FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task ResolvableDoesNotImplyPermittedOrChangeTheSelectedWinner()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"git","endpoint":"https://git.example/repo","parameters":{"revision":"HEAD"}},
              {"binding":"http","endpoint":"https://registry.example/","priority":2}]}
            """);
        var calls = 0;
        var denied = new AdvertisementSelectionOptions(["git", "http"], originalIndex: 0, accessPolicy: _ =>
        {
            calls++;
            return AdvertisementAccess.Deny;
        });
        await Assert.That(description.IsFederationResolvable(denied)).IsTrue();
        await Assert.That(calls).IsZero();
        await Check.Error(() => description.Select(denied), FederationErrorCode.PolicyDenied);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(description.IsFederationResolvable(new(["git"]))).IsFalse();
        await Check.Error(() => description.Select(new(["git", "http"])), FederationErrorCode.InvalidPackage);
        await Assert.That(description.Select(new(["git", "http"], originalIndex: 1)).OriginalIndex).IsEqualTo(1);
        await Assert.That(Parse("""{"weburl":"https://example.test"}""").IsFederationResolvable(denied)).IsFalse();
        await Assert.That(Parse("""{"xregurl":"https://example.test"}""").IsFederationResolvable(denied)).IsTrue();
        var custom = Parse("""{"federationprofiles":[{"binding":"vendor","endpoint":"urn:test","parameters":{"id":7}}]}""");
        var vendor = new AdvertisementSelectionOptions(["vendor"]);
        await Assert.That(custom.IsFederationResolvable(vendor)).IsFalse();
        await Assert.That(custom.IsFederationResolvable(vendor, ad => ad.Parameters.GetProperty("id").GetInt32() == 7)).IsTrue();
    }

    [Test]
    public async Task UnsupportedParametersFailOnlyWhenSelected()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"git","endpoint":"https://git.test/repo","parameters":{"future":true}},
              {"binding":"http","endpoint":"https://ok.test","priority":2}]}
            """);
        await Assert.That(description.Select(new(["http"])).Endpoint).IsEqualTo("https://ok.test");
        await Check.Error(() => description.Select(new(["git", "http"])),
            FederationErrorCode.UnsupportedOperation);
    }

    [Test]
    [Arguments("""{"binding":"git","endpoint":"https://git.test/repo","parameters":{"revision":"HEAD"}}""")]
    [Arguments("""{"binding":"oci","endpoint":"oci://host/team/name","parameters":{"reference":"bad/tag"}}""")]
    [Arguments("""{"binding":"file","endpoint":"file:///root","parameters":{"layout":"unknown"}}""")]
    public async Task SelectedInvalidBindingNeverFallsBack(string candidate)
    {
        var description = Parse($$"""
            {"federationprofiles":[{{candidate}},{"binding":"http","endpoint":"https://ok.test","priority":9}]}
            """);
        await Check.Error(() => description.Select(new(["http", "git", "oci", "file"])),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task UnsupportedAdvertisementsOnlyReachPolicyWhenSelectedByPosition()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"vendor","endpoint":"https://unsupported.test"},
              {"binding":"http","endpoint":"https://supported.test"}]}
            """);
        var checkedPositions = new List<int>();
        AdvertisementAccess Policy(CatalogAdvertisement candidate)
        {
            checkedPositions.Add(candidate.OriginalIndex);
            return candidate.OriginalIndex == 0 ? AdvertisementAccess.Deny : AdvertisementAccess.Allow;
        }

        var selected = description.Select(new(["http"], accessPolicy: Policy));
        await Assert.That(selected.OriginalIndex).IsEqualTo(1);
        await Assert.That(checkedPositions.SequenceEqual([1])).IsTrue();
        await Check.Error(() => description.Select(new(["http"], profileName: "vendor", accessPolicy: Policy)),
            FederationErrorCode.UnsupportedBinding);
        await Assert.That(checkedPositions.SequenceEqual([1])).IsTrue();
        await Check.Error(() => description.Select(new(["http"], originalIndex: 0, accessPolicy: Policy)),
            FederationErrorCode.PolicyDenied);
        await Assert.That(checkedPositions.SequenceEqual([1, 0])).IsTrue();
    }

    [Test]
    public async Task CallerPolicyCanExcludeOrDenyIndividualCandidates()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"http","endpoint":"https://first.test"},
              {"binding":"http","endpoint":"https://second.test"}]}
            """);
        await Assert.That(description.Select(new(["http"], accessPolicy: candidate =>
            candidate.OriginalIndex == 0 ? AdvertisementAccess.Exclude : AdvertisementAccess.Allow)).OriginalIndex)
            .IsEqualTo(1);
        await Assert.That(description.Select(new(["http"], profileName: "http", accessPolicy: candidate =>
            candidate.OriginalIndex == 0 ? AdvertisementAccess.Deny : AdvertisementAccess.Allow)).OriginalIndex)
            .IsEqualTo(1);
        await Check.Error(() => description.Select(new(["http"], accessPolicy: _ => AdvertisementAccess.Deny)),
            FederationErrorCode.PolicyDenied);
        await Check.Error(() => description.Select(new(["http"], accessPolicy: _ => AdvertisementAccess.Exclude)),
            FederationErrorCode.PolicyDenied);
    }

    [Test]
    [Arguments("""{"registrytypes":["schema"]}""")]
    [Arguments("""{"registrytypes":null}""")]
    [Arguments("""{"weburl":1}""")]
    [Arguments("""{"authority":false}""")]
    [Arguments("""{"relationships":[{"type":"","target":"/categories/a/registries/b"}]}""")]
    [Arguments("""{"relationships":[{"target":"/categories/a/registries/b"}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors"}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors","target":"/categories/a/registries/b","extra":true}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors","target":"../b"}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors","target":"b"}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors","target":"#/categories/a/registries/b"}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors","target":"//host/categories/a/registries/b"}]}""")]
    [Arguments("""{"relationships":[{"type":"mirrors","target":"/categories/a/registries/b","labels":{"Bad":"x"}}]}""")]
    public async Task CatalogAttributesAndRelationshipsAreValidated(string input)
    {
        await Check.Error(() => Parse(input), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("mirrors")]
    [Arguments("Mirrors")]
    [Arguments("example:related")]
    public async Task RelationshipTypesAndLabelsRetainTheirAuthoredValues(string type)
    {
        var description = Parse($$$"""
            {"relationships":[
              {"type":"{{{type}}}","target":"https://catalog.example/categories/public/registries/other","labels":{"note":""}},
              {"type":"{{{type}}}","target":"/categories/public/registries/local","labels":{}}]}
            """);
        var relationships = description.Data.GetProperty("relationships");
        await Assert.That(relationships[0].GetProperty("type").GetString()).IsEqualTo(type);
        await Assert.That(relationships[0].GetProperty("target").GetString())
            .IsEqualTo("https://catalog.example/categories/public/registries/other");
        await Assert.That(relationships[0].GetProperty("labels").GetProperty("note").GetString()).IsEqualTo("");
        await Assert.That(relationships[1].GetProperty("target").GetString()).IsEqualTo("/categories/public/registries/local");
        await Assert.That(relationships[1].GetProperty("labels").EnumerateObject()).IsEmpty();
        await Check.Error(() => description.Select(new(["http"])), FederationErrorCode.UnsupportedBinding);
    }

    [Test]
    public async Task CyclicDescriptiveRelationshipsDoNotBecomeCandidates()
    {
        var description = Parse("""
            {"weburl":"about/catalog","authority":"organizations/team",
             "registrytypes":["urn:example:model","urn:example:model"],
             "relationships":[
               {"type":"mirrors","target":"/categories/a/registries/self","labels":{"note":""}},
               {"type":"mirrors","target":"/categories/a/registries/self"}]}
            """);
        await Assert.That(description.Data.GetProperty("relationships").GetArrayLength()).IsEqualTo(2);
        await Check.Error(() => description.Select(new(["http"])), FederationErrorCode.UnsupportedBinding);
    }

    [Test]
    public async Task ArbitrarilyLargeUnsignedPriorityIsNotTruncated()
    {
        var description = Parse("""
            {"federationprofiles":[
              {"binding":"http","endpoint":"https://first.test","priority":18446744073709551616},
              {"binding":"http","endpoint":"https://second.test","priority":18446744073709551615}]}
            """);
        await Assert.That(description.Select(new(["http"])).OriginalIndex).IsEqualTo(1);
    }

    [Test]
    [Arguments("""["urn:example:schema","urn:example:message"]""", false)]
    [Arguments("""["urn:example:message","urn:example:schema","urn:example:message"]""", true)]
    [Arguments("[]", true)]
    public async Task DescriptiveMetadataDoesNotChangeBindingPriorityOrAuthorizeAccess(string types, bool reverse)
    {
        const string first = """{"type":"mirrors","target":"https://second.test/registry"}""";
        const string second = """{"type":"supersedes","target":"/categories/public/registries/other"}""";
        const string third = """{"type":"depends-on","target":"https://third.test/registry"}""";
        var relationships = reverse ? third + "," + second + "," + first : first + "," + second + "," + third;
        var description = Parse($$$"""
            {"registrytypes":{{{types}}},"relationships":[{{{relationships}}}],
             "authority":"https://first.test/claimed-administrator","weburl":"https://website.test/",
             "federationprofiles":[
               {"binding":"http","endpoint":"https://first.test/registry","priority":0},
               {"binding":"http","endpoint":"https://second.test/registry","priority":1}]}
            """);

        var selected = description.Select(new(["http"]));
        await Assert.That(selected.Endpoint).IsEqualTo("https://first.test/registry");
        await Assert.That(description.Data.TryGetProperty("modelversion", out _)).IsFalse();
        await Assert.That(description.Data.GetProperty("relationships").GetArrayLength()).IsEqualTo(3);
        var calls = new List<string>();
        await Check.Error(() => description.Select(new(["http"], accessPolicy: advertisement =>
        {
            calls.Add(advertisement.Endpoint);
            return AdvertisementAccess.Deny;
        })), FederationErrorCode.PolicyDenied);
        await Assert.That(calls).IsEquivalentTo(["https://first.test/registry", "https://second.test/registry"], StringComparer.Ordinal);
    }

    private static CatalogDescription Parse(string json) => CatalogDescription.Parse(Encoding.UTF8.GetBytes(json));
}
