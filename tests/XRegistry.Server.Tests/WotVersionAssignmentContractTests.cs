// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class WotVersionAssignmentContractTests
{
    [Test]
    [Arguments(WotVersionProfile.SemVer)]
    [Arguments(WotVersionProfile.Incremental)]
    public async Task ThingModelCompatibilityDefaultsOnlyForSemVer(WotVersionProfile profile)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath("thingmodel", "defaults");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, """{"id":"urn:example:defaults"}""",
            """{"versionorigin":"authored"}""");
        var first = profile == WotVersionProfile.SemVer ? "0.0.0-1" : "1";
        var second = profile == WotVersionProfile.SemVer ? "1.0.0" : "2";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, path,
            $$$"""{"id":"urn:example:defaults","version":{"model":"{{{second}}}"}}""", """{"versionorigin":"generated"}""");
        var generated = await Send(fixture.Engine, RegistryAction.Read, path.ToXid() + "/versions/" + first + "$details");
        var authored = await Send(fixture.Engine, RegistryAction.Read, path.ToXid() + "/versions/" + second + "$details");
        await Assert.That(generated.Metadata!.RootElement.GetProperty("versionorigin").GetString()).IsEqualTo("generated");
        await Assert.That(authored.Metadata!.RootElement.GetProperty("versionorigin").GetString()).IsEqualTo("authored");
        var meta = (await Send(fixture.Engine, RegistryAction.Read, path.ToXid() + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.TryGetProperty("compatibility", out var mode)).IsEqualTo(profile == WotVersionProfile.SemVer);
        if (profile == WotVersionProfile.SemVer) { await Assert.That(mode.GetString()).IsEqualTo("backward"); }
    }

    [Test]
    public async Task ReplacingDescriptionBytesDropsOldObservationAndIgnoresSpoofedIndexes()
    {
        var store = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(WotVersionProfile.SemVer, store);
        var path = fixture.ResourcePath("thingdescription", "seen");
        var version = VersionPath(path, "1.0.0");
        const string first = """{"id":"urn:example:seen","version":{"instance":"1.0.0"},"title":"First"}""";
        const string spoof = """{"manufacturer":"forged","modelname":"forged","discovery":{"url":"https://forged.example","observedat":"2025-01-01T00:00:00Z"}}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, first, spoof);
        var key = version.ToXid();
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            var record = JsonNode.Parse(snapshot.Find(key)!.Metadata.RootElement.GetRawText())!;
            var metadata = record["attributes"]!.AsObject();
            await Assert.That(metadata.ContainsKey("manufacturer") || metadata.ContainsKey("modelname") || metadata.ContainsKey("discovery")).IsFalse();
            metadata["manufacturer"] = "Old vendor";
            metadata["modelname"] = "Old model";
            metadata["discovery"] = JsonNode.Parse("""{"url":"https://observer.invalid/old","observedat":"2025-01-01T00:00:00Z"}""");
            using var staged = await store.PrepareAsync(snapshot.Generation, [RegistryMutation.Put(key, RegistryJson.Parse(record.ToJsonString()))]);
            await staged.CommitAsync();
        }
        var before = (await Send(fixture.Engine, RegistryAction.Read, key + "$details")).Metadata!.RootElement;
        await Assert.That(before.TryGetProperty("discovery", out _)).IsFalse();
        const string replacement = """{"@context":"https://context.invalid/unknown","id":"urn:example:seen","version":{"instance":"1.0.0"},"title":"New"}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, version, replacement, spoof);
        var after = (await Send(fixture.Engine, RegistryAction.Read, key + "$details")).Metadata!.RootElement;
        foreach (var field in new[] { "manufacturer", "modelname", "discovery" })
        {
            await Assert.That(after.TryGetProperty(field, out _)).IsFalse();
        }
        await AssertStoredAssignmentAsync(fixture.Engine, path, "1.0.0", "authored", "urn:example:seen", replacement);
        using var final = await store.ReadSnapshotAsync();
        await Assert.That(final.Find(key)!.Metadata.RootElement.GetProperty("attributes").TryGetProperty("discovery", out _)).IsFalse();
    }

    [Test]
    public async Task TrustedDiscoveryUsesStoredBytesAndLimitsAllProjectionsAndCursorReplay()
    {
        var access = WotDiscoveryVisibility.Source;
        var observed = new List<string>();
        const string resource = "/thingdescriptiongroups/g/thingdescriptions/pump";
        const string versions = resource + "/versions";
        var engine = new RegistryEngine(new()
        {
            RegistryId = "observations",
            PublicRoot = new("https://registry.example/catalog"),
            Model = WotRegistryProfiles.Compile(WotVersionProfile.SemVer),
            AllowCapabilityUpdates = true,
            WotDiscoveryAccess = _ => access,
            ObserveWotDescription = async (path, document, token) =>
            {
                using var input = document.OpenRead();
                using var reader = new StreamReader(input);
                observed.Add(path.ToXid() + ":" + await reader.ReadToEndAsync(token));
                return new("https://observer.example/final", "2026-04-05T12:00:00+02:00", "service", "stable");
            }
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        foreach (var id in new[] { "1.0.0", "2.0.0" })
        {
            var document = $$$"""{"id":"urn:example:pump", "version":{"instance":"{{{id}}}"}}""";
            var published = await ExecuteDocumentAsync(engine, RegistryAction.Post, RegistryPath.Parse(resource), document, "{}");
            await Assert.That(observed[^1]).IsEqualTo(versions + "/" + id + ":" + document);
            var observation = published.Metadata!.RootElement.GetProperty("discovery");
            await Assert.That(observation.GetProperty("sourcekey").GetString()).IsEqualTo("stable");
            await Assert.That(observation.GetProperty("observerid").GetString()).IsEqualTo("service");
            await Assert.That(observation.GetProperty("observedat").GetString()).IsEqualTo("2026-04-05T10:00:00Z");
        }
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");
        var page = await Send(engine, RegistryAction.Read, versions, null, new KeyValuePair<string, string?>("limit", "1"));
        var cursor = page.Page!.Links.Single(link => link.Relation == "next").Target;
        access = WotDiscoveryVisibility.Observer;
        await ExpectCode(() => RegistryPaginationQueryTests.Follow(engine, cursor), "forbidden");
        var direct = (await Send(engine, RegistryAction.Read, versions + "/1.0.0$details")).Metadata!.RootElement;
        await Assert.That(direct.GetProperty("discovery").GetProperty("observerid").GetString()).IsEqualTo("service");
        await Assert.That(direct.GetProperty("discovery").TryGetProperty("sourcekey", out _)).IsFalse();
        var filtered = await Send(engine, RegistryAction.Read, versions, null,
            new KeyValuePair<string, string?>("filter", "discovery.sourcekey=stable"));
        await Assert.That(filtered.Metadata!.RootElement.EnumerateObject()).IsEmpty();
        access = WotDiscoveryVisibility.Observation;
        var visible = (await Send(engine, RegistryAction.Read, resource + "$details")).Metadata!.RootElement.GetProperty("discovery");
        await Assert.That(visible.GetProperty("url").GetString()).IsEqualTo("https://observer.example/final");
        await Assert.That(visible.EnumerateObject().Count()).IsEqualTo(2);
        access = WotDiscoveryVisibility.None;
        var hidden = (await Send(engine, RegistryAction.Read, versions + "$doc")).Metadata!.RootElement;
        await Assert.That(hidden.EnumerateObject().Count()).IsEqualTo(2);
        foreach (var version in hidden.EnumerateObject())
        {
            await Assert.That(version.Value.TryGetProperty("discovery", out _)).IsFalse();
        }
        await Assert.That(observed.Count).IsEqualTo(2);
    }

    [Test]
    public async Task DiscoveryKeysRequireBothDeploymentAndObserverScope()
    {
        var original = new WotDiscoveryObservation("https://example.test/td", "2026-01-01T00:00:00Z", "observer", "pump");
        var next = original with { Url = "https://example.test/moved", ObservedAt = "2026-02-01T00:00:00Z" };
        await Assert.That(original.HasSameSource("plant", next, "plant")).IsTrue();
        await Assert.That(original.HasSameSource("plant", next, "Plant")).IsFalse();
        await Assert.That(original.HasSameSource("plant", next with { ObserverId = "Observer" }, "plant")).IsFalse();
        await Assert.That(original.HasSameSource("plant", next with { SourceKey = "Pump" }, "plant")).IsFalse();
        var incomplete = original with { ObserverId = null };
        await Assert.That(incomplete.HasSameSource("plant", incomplete, "plant")).IsFalse();
    }

    [Test]
    [Arguments("https://observer.example/td?%74oken=private", "2026-03-01T00:00:00Z", "observer", null)]
    [Arguments("https://observer.example/td?x=y&api_key=private", "2026-03-01T00:00:00Z", "observer", null)]
    [Arguments("https://user@observer.example/td", "2026-03-01T00:00:00Z", "observer", null)]
    [Arguments("https://observer.example/td#", "2026-03-01T00:00:00Z", "observer", null)]
    [Arguments("file:///td", "2026-03-01T00:00:00Z", "observer", null)]
    [Arguments("/td", "2026-03-01T00:00:00Z", "observer", null)]
    [Arguments("https://observer.example/td", "2026-02-30T00:00:00Z", null, null)]
    [Arguments("https://observer.example/td", "2026-03-01T00:00:00Z", "", null)]
    [Arguments("https://observer.example/td", "2026-03-01T00:00:00Z", null, "unscoped")]
    [Arguments("https://observer.example/td", "2026-03-01T00:00:00Z", "observer", "")]
    public async Task InvalidDiscoveryCannotBePublished(string url, string timestamp, string? observer, string? key)
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "observations",
            PublicRoot = new("https://registry.example/catalog"),
            Model = WotRegistryProfiles.Compile(WotVersionProfile.SemVer),
            ObserveWotDescription = (_, _, _) => ValueTask.FromResult<WotDiscoveryObservation?>(new(url, timestamp, observer, key))
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var path = RegistryPath.Parse("/thingdescriptiongroups/g/thingdescriptions/pump");
        await ExpectCode(async () => await ExecuteDocumentAsync(engine, RegistryAction.Replace, path,
            """{"id":"urn:example:pump"}""", "{}"), "invalid_attribute");
        await Assert.That(await engine.ReadEventBatchesAsync(Writer())).IsEmpty();
    }

    [Test]
    public async Task LegacyRootsMigrateByCopyWithExactPinsAndIndependentDefaults()
    {
        var legacy = Create("""
            {"groups":{"sites":{"singular":"site","resources":{"artifacts":{"singular":"artifact","maxversions":0}}}}}
            """);
        const string oldResource = "/sites/plant/artifacts/pump";
        var inventory = new[]
        {
            (Old: "A", Kind: "thingmodel", Resource: "pump-v1", Id: "urn:pump:1", Version: "1.0.0", Term: "model"),
            (Old: "B", Kind: "thingmodel", Resource: "pump-v1", Id: "urn:pump:1", Version: "1.1.0", Term: "model"),
            (Old: "C", Kind: "thingmodel", Resource: "pump-v2", Id: "urn:pump:2", Version: "2.0.0", Term: "model"),
            (Old: "manual", Kind: "thingdescription", Resource: "unit", Id: "urn:pump:unit", Version: "3.2.1", Term: "instance"),
            (Old: "numbered", Kind: "thingdescription", Resource: "spare", Id: "urn:pump:spare", Version: "0.0.0-1", Term: "")
        };
        foreach (var item in inventory)
        {
            var version = item.Term.Length == 0 ? "" : $$""", "version":{"{{item.Term}}":"{{item.Version}}"}""";
            var bytes = Encoding.UTF8.GetBytes($"{{ \"id\":\"{item.Id}\"{version} }}\r\n");
            using var document = new MemoryStream(bytes);
            await legacy.ExecuteAsync(new(RegistryAction.Replace, VersionPath(RegistryPath.Parse(oldResource), item.Old))
            {
                Metadata = RegistryJson.Parse($$"""{"ancestorid":"{{item.Old}}"}"""),
                ContentType = "application/json",
                Document = document
            }, Writer());
        }
        var versions = (await Send(legacy, RegistryAction.Read, oldResource + "/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Select(p => p.Name))
            .IsEquivalentTo(inventory.Select(item => item.Old), StringComparer.Ordinal);
        var store = new InMemoryRegistryPersistence();
        var destination = CreateWotFixture(persistence: store);
        var pins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in inventory)
        {
            await Assert.That(versions.GetProperty(item.Old).GetProperty("ancestorid").GetString()).IsEqualTo(item.Old);
            var oldPath = oldResource + "/versions/" + item.Old;
            var original = await legacy.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(oldPath)), Reader());
            using var stream = original.Document!.OpenRead();
            var resource = destination.ResourcePath(item.Kind, item.Resource);
            var created = await destination.Engine.ExecuteAsync(new(RegistryAction.Post, resource)
            {
                Metadata = RegistryJson.Parse($$"""{"wotid":"{{item.Id}}"}"""),
                ContentType = item.Kind == "thingmodel" ? "application/tm+json" : "application/td+json",
                Document = stream
            }, Writer());
            pins.Add(oldPath, created.Path.EscapedPath);
            await Assert.That(created.Path.EscapedPath).IsEqualTo(VersionPath(resource, item.Version).EscapedPath);
        }

        var reopened = CreateWotFixture(persistence: store);
        foreach (var item in inventory)
        {
            var oldPath = oldResource + "/versions/" + item.Old;
            var oldBytes = await ReadBytes(legacy, oldPath);
            var newBytes = await ReadBytes(reopened.Engine, pins[oldPath]);
            await Assert.That(oldBytes.SequenceEqual(newBytes)).IsTrue();
            var resource = reopened.ResourcePath(item.Kind, item.Resource);
            var meta = (await Send(reopened.Engine, RegistryAction.Read, resource.EscapedPath + "/meta")).Metadata!.RootElement;
            await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(item.Old == "A" ? "1.1.0" : item.Version);
            var details = (await Send(reopened.Engine, RegistryAction.Read, pins[oldPath] + "$details")).Metadata!.RootElement;
            await Assert.That(details.GetProperty("ancestorid").GetString()).IsEqualTo(item.Old == "B" ? "1.0.0" : item.Version);
            await Assert.That(details.GetProperty("wotid").GetString()).IsEqualTo(item.Id);
        }

        static async Task<byte[]> ReadBytes(RegistryEngine engine, string path)
        {
            var result = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(path)), Reader());
            using var source = result.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await source.CopyToAsync(bytes);
            return bytes.ToArray();
        }
    }

    [Test]
    [Arguments("thingdescription", "instance", null, "application/td+json")]
    [Arguments("thingmodel", "model", null, "application/tm+json")]
    [Arguments("thingmodel", "model", "application/tm+json; charset=utf-8", "application/tm+json; charset=utf-8")]
    public async Task RawWotResultsUseTheProfileMediaTypeWithoutChangingStoredBytes(
        string kind, string field, string? inputType, string expectedType)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath(kind, "typed-document");
        var document = $$$"""{"id":"urn:example:typed","version":{"{{{field}}}":"1.0.0"}}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document, "{}", inputType);
        foreach (var target in new[] { path, VersionPath(path, "1.0.0") })
        {
            var result = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read, target), Reader());
            await Assert.That(result.ContentType).IsEqualTo(expectedType);
            using var stream = result.Document!.OpenRead();
            using var reader = new StreamReader(stream);
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(document);
        }
        await AssertStoredAssignmentAsync(fixture.Engine, path, "1.0.0", "authored",
            "urn:example:typed", document, inputType);
    }

    [Test]
    [Arguments("thingdescription", "application/tm+json")]
    [Arguments("thingmodel", "application/td+json")]
    public async Task WotMetadataCannotSwitchToTheOtherDocumentKind(string kind, string otherType)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath(kind, "typed-document");
        const string document = """{"id":"urn:example:typed"}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document, "{}");
        var details = RegistryPath.Parse(VersionPath(path, "0.0.0-1").EscapedPath + "$details");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Patch, details)
        {
            Metadata = RegistryJson.Parse($$"""{"contenttype":"{{otherType}}"}""")
        }, Writer()), "invalid_attribute");
        await AssertStoredAssignmentAsync(fixture.Engine, path, "0.0.0-1", "generated", "urn:example:typed", document);
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer)]
    [Arguments(WotVersionProfile.Incremental)]
    public async Task AuthoredIdAloneCannotSupplyTheRequiredWotId(WotVersionProfile profile)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath("thingdescription", "missing-wotid");
        using var document = new MemoryStream("""{"id":"urn:example:authored"}"""u8.ToArray());
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, path)
        {
            Metadata = RegistryJson.Parse("{}"),
            Document = document,
            ContentType = "application/td+json"
        }, Writer()), "invalid_attribute");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Read, path), Reader()), "not_found");
    }

    [Test]
    [Arguments("thingmodel", WotVersionProfile.SemVer, "0.0.0-1")]
    [Arguments("thingdescription", WotVersionProfile.SemVer, "0.0.0-1")]
    [Arguments("thingmodel", WotVersionProfile.Incremental, "1")]
    [Arguments("thingdescription", WotVersionProfile.Incremental, "1")]
    public async Task DocumentsWithoutIdUseExplicitPublisherIdentityWithoutRewritingBytes(
        string kind, WotVersionProfile profile, string versionId)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath(kind, "explicit-identity");
        const string document = "{\r\n  \"title\": \"No authored identifier\"\r\n}\r\n";

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            """{"wotid":"urn:example:explicit-identity"}""");

        await AssertStoredAssignmentAsync(fixture.Engine, path, versionId, "generated",
            "urn:example:explicit-identity", document);
    }

    [Test]
    [Arguments("thingmodel", WotVersionProfile.SemVer, "model", "1.2.3")]
    [Arguments("thingdescription", WotVersionProfile.SemVer, "instance", "1.2.3")]
    [Arguments("thingmodel", WotVersionProfile.Incremental, "model", "42")]
    [Arguments("thingdescription", WotVersionProfile.Incremental, "instance", "42")]
    public async Task ExplicitPublisherIdentityRetainsAuthoredVersionAssignment(
        string kind, WotVersionProfile profile, string field, string versionId)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath(kind, "authored-identity");
        var document = $$$"""{"title":"No id","version":{"{{{field}}}":"{{{versionId}}}"}}""";

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            """{"wotid":"urn:example:authored-identity"}""");

        await AssertStoredAssignmentAsync(fixture.Engine, path, versionId, "authored",
            "urn:example:authored-identity", document);
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer, "0.0.0-1")]
    [Arguments(WotVersionProfile.Incremental, "1")]
    public async Task MissingBothIdentitiesRejectsWithoutAllocatingARevision(
        WotVersionProfile profile, string versionId)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath("thingmodel", "missing-identity");
        var error = await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine,
            RegistryAction.Replace, path, """{"title":"No identity"}""", "{}"))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("An identity must be supplied.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("invalid_attribute");

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, """{"title":"No identity"}""",
            """{"wotid":"urn:example:missing-identity"}""");
        await AssertStoredAssignmentAsync(fixture.Engine, path, versionId, "generated",
            "urn:example:missing-identity", """{"title":"No identity"}""");
    }

    [Test]
    [Arguments("null")]
    [Arguments("42")]
    [Arguments("{}")]
    public async Task ExplicitPublisherIdentityDoesNotReplaceAnInvalidAuthoredId(string invalidId)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath("thingmodel", "invalid-identity");
        var error = await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine,
            RegistryAction.Replace, path, $$"""{"id":{{invalidId}}}""",
            """{"wotid":"urn:example:invalid-identity"}"""))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("An invalid id must be rejected.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("invalid_attribute");
    }

    [Test]
    [Arguments("thingdescription")]
    [Arguments("thingmodel")]
    public async Task DeclaredWotIdMustMatchTheAuthoredIdVerbatim(string kind)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath(kind, "identity-conflict");
        const string document = """{"id":"urn:example:Authored"}""";
        await ExpectCode(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            """{"wotid":"urn:example:authored"}"""), "invalid_attribute");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(path.EscapedPath + "$details")), Reader()), "not_found");

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            """{"wotid":"urn:example:Authored"}""");
        await AssertStoredAssignmentAsync(fixture.Engine, path, "0.0.0-1", "generated", "urn:example:Authored", document);
    }

    [Test]
    [Arguments("thingmodel", """{ "id" : "urn:example:tm-authored", "version" : { "model" : "1.2.3", "instance" : "9.8.7" }, "title" : "preserve this formatting" }""", "1.2.3", "authored", "urn:example:tm-authored")]
    [Arguments("thingdescription", """{ "id" : "urn:example:td-authored", "version" : { "model" : "9.8.7", "instance" : "4.5.6" }, "title" : "preserve this formatting" }""", "4.5.6", "authored", "urn:example:td-authored")]
    [Arguments("thingmodel", """{ "id" : "urn:example:tm-wrong-term", "version" : { "instance" : "9.8.7" }, "title" : "wrong term is not the model version" }""", "0.0.0-1", "generated", "urn:example:tm-wrong-term")]
    [Arguments("thingdescription", """{ "id" : "urn:example:td-wrong-term", "version" : { "model" : "1.2.3" }, "title" : "wrong term is not the instance version" }""", "0.0.0-1", "generated", "urn:example:td-wrong-term")]
    [Arguments("thingmodel", """{ "id":"urn:example:legacy", "version":{"model":"vendor-r7"} }""", "0.0.0-1", "generated", "urn:example:legacy")]
    [Arguments("thingdescription", """{ "id":"urn:example:legacy", "version":{"instance":"vendor-r7"} }""", "0.0.0-1", "generated", "urn:example:legacy")]
    public async Task ExecuteAsyncAssignsAuthoredTermByResourceKindAndPreservesDocument(
        string resourceSingular, string sourceDocument, string expectedVersionId, string expectedOrigin, string expectedWotId)
    {
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath(resourceSingular, "subject");

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, resourcePath, sourceDocument, "{}");

        await AssertStoredAssignmentAsync(fixture.Engine, resourcePath, expectedVersionId, expectedOrigin,
            expectedWotId, sourceDocument);
    }

    [Test]
    [Arguments("thingdescription", "instance", false, "application/td+json", false)]
    [Arguments("thingmodel", "model", false, "application/tm+json", false)]
    [Arguments("thingdescription", "instance", true, "application/td+json", false)]
    [Arguments("thingmodel", "model", true, "application/tm+json", false)]
    [Arguments("thingdescription", "instance", false, "application/td+json; charset=utf-8", true)]
    public async Task EmbeddedWotDocumentDefaultsToItsDomainMediaTypeInsteadOfTheMetadataEnvelope(
        string kind, string versionAttribute, bool base64, string mediaType, bool explicitType)
    {
        var fixture = CreateWotFixture();
        var resource = fixture.ResourcePath(kind, "embedded");
        var version = VersionPath(resource, "1.0.0");
        var document = $$$"""
            {
              "id" : "urn:test:em\u0062edded", "version": { "{{{versionAttribute}}}" : "1.0.0" },
              "title": "caf\u00e9", "extension": [ 1.200e+2, true ]
            }
            """;
        var (member, value) = base64
            ? (kind + "base64", "\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes(document)) + "\"")
            : (kind, document);
        var typeField = explicitType ? $",\"contenttype\":\"{mediaType}\"" : "";
        await fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version.EscapedPath + "$details"))
        {
            ContentType = "application/json",
            Metadata = RegistryJson.Parse($$$"""{"wotid":"urn:test:embedded","{{{member}}}":{{{value}}}{{{typeField}}} }""")
        }, Writer());
        var details = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(version.EscapedPath + "$details")), Reader());
        await Assert.That(details.Metadata!.RootElement.TryGetProperty("contenttype", out _)).IsEqualTo(explicitType);
        var served = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read, version), Reader());
        await Assert.That(served.ContentType).IsEqualTo(mediaType);
        await AssertStoredAssignmentAsync(fixture.Engine, resource, "1.0.0", "authored",
            "urn:test:embedded", document, explicitType ? mediaType : null);
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer, "1.0.0", "2.0.0")]
    [Arguments(WotVersionProfile.Incremental, "1", "2")]
    public async Task NestedWotPublicationUsesEachOriginalObjectTokenForAssignmentAndStorage(
        WotVersionProfile profile, string first, string second)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath("thingmodel", "pump");
        var firstDocument = $$$"""{ "id":"urn:test:pump", "version":{"model":"{{{first}}}"}, "title":"\u0041" }""";
        var secondDocument = $$$"""{"id":"urn:test:pump","version":{"model":"{{{second}}}"},"title":"B" }""";
        var input = $$$$"""
            {"pump":{"versions":{
              "{{{{second}}}}":{"wotid":"urn:test:pump","thingmodel":{{{{secondDocument}}}}},
              "{{{{first}}}}":{"wotid":"urn:test:pump","thingmodel":{{{{firstDocument}}}}}
            }}}
            """;
        var collection = path.ToXid()[..path.ToXid().LastIndexOf('/')];
        await fixture.Engine.ExecuteAsync(new(RegistryAction.Post, RegistryPath.Parse(collection))
        {
            Metadata = RegistryJson.Parse(input)
        }, Writer());
        await AssertStoredAssignmentAsync(fixture.Engine, path, first, "authored", "urn:test:pump", firstDocument);
        await AssertStoredAssignmentAsync(fixture.Engine, path, second, "authored", "urn:test:pump", secondDocument);
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, VersionPath(path, first), firstDocument, "{}");
        if (profile == WotVersionProfile.Incremental)
        {
            await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Replace,
                RegistryPath.Parse(VersionPath(path, first).EscapedPath + "$details"))
            {
                Metadata = RegistryJson.Parse($$$"""{"wotid":"urn:test:pump","thingmodel":{{{firstDocument.Replace("\\u0041", "A", StringComparison.Ordinal)}}}}""")
            }, Writer()), "invalid_attribute");
        }
    }

    [Test]
    public async Task InlineWotByteLimitCountsAuthoredWhitespaceBeforeStorage()
    {
        const string document = """{  "id":"urn:test:pump",  "title":"\u0041"  }""";
        var fixture = CreateWotFixture(limits: new() { MaxDocumentBytes = Encoding.UTF8.GetByteCount(document) - 1 });
        var path = fixture.ResourcePath("thingdescription", "pump");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path.EscapedPath + "$details"))
        {
            Metadata = RegistryJson.Parse($$$"""{"wotid":"urn:test:pump","thingdescription":{{{document}}}}""")
        }, Writer()), "request_too_large");
        await ExpectCode(() => Send(fixture.Engine, RegistryAction.Read, path.EscapedPath + "/meta"), "not_found");
        await Assert.That((await fixture.Engine.ReadEventBatchesAsync(Writer())).Count).IsZero();
    }

    [Test]
    [Arguments("thingdescription", "instance")]
    [Arguments("thingmodel", "model")]
    public async Task EmbeddedWotBase64ChecksDecodedBytesBeforeAssigningAVersion(string kind, string versionAttribute)
    {
        const string id = "urn:example:bounded-wot";
        var document = $$$"""{"id":"{{{id}}}","version":{"{{{versionAttribute}}}":"1.0.0"}}""";
        var exact = Encoding.UTF8.GetByteCount(document);
        var fixture = CreateWotFixture(limits: new() { MaxDocumentBytes = exact });
        var resource = fixture.ResourcePath(kind, "bounded");
        var version = VersionPath(resource, "1.0.0");
        var details = RegistryPath.Parse(version.EscapedPath + "$details");

        await ExpectCode(() => Write(document + " "), "request_too_large");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Read, details), Reader()), "not_found");

        await Write(document);
        await AssertStoredAssignmentAsync(fixture.Engine, resource, "1.0.0", "authored", id, document, null);

        ValueTask<RegistryResult> Write(string text)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            return fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, details)
            {
                Metadata = RegistryJson.Parse($$"""{"wotid":"{{id}}","{{kind}}base64":"{{encoded}}"}""")
            }, Writer());
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ThingDescriptionStorageDoesNotRequireOrInterpretAffordanceGrouping(bool grouped)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath("thingdescription", "lamp");
        var grouping = grouped ? """, "example:groups" : { "room" : ["brightness", "fade", "ready"] }""" : "";
        var document = $$"""
            {
              "@context" : ["https://www.w3.org/2022/wot/td/v1.1", {"example":"https://example.test/vocab#"}],
              "id" : "urn:example:lamp",
              "title" : "Lamp",
              "version" : { "instance" : "1.0.0" },
              "securityDefinitions" : { "nosec_sc" : { "scheme" : "nosec" } },
              "security" : ["nosec_sc"],
              "properties" : { "brightness" : { "type" : "integer", "forms" : [{ "href" : "https://lamp.test/brightness" }] } },
              "actions" : { "fade" : { "forms" : [{ "href" : "https://lamp.test/fade" }] } },
              "events" : { "ready" : { "forms" : [{ "href" : "https://lamp.test/ready" }] } }{{grouping}}
            }
            """;

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document, "{}");

        await AssertStoredAssignmentAsync(fixture.Engine, path, "1.0.0", "authored", "urn:example:lamp", document);
    }

    [Test]
    public async Task ExecuteAsyncGeneratesLowestUnusedIdentifier()
    {
        var sequential = CreateWotFixture();
        var sequentialPath = sequential.ResourcePath("thingmodel", "sequential");
        const string firstGeneratedDocument = """{ "id" : "urn:example:generated-exact" }""";
        var firstVersionPath = VersionPath(sequentialPath, "0.0.0-1");
        var firstResult = await ExecuteDocumentAsync(sequential.Engine, RegistryAction.Replace, firstVersionPath,
            firstGeneratedDocument, "{}");
        await Assert.That(firstResult.Path.EscapedPath).IsEqualTo(firstVersionPath.EscapedPath);
        await AssertStoredAssignmentAsync(sequential.Engine, sequentialPath, "0.0.0-1", "generated",
            "urn:example:generated-exact", firstGeneratedDocument);

        const string secondGeneratedDocument = """{ "id" : "urn:example:generated-exact", "title" : "the next available slot" }""";
        var secondResult = await ExecuteDocumentAsync(sequential.Engine, RegistryAction.Post, sequentialPath,
            secondGeneratedDocument, "{}");
        var secondVersionPath = VersionPath(sequentialPath, "0.0.0-2");
        await Assert.That(secondResult.Path.EscapedPath).IsEqualTo(secondVersionPath.EscapedPath);
        await AssertStoredAssignmentAsync(sequential.Engine, sequentialPath, "0.0.0-2", "generated",
            "urn:example:generated-exact", secondGeneratedDocument);

        var sparse = CreateWotFixture();
        var sparsePath = sparse.ResourcePath("thingmodel", "sparse");
        const string occupiedOne = """{ "id" : "urn:example:occupied-one", "version" : { "model" : "0.0.0-1" }, "title" : "occupied first slot" }""";
        var occupiedOnePath = VersionPath(sparsePath, "0.0.0-1");
        var occupiedOneResult = await ExecuteDocumentAsync(sparse.Engine, RegistryAction.Replace, occupiedOnePath,
            occupiedOne, "{}");
        await Assert.That(occupiedOneResult.Path.EscapedPath).IsEqualTo(occupiedOnePath.EscapedPath);
        await AssertStoredAssignmentAsync(sparse.Engine, sparsePath, "0.0.0-1", "authored",
            "urn:example:occupied-one", occupiedOne);

        const string occupiedThree = """{ "id" : "urn:example:occupied-one", "version" : { "model" : "0.0.0-3" }, "title" : "occupied third slot" }""";
        var occupiedThreePath = VersionPath(sparsePath, "0.0.0-3");
        var occupiedThreeResult = await ExecuteDocumentAsync(sparse.Engine, RegistryAction.Replace,
            occupiedThreePath, occupiedThree, "{}");
        await Assert.That(occupiedThreeResult.Path.EscapedPath).IsEqualTo(occupiedThreePath.EscapedPath);
        await AssertStoredAssignmentAsync(sparse.Engine, sparsePath, "0.0.0-3", "authored",
            "urn:example:occupied-one", occupiedThree);

        const string sparseGeneratedDocument = """{ "id" : "urn:example:occupied-one", "title" : "the free interior slot" }""";
        var sparseResult = await ExecuteDocumentAsync(sparse.Engine, RegistryAction.Post, sparsePath,
            sparseGeneratedDocument, "{}");
        var interiorVersionPath = VersionPath(sparsePath, "0.0.0-2");
        await Assert.That(sparseResult.Path.EscapedPath).IsEqualTo(interiorVersionPath.EscapedPath);
        await AssertStoredAssignmentAsync(sparse.Engine, sparsePath, "0.0.0-2", "generated",
            "urn:example:occupied-one", sparseGeneratedDocument);
    }

    [Test]
    public async Task ExecuteAsyncAcceptsMatchingSuppliedIdAndExactVersionPath()
    {
        var fixture = CreateWotFixture();
        var postPath = fixture.ResourcePath("thingmodel", "supplied");
        const string postDocument = """{ "id" : "urn:example:authored-post", "version" : { "model" : "1.2.3", "instance" : "9.8.7" }, "title" : "matching resource-level candidate" }""";
        var postResult = await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, postPath, postDocument,
            """{"versionid":"1.2.3"}""");
        var authoredPostVersionPath = VersionPath(postPath, "1.2.3");
        await Assert.That(postResult.Path.EscapedPath).IsEqualTo(authoredPostVersionPath.EscapedPath);
        await AssertStoredAssignmentAsync(fixture.Engine, postPath, "1.2.3", "authored",
            "urn:example:authored-post", postDocument);

        var exactPath = fixture.ResourcePath("thingmodel", "exact");
        const string exactDocument = """{ "id" : "urn:example:authored-exact", "version" : { "model" : "2.3.4", "instance" : "8.7.6" }, "title" : "matching exact Version route" }""";
        var exactVersionPath = VersionPath(exactPath, "2.3.4");
        var exactResult = await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, exactVersionPath,
            exactDocument, "{}");
        await Assert.That(exactResult.Path.EscapedPath).IsEqualTo(exactVersionPath.EscapedPath);
        await AssertStoredAssignmentAsync(fixture.Engine, exactPath, "2.3.4", "authored",
            "urn:example:authored-exact", exactDocument);
    }

    [Test]
    public async Task ExecuteAsyncRejectsMismatchedThingDescriptionVersionIdAndBuildMetadata()
    {
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath("thingdescription", "rejected");
        const string authored = """{"id":"urn:example:td","version":{"instance":"1.2.3"}}""";
        var mismatch = await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post,
            resourcePath, authored, """{"versionid":"1.2.4"}"""))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a mismatched Version id failure.");
        const string buildMetadata = """{"id":"urn:example:td-build","version":{"instance":"1.2.3+build.7"}}""";
        var invalid = await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            fixture.ResourcePath("thingdescription", "build"), buildMetadata, "{}"))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected build metadata to be rejected.");

        await Assert.That(mismatch.Diagnostic.Code).IsEqualTo("version-mismatch");
        await Assert.That(invalid.Diagnostic.Code).IsEqualTo("invalid-version");
    }

    [Test]
    [Arguments("thingmodel", "model", 122, true)]
    [Arguments("thingmodel", "model", 123, false)]
    [Arguments("thingdescription", "instance", 122, true)]
    [Arguments("thingdescription", "instance", 123, false)]
    public async Task ExecuteAsyncEnforcesTheCoreVersionIdLengthBoundary(
        string kind, string field, int prereleaseLength, bool accepted)
    {
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath(kind, "version-length");
        var authoredVersion = "1.0.0-" + new string('a', prereleaseLength);
        var document = "{\"id\":\"urn:example:version-length\",\"version\":{\"" + field +
            "\":\"" + authoredVersion + "\"}}";

        if (accepted)
        {
            await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, resourcePath, document, "{}");
            await AssertStoredAssignmentAsync(fixture.Engine, resourcePath, authoredVersion, "authored",
                "urn:example:version-length", document);
            return;
        }

        var error = await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine,
            RegistryAction.Replace, resourcePath, document, "{}"))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("An overlength SemVer must be rejected.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("invalid-version");
    }

    [Test]
    [Arguments("thingmodel", "model", "1.2.3", "generated", "1.2.3", "authored")]
    [Arguments("thingdescription", "instance", "1.2.3", "generated", "1.2.3", "authored")]
    [Arguments("thingmodel", "model", "", "authored", "0.0.0-1", "generated")]
    [Arguments("thingdescription", "instance", "", "authored", "0.0.0-1", "generated")]
    public async Task ExecuteAsyncIgnoresClientSuppliedVersionOrigin(
        string kind, string field, string authoredVersion, string suppliedOrigin, string expectedVersionId,
        string expectedOrigin)
    {
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath(kind, "version-origin");
        var version = authoredVersion.Length == 0
            ? ""
            : ",\"version\":{\"" + field + "\":\"" + authoredVersion + "\"}";
        var document = "{\"id\":\"urn:example:version-origin\"" + version + "}";

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, resourcePath, document,
            "{\"versionorigin\":\"" + suppliedOrigin + "\"}");

        await AssertStoredAssignmentAsync(fixture.Engine, resourcePath, expectedVersionId, expectedOrigin,
            "urn:example:version-origin", document);
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer)]
    [Arguments(WotVersionProfile.Incremental)]
    public async Task CaseOnlyWotIdChangeFailsBeforePublishingAnotherVersion(WotVersionProfile profile)
    {
        var fixture = CreateWotFixture(profile);
        var path = fixture.ResourcePath("thingdescription", "pump");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, """{"id":"urn:test:Pump"}""",
            """{"wotid":"urn:test:Pump"}""");
        await ExpectCode(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, path,
            """{"id":"urn:test:pump"}""", """{"wotid":"urn:test:pump"}"""), "mismatched_version_attribute");
        var details = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(path.EscapedPath + "$details")), Reader());
        await Assert.That(details.Metadata!.RootElement.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    [Arguments("thingmodel")]
    [Arguments("thingdescription")]
    public async Task ExecuteAsyncRejectsWotIdChangesAcrossResourceVersions(string kind)
    {
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath(kind, "changed-wotid");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, resourcePath,
            """{"id":"urn:example:original"}""", "{}");

        await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, resourcePath,
            """{"id":"urn:example:replacement"}""", "{}")).Throws<RegistryException>();
        var missingRevision = await Assert.That(async () => await fixture.Engine.ExecuteAsync(
            new(RegistryAction.Read, VersionPath(resourcePath, "0.0.0-2")), Reader()))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("The rejected identity change must not persist.");
        await Assert.That(missingRevision.Diagnostic.Code).IsEqualTo("not_found");
    }

    [Test]
    [Arguments("thingmodel")]
    [Arguments("thingdescription")]
    public async Task RegistryStoresDocumentsWithUnresolvedThingModelReferences(string kind)
    {
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath(kind, "unresolved-reference");
        var document = kind == "thingmodel" ? """
            {"@context":["https://www.w3.org/2022/wot/td/v1.1",
              {"tm":"https://www.w3.org/2019/wot/tm#"}],
             "@type":"tm:ThingModel","id":"urn:example:unresolved-reference","title":"Unresolved reference",
             "links":[{"rel":"tm:extends","href":"https://missing.example/models/base"}],
             "properties":{"level":{"tm:ref":"../base%2Fmodel.json#/properties/level"}}}
            """ : """
            {"@context":"https://www.w3.org/2022/wot/td/v1.1",
             "@type":"Thing","id":"urn:example:unresolved-reference","title":"Unresolved reference",
             "links":[{"rel":"type","href":"https://missing.example/models/base",
               "type":"application/tm+json"}],
              "properties":{"level":{"forms":[{"href":"../devices/lamp%2F1/level"}]}}}
            """;

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, resourcePath, document, "{}");

        await AssertStoredAssignmentAsync(fixture.Engine, resourcePath, "0.0.0-1", "generated",
            "urn:example:unresolved-reference", document);
    }

    [Test]
    [Arguments("thingmodel")]
    [Arguments("thingdescription")]
    public async Task GroupScopedLookupDoesNotHideDuplicatePublisherIdentities(string kind)
    {
        var fixture = CreateWotFixture();
        var collection = "/" + kind + "groups/group/" + kind + "s";
        foreach (var id in new[] { "one", "two" })
        {
            await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, fixture.ResourcePath(kind, id),
                """{"id":"urn:example:shared:v1"}""", "{}");
        }
        var result = await Send(fixture.Engine, RegistryAction.Read, collection, null,
            new KeyValuePair<string, string?>("filter", "wotid=urn:example:shared:v1"));
        await Assert.That(result.Metadata!.RootElement.EnumerateObject().Select(item => item.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(["one", "two"])).IsTrue();
    }

    [Test]
    public async Task DeclaredThingDescriptionPolicyRejectsBreakingMajorAndRetainsEarlierVersions()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "test",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = WotRegistryProfiles.Compile(WotVersionProfile.SemVer),
            AllowAnonymousReads = true,
            ResourceValidator = new TemperatureTypeValidator()
        }, store, new PermitPolicy());
        var path = RegistryPath.Parse("/thingdescriptiongroups/group/thingdescriptions/sensor");
        static string Description(string id, string revision, string type) => $$$"""
            {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"{{{id}}}","version":{"instance":"{{{revision}}}"},
             "properties":{"temperature":{"type":"{{{type}}}"}}
            }
            """;
        const string id = "urn:example:sensor:1";
        var first = Description(id, "1.0.0", "number");
        var second = Description(id, "1.1.0", "number");
        await ExecuteDocumentAsync(engine, RegistryAction.Post, path, first, "{}");
        await Send(engine, RegistryAction.Patch, path.ToXid() + "/meta", """{"compatibility":"backward"}""");
        await ExecuteDocumentAsync(engine, RegistryAction.Post, path, second, "{}");
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(async () => await ExecuteDocumentAsync(engine, RegistryAction.Post, path,
            Description(id, "2.0.0", "string"), "{}"), "compatibility_violation");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await AssertStoredAssignmentAsync(engine, path, "1.0.0", "authored", id, first);
        await AssertStoredAssignmentAsync(engine, path, "1.1.0", "authored", id, second);
        var compatible = Description(id, "2.0.0", "number");
        await ExecuteDocumentAsync(engine, RegistryAction.Post, path, compatible, "{}");
        var result = await Send(engine, RegistryAction.Read, path.ToXid() + "/versions/2.0.0$details");
        await Assert.That(result.Metadata!.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var other = Description("urn:example:sensor:2", "3.0.0", "number");
        await ExpectCode(async () => await ExecuteDocumentAsync(engine, RegistryAction.Post, path, other, "{}"),
            "mismatched_version_attribute");
        var otherPath = RegistryPath.Parse("/thingdescriptiongroups/group/thingdescriptions/other");
        await ExecuteDocumentAsync(engine, RegistryAction.Post, otherPath, other, "{}");
        await AssertStoredAssignmentAsync(engine, otherPath, "3.0.0", "authored", "urn:example:sensor:2", other);
    }

    private sealed class TemperatureTypeValidator : IRegistryResourceValidator
    {
        public IReadOnlyList<string> Formats => ["JSON-LD/1.1"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["JSON-LD/1.1"] = ["backward"] };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            var types = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var version in context.Versions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = version.Document.OpenRead();
                types.Add(version.VersionId, JsonNode.Parse(stream)!["properties"]!["temperature"]!["type"]!.GetValue<string>());
            }
            var results = new Dictionary<string, RegistryVersionValidation>(StringComparer.Ordinal);
            foreach (var version in context.Versions)
            {
                var ancestor = version.Metadata.RootElement.GetProperty("ancestorid").GetString()!;
                var compatible = types[ancestor] == types[version.VersionId];
                results.Add(version.VersionId, new(RegistryValidationStatus.Valid,
                    compatible ? RegistryValidationStatus.Valid : RegistryValidationStatus.Invalid));
            }
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(results);
        }
    }

    [Test]
    public async Task BreakingModelUsesANewIdentityWhileDescriptionMajorKeepsTheSameThing()
    {
        var fixture = CreateWotFixture();
        var previous = fixture.ResourcePath("thingmodel", "pump-v1");
        var successor = fixture.ResourcePath("thingmodel", "pump-v2");
        var thing = fixture.ResourcePath("thingdescription", "pump");
        static string Model(string major, string version) => $$$"""
            {"@context":"https://www.w3.org/2022/wot/td/v1.1","@type":"tm:ThingModel",
             "id":"urn:example:pump:v{{{major}}}","version":{"model":"{{{version}}}"},
             "properties":{"speed":{"type":"{{{(major == "1" ? "number" : "string")}}}"}}
            }
            """;
        static string Description(string version) => $$$"""
            {"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:device:42","version":{"instance":"{{{version}}}"}}
            """;
        foreach (var version in new[] { "1.0.0", "1.1.0", "1.1.1" })
        {
            await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, previous, Model("1", version), "{}");
        }
        await ExpectCode(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, previous,
            Model("2", "2.0.0"), "{}"), "mismatched_version_attribute");
        var alternative = "https://registry.example/catalog" + successor.ToXid();
        await Send(fixture.Engine, RegistryAction.Patch, "/thingmodelgroups/group", $$$$"""
            {"thingmodels":{
              "pump-v1":{"meta":{"deprecated":{"alternative":"{{{{alternative}}}}"}}},
              "pump-v2":{"wotid":"urn:example:pump:v2","thingmodel":{{{{Model("2", "2.0.0")}}}}}
            }}
            """);
        var oldMeta = await Send(fixture.Engine, RegistryAction.Read, previous.ToXid() + "/meta");
        var newMeta = await Send(fixture.Engine, RegistryAction.Read, successor.ToXid() + "/meta");
        await Assert.That(oldMeta.Metadata!.RootElement.GetProperty("deprecated").GetProperty("alternative").GetString()).IsEqualTo(alternative);
        await Assert.That(newMeta.Metadata!.RootElement.TryGetProperty("deprecated", out _)).IsFalse();
        foreach (var version in new[] { "1.0.0", "1.1.0", "1.1.1" })
        {
            await AssertStoredAssignmentAsync(fixture.Engine, previous, version, "authored", "urn:example:pump:v1", Model("1", version));
        }
        await AssertStoredAssignmentAsync(fixture.Engine, successor, "2.0.0", "authored", "urn:example:pump:v2", Model("2", "2.0.0"));
        foreach (var version in new[] { "1.0.0", "2.0.0" })
        {
            await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, thing, Description(version), "{}");
            await AssertStoredAssignmentAsync(fixture.Engine, thing, version, "authored", "urn:example:device:42", Description(version));
        }
        await AssertStoredAssignmentAsync(fixture.Engine, thing, "1.0.0", "authored", "urn:example:device:42", Description("1.0.0"));
    }

    [Test]
    public async Task GroupScopedWotIdQueryReturnsOnlyTheMatchingThingModel()
    {
        var fixture = CreateWotFixture();
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            fixture.ResourcePath("thingmodel", "matching"),
            """{"id":"urn:example:matching"}""", "{}");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            fixture.ResourcePath("thingmodel", "other"),
            """{"id":"urn:example:other"}""", "{}");

        var result = await Send(fixture.Engine, RegistryAction.Read,
            "/thingmodelgroups/group/thingmodels", null,
            new KeyValuePair<string, string?>("filter", "wotid=urn:example:matching"));

        await Assert.That(string.Join(',', result.Metadata!.RootElement.EnumerateObject()
            .Select(static item => item.Name))).IsEqualTo("matching");
        await Assert.That(result.Metadata.RootElement.GetProperty("matching").GetProperty("wotid").GetString())
            .IsEqualTo("urn:example:matching");
    }

    [Test]
    [Arguments("thingmodelgroups", "thingmodels")]
    [Arguments("thingdescriptiongroups", "thingdescriptions")]
    public async Task RegistryWideWotIdFilterReturnsEveryMatchingResource(string groups, string resources)
    {
        var fixture = CreateWotFixture();
        const string match = """{"id":"urn:example:shared"}""";
        const string other = """{"id":"urn:example:other"}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            RegistryPath.Parse($"/{groups}/first/{resources}/match-a"), match, """{"publisher":"First"}""");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            RegistryPath.Parse($"/{groups}/second/{resources}/match-b"), match, """{"publisher":"Second"}""");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            RegistryPath.Parse($"/{groups}/first/{resources}/other"), other, """{"publisher":"First"}""");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace,
            RegistryPath.Parse($"/{groups}/unrelated/{resources}/other"), other, "{}");

        var result = await Send(fixture.Engine, RegistryAction.Read, $"/{groups}", null,
            new("filter", $"{resources}.wotid=urn:example:shared"), new("inline", "*"));
        var found = result.Metadata!.RootElement;
        await Assert.That(found.EnumerateObject().Select(static item => item.Name).ToArray())
            .IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
        foreach (var (group, id, publisher) in new[] { ("first", "match-a", "First"), ("second", "match-b", "Second") })
        {
            var matches = found.GetProperty(group).GetProperty(resources);
            await Assert.That(matches.EnumerateObject().Select(static item => item.Name).ToArray())
                .IsEquivalentTo([id], StringComparer.Ordinal);
            var resource = matches.GetProperty(id);
            await Assert.That(resource.GetProperty("wotid").GetString()).IsEqualTo("urn:example:shared");
            await Assert.That(resource.GetProperty("publisher").GetString()).IsEqualTo(publisher);

            var scoped = await Send(fixture.Engine, RegistryAction.Read, $"/{groups}/{group}/{resources}", null,
                new KeyValuePair<string, string?>("filter", "wotid=urn:example:shared"));
            await Assert.That(scoped.Metadata!.RootElement.EnumerateObject().Select(static item => item.Name).ToArray())
                .IsEquivalentTo([id], StringComparer.Ordinal);
        }
    }

    [Test]
    [Arguments("thingdescriptiongroups", "thingmodelgroups", "thingdescriptions")]
    [Arguments("thingmodelgroups", "thingdescriptiongroups", "thingmodels")]
    public async Task WotResourceCanOnlyBeWrittenUnderItsCorrespondingGroupType(
        string owningGroups, string otherGroups, string resources)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = CreateWotFixture(persistence: persistence).Engine;
        const string document = """{"id":"urn:example:typed"}""";
        using var before = await persistence.ReadSnapshotAsync();
        await ExpectCode(async () => await ExecuteDocumentAsync(engine, RegistryAction.Replace,
            RegistryPath.Parse($"/{otherGroups}/g/{resources}/typed"), document, "{}"), "unknown_resource_type");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);

        var path = $"/{owningGroups}/g/{resources}/typed";
        await ExecuteDocumentAsync(engine, RegistryAction.Replace, RegistryPath.Parse(path), document, "{}");
        var metadata = (await Send(engine, RegistryAction.Read, path + "$details")).Metadata!.RootElement;
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(path);
        await Assert.That(metadata.GetProperty("wotid").GetString()).IsEqualTo("urn:example:typed");
    }

    [Test]
    public async Task ExecuteAsyncRejectsInvalidSuppliedVersionIdBeforeAssignmentComparison()
    {
        var fixture = CreateWotFixture();
        var error = await Assert.That(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post,
            fixture.ResourcePath("thingmodel", "invalid-version-id"),
            """{"id":"urn:example:invalid-version-id","version":{"model":"1.2.3"}}""",
            """{"versionid":"invalid+id"}"""))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("An invalid Version id must be rejected.");

        await Assert.That(error.Diagnostic.Code).IsEqualTo("invalid-version");
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer, "thingmodel", "1.0.0")]
    [Arguments(WotVersionProfile.SemVer, "thingdescription", "1.0.0")]
    [Arguments(WotVersionProfile.Incremental, "thingmodel", "1")]
    [Arguments(WotVersionProfile.Incremental, "thingdescription", "1")]
    public async Task NewWotVersionsRequireInspectableBytesBeforePublication(
        WotVersionProfile profile, string kind, string version)
    {
        var fixture = CreateWotFixture(profile);
        var resource = fixture.ResourcePath(kind, "missing-document");
        var path = VersionPath(resource, version).EscapedPath + "$details";
        var metadata = new JsonObject { ["wotid"] = "urn:example:missing" };
        if (profile == WotVersionProfile.Incremental) { metadata["compatibilityline"] = "urn:example:line"; }
        await ExpectCode(() => Send(fixture.Engine, RegistryAction.Replace, path, metadata.ToJsonString()), "invalid_attribute");
        metadata[kind + "url"] = "https://example.org/external";
        await ExpectCode(() => Send(fixture.Engine, RegistryAction.Replace, path, metadata.ToJsonString()), "invalid_attribute");
        await ExpectCode(() => Send(fixture.Engine, RegistryAction.Read, path), "not_found");
        await Assert.That(await fixture.Engine.ReadEventBatchesAsync(Writer())).IsEmpty();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ExecuteAsyncLateSemVerPatchDoesNotReplaceNewerDefault(bool description, bool sticky)
    {
        var persistence = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(persistence: persistence);
        var resourcePath = fixture.ResourcePath(description ? "thingdescription" : "thingmodel", "late-patch");
        var versionMember = description ? "instance" : "model";
        string Document(string version) => "{\r\n  \"id\" : \"urn:example:pump\", \"title\":\"Pump \\u00e9\", \"version\":{\"" +
            versionMember + "\":\"" + version + "\"}\r\n}\t\r\n";

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, resourcePath, Document("1.0.0"), "{}");
        var metaPath = resourcePath.EscapedPath + "/meta";
        if (sticky)
        {
            await Send(fixture.Engine, RegistryAction.Patch, metaPath, """{"defaultversionid":"1.0.0"}""");
        }
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, resourcePath, Document("1.1.0"), "{}");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, VersionPath(resourcePath, "1.0.1"),
            Document("1.0.1"), "{}");

        var reopened = CreateWotFixture(persistence: persistence).Engine;
        var expected = sticky ? "1.0.0" : "1.1.0";
        var metadata = await reopened.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(metaPath)), Reader());
        await Assert.That(metadata.Metadata!.RootElement.GetProperty("defaultversionid").GetString()).IsEqualTo(expected);
        await Assert.That(metadata.Metadata.RootElement.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
        await AssertDocumentBytes(resourcePath, expected);
        await AssertDocumentBytes(VersionPath(resourcePath, "1.0.1"), "1.0.1");
        var history = (await Send(reopened, RegistryAction.Read, resourcePath.EscapedPath + "/versions")).Metadata!.RootElement;
        await Assert.That(history.EnumerateObject().Count()).IsEqualTo(3);
        await Assert.That(history.GetProperty("1.0.0").GetProperty("ancestorid").GetString()).IsEqualTo("1.0.0");
        await Assert.That(history.GetProperty("1.0.1").GetProperty("ancestorid").GetString()).IsEqualTo("1.0.0");
        await Assert.That(history.GetProperty("1.1.0").GetProperty("ancestorid").GetString()).IsEqualTo("1.0.1");

        async Task AssertDocumentBytes(RegistryPath path, string version)
        {
            var result = await reopened.ExecuteAsync(new(RegistryAction.Read, path), Reader());
            using var stream = result.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            await Assert.That(bytes.ToArray().AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Document(version)))).IsTrue();
        }
    }

    [Test]
    public async Task ConcurrentGeneratedAssignmentsCommitAtMostOneClaimAndRetryUsesTheNextId()
    {
        var persistence = new InMemoryRegistryPersistence();
        var first = CreateWotFixture(persistence: persistence);
        var second = CreateWotFixture(persistence: persistence);
        var resourcePath = first.ResourcePath("thingmodel", "concurrent");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participants = 0;
        var context = new RegistryOperationContext(Writer().Caller)
        {
            PrepareResponseAsync = async (_, ct) =>
            {
                if (Interlocked.Increment(ref participants) == 2) { ready.SetResult(); }
                await ready.Task.WaitAsync(ct);
            }
        };

        async Task<string?> Attempt(WotFixture fixture, string title)
        {
            using var document = new MemoryStream(Encoding.UTF8.GetBytes(
                "{\"id\":\"urn:example:concurrent\",\"title\":\"" + title + "\"}"), writable: false);
            try
            {
                var result = await fixture.Engine.ExecuteAsync(new(RegistryAction.Post, resourcePath)
                {
                    Document = document,
                    Metadata = RegistryJson.Parse("""{"wotid":"urn:example:concurrent"}""")
                }, context);
                await Assert.That(result.Path.EscapedPath)
                    .IsEqualTo(VersionPath(resourcePath, "0.0.0-1").EscapedPath);
                return title;
            }
            catch (RegistryConcurrencyException)
            {
                return null;
            }
        }

        var outcomes = await Task.WhenAll(Attempt(first, "first"), Attempt(second, "second"))
            .WaitAsync(TimeSpan.FromSeconds(15));
        var committedTitles = outcomes.Where(static title => title is not null).ToArray();
        await Assert.That(committedTitles.Length).IsEqualTo(1);
        var committedDocument = "{\"id\":\"urn:example:concurrent\",\"title\":\"" + committedTitles[0] + "\"}";
        await AssertStoredAssignmentAsync(first.Engine, resourcePath, "0.0.0-1", "generated",
            "urn:example:concurrent", committedDocument);

        var retry = await ExecuteDocumentAsync(first.Engine, RegistryAction.Post, resourcePath,
            """{"id":"urn:example:concurrent","title":"retry"}""", "{}");
        await Assert.That(retry.Path.EscapedPath)
            .IsEqualTo(VersionPath(resourcePath, "0.0.0-2").EscapedPath);
        await AssertStoredAssignmentAsync(first.Engine, resourcePath, "0.0.0-2", "generated",
            "urn:example:concurrent", """{"id":"urn:example:concurrent","title":"retry"}""");
    }

    [Test]
    [Arguments("thingdescription", "json-ld/1.1")]
    [Arguments("thingdescription", "JSON-LD/1.0")]
    [Arguments("thingmodel", "json-ld/1.1")]
    [Arguments("thingmodel", "JSON-LD/1.0")]
    public async Task WotPublicationAcceptsOnlyTheExactJsonLdFormat(string kind, string invalidFormat)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath(kind, "format");
        const string document = """{"id":"urn:example:format"}""";
        await ExpectCode(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            $$"""{"format":"{{invalidFormat}}"}"""), "invalid_attribute");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(path.EscapedPath + "$details")), Reader()), "not_found");

        var created = await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            """{"format":"JSON-LD/1.1"}""");
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        var details = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(path.EscapedPath + "$details")), Reader());
        await Assert.That(details.Metadata!.RootElement.GetProperty("format").GetString()).IsEqualTo("JSON-LD/1.1");
    }

    [Test]
    [Arguments("thingdescription")]
    [Arguments("thingmodel")]
    public async Task WotPublicationRetainsAdvisoryMetadataAndRejectsAnUnrecognizedMaturity(string kind)
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath(kind, "provenance");
        const string document = """{"id":"urn:example:provenance"}""";
        const string metadata = """
            {"publisher":"Fixture Publisher","standardsbody":"Fixture Organization",
             "canonicalurl":"https://upstream.example/wot/sample","license":"MIT",
             "maturity":"Standard","xfixture":{"values":[1,"two"]}}
            """;
        await ExpectCode(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document,
            metadata.Replace("\"Standard\"", "\"standard\"", StringComparison.Ordinal)), "invalid_attribute");
        await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(path.EscapedPath + "$details")), Reader()), "not_found");

        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, path, document, metadata);
        var details = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(path.EscapedPath + "$details")), Reader());
        var published = details.Metadata!.RootElement;
        var expected = RegistryJson.Parse(metadata).RootElement;
        foreach (var name in new[] { "publisher", "standardsbody", "canonicalurl", "license", "maturity" })
        {
            await Assert.That(published.GetProperty(name).GetString()).IsEqualTo(expected.GetProperty(name).GetString());
        }
        var values = published.GetProperty("xfixture").GetProperty("values");
        await Assert.That(values.GetArrayLength()).IsEqualTo(2);
        await Assert.That(values[0].GetInt32()).IsEqualTo(1);
        await Assert.That(values[1].GetString()).IsEqualTo("two");
        await AssertStoredAssignmentAsync(fixture.Engine, path, "0.0.0-1", "generated", "urn:example:provenance", document);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ResolvedDescriptionPublicationCreatesANewVersionAndRetainsAuthoredSource(bool authoredVersion)
    {
        var fixture = CreateWotFixture();
        var source = fixture.ResourcePath("thingdescription", "authored");
        var view = fixture.ResourcePath("thingdescription", "resolved");
        const string authored = """{"id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"authored"}""";
        const string first = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"resolved"}""";
        const string changed = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","version":{"instance":"2.0.0"},"title":"changed view"}""";
        var firstBytes = authoredVersion ? first : """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","title":"resolved"}""";
        var changedBytes = authoredVersion ? changed : """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","title":"changed view"}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, source, authored, "{}");
        using var mixed = new MemoryStream(Encoding.UTF8.GetBytes(changed));
        await ExpectCode(() => fixture.Engine.PublishResolvedWotDescriptionAsync(source, mixed, Writer(),
            RegistryJson.Parse("""{"wotid":"urn:example:lamp"}""")), "policy_denied");

        if (!authoredVersion)
        {
            await ExpectCode(() => Publish(firstBytes), "invalid-version");
            await ExpectCode(() => Publish(changedBytes), "invalid-version");
            await ExpectCode(() => fixture.Engine.ExecuteAsync(new(RegistryAction.Read, view), Reader()), "not_found");
            return;
        }
        var initial = await Publish(firstBytes);
        const string oldId = "1.0.0";
        await Assert.That(initial.Path.EscapedPath).IsEqualTo(VersionPath(view, oldId).EscapedPath);
        await ExpectCode(() => Publish(changed.Replace("2.0.0", "1.0.0", StringComparison.Ordinal)),
            "wot_publication_version_exists");
        var next = await Publish(changedBytes);
        const string newId = "2.0.0";
        await Assert.That(next.Path.EscapedPath).IsEqualTo(VersionPath(view, newId).EscapedPath);
        const string origin = "authored";
        await AssertStoredAssignmentAsync(fixture.Engine, view, oldId, origin, "urn:example:lamp", firstBytes, "application/td+json");
        await AssertStoredAssignmentAsync(fixture.Engine, view, newId, origin, "urn:example:lamp", changedBytes, "application/td+json");
        await AssertStoredAssignmentAsync(fixture.Engine, source, "1.0.0", "authored", "urn:example:lamp", authored);
        const string ordinaryUpdate = """{"id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"Core update"}""";
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Replace, VersionPath(source, oldId), ordinaryUpdate, "{}");
        await AssertStoredAssignmentAsync(fixture.Engine, source, oldId, origin, "urn:example:lamp", ordinaryUpdate);

        async ValueTask<RegistryResult> Publish(string bytes)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(bytes), writable: false);
            return await fixture.Engine.PublishResolvedWotDescriptionAsync(view, stream, Writer(),
                RegistryJson.Parse("""{"wotid":"urn:example:lamp"}"""));
        }
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer)]
    [Arguments(WotVersionProfile.Incremental)]
    public async Task ExplicitResolvedPublicationRequiresMatchingPublisherIdentity(WotVersionProfile profile)
    {
        var store = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(profile, persistence: store);
        var path = fixture.ResourcePath("thingdescription", "resolved");
        using var before = await store.ReadSnapshotAsync();
        foreach (var metadata in new[] { null, RegistryJson.Parse("{}"), RegistryJson.Parse("""{"wotid":"urn:example:Lamp"}""") })
        {
            using var stream = new MemoryStream("""{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp"}"""u8.ToArray());
            await ExpectCode(() => fixture.Engine.PublishResolvedWotDescriptionAsync(path, stream, Writer(), metadata), "invalid_attribute");
        }
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    [Test]
    public async Task ResolvedDescriptionPublicationRejectsThingModelTargets()
    {
        var fixture = CreateWotFixture();
        var path = fixture.ResourcePath("thingmodel", "not-a-view");
        using var stream = new MemoryStream("""{"id":"urn:example:lamp"}"""u8.ToArray(), writable: false);
        var failure = await Assert.That(async () => await fixture.Engine.PublishResolvedWotDescriptionAsync(path, stream, Writer()))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_request");
    }

    [Test]
    [Arguments("replace")]
    [Arguments("media-type")]
    [Arguments("version-delete")]
    [Arguments("resource-delete")]
    [Arguments("prune")]
    public async Task ResolvedDescriptionPublicationRetainsExactBytesAcrossSubsequentMutations(string operation)
    {
        var persistence = new InMemoryRegistryPersistence();
        int? maxVersions = operation == "prune" ? 1 : null;
        var fixture = CreateWotFixture(persistence: persistence, descriptionMaxVersions: maxVersions);
        var resource = fixture.ResourcePath("thingdescription", "retained");
        var version = VersionPath(resource, "1.0.0");
        const string view = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"retained"}""";
        const string changed = """{"id":"urn:example:lamp","version":{"instance":"2.0.0"},"title":"replacement"}""";
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(view), writable: false))
        {
            await fixture.Engine.PublishResolvedWotDescriptionAsync(resource, stream, Writer(),
                RegistryJson.Parse("""{"wotid":"urn:example:lamp"}"""));
        }

        var engine = CreateWotFixture(persistence: persistence, descriptionMaxVersions: maxVersions).Engine;
        using var before = await persistence.ReadSnapshotAsync();
        var failure = await Assert.That(async () =>
        {
            switch (operation)
            {
                case "replace":
                    await ExecuteDocumentAsync(engine, RegistryAction.Replace, version,
                        changed.Replace("2.0.0", "1.0.0", StringComparison.Ordinal), "{}");
                    break;
                case "media-type":
                    await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(version.ToXid() + "$details"))
                    {
                        Metadata = RegistryJson.Parse("""{"contenttype":"application/td+json; charset=utf-8"}""")
                    }, Writer());
                    break;
                case "prune":
                    await ExecuteDocumentAsync(engine, RegistryAction.Post, resource, changed, "{}");
                    break;
                default:
                    await engine.ExecuteAsync(new(RegistryAction.Delete, operation == "resource-delete" ? resource : version), Writer());
                    break;
            }
        }).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("policy_denied");
        await AssertStoredAssignmentAsync(engine, resource, "1.0.0", "authored", "urn:example:lamp", view, "application/td+json");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var details = RegistryPath.Parse(version.ToXid() + "$details");
        await engine.ExecuteAsync(new(RegistryAction.Patch, details)
        {
            Metadata = RegistryJson.Parse("""{"description":"Updated bookkeeping"}""")
        }, Writer());
        var updated = await engine.ExecuteAsync(new(RegistryAction.Read, details), Reader());
        await Assert.That(updated.Metadata!.RootElement.GetProperty("description").GetString()).IsEqualTo("Updated bookkeeping");
        await AssertStoredAssignmentAsync(engine, resource, "1.0.0", "authored", "urn:example:lamp", view, "application/td+json");
    }

    [Test]
    public async Task ResolvedDescriptionRetainsSeparateClosureFingerprintsForFreshInstances()
    {
        var persistence = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(persistence: persistence);
        var resource = fixture.ResourcePath("thingdescription", "fingerprinted");
        const string view = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"unchanged content"}""";
        var next = view.Replace("1.0.0", "2.0.0", StringComparison.Ordinal);
        var first = "sha256:" + new string('a', 64);
        var second = "sha256:" + new string('b', 64);
        using var rejectedDocument = new MemoryStream(Encoding.UTF8.GetBytes(view), writable: false);
        var invalid = await Assert.That(async () => await fixture.Engine.PublishResolvedWotDescriptionAsync(
            resource, rejectedDocument, Writer(), closureFingerprint: "sha256:" + new string('A', 64))).Throws<ArgumentException>();
        await Assert.That(invalid!.ParamName).IsEqualTo("closureFingerprint");
        await Assert.That(rejectedDocument.Position).IsEqualTo(0L);

        var initial = await Publish(view, first);
        await ExpectCode(() => Publish(view, second), "wot_publication_version_exists");
        var updated = await Publish(next, second);
        await Assert.That(initial.Path.ToXid()).IsEqualTo(VersionPath(resource, "1.0.0").ToXid());
        await Assert.That(updated.Path.ToXid()).IsEqualTo(VersionPath(resource, "2.0.0").ToXid());
        var reopened = CreateWotFixture(persistence: persistence).Engine;
        await Assert.That(await reopened.ReadResolvedWotDescriptionFingerprintAsync(initial.Path, Reader())).IsEqualTo(first);
        await Assert.That(await reopened.ReadResolvedWotDescriptionFingerprintAsync(updated.Path, Reader())).IsEqualTo(second);
        await Assert.That(await reopened.ReadResolvedWotDescriptionFingerprintAsync(VersionPath(resource, "0.0.0-3"), Reader())).IsNull();
        await AssertStoredAssignmentAsync(reopened, resource, "1.0.0", "authored", "urn:example:lamp", view, "application/td+json");
        await AssertStoredAssignmentAsync(reopened, resource, "2.0.0", "authored", "urn:example:lamp", next, "application/td+json");

        async ValueTask<RegistryResult> Publish(string bytes, string fingerprint)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(bytes), writable: false);
            return await fixture.Engine.PublishResolvedWotDescriptionAsync(resource, stream, Writer(),
                RegistryJson.Parse("""{"wotid":"urn:example:lamp"}"""), closureFingerprint: fingerprint);
        }
    }

    [Test]
    [Arguments(WotVersionProfile.SemVer, "1.0.0", "1.0.1")]
    [Arguments(WotVersionProfile.Incremental, "1", "2")]
    public async Task DescriptorRolloverKeepsEachExactPublishedViewAndRejectsOrdinarySources(
        WotVersionProfile profile, string firstId, string nextId)
    {
        var store = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(profile, store);
        var descriptors = new RegistryEngine(new()
        {
            RegistryId = "descriptors",
            PublicRoot = new("https://descriptors.example/registry"),
            Model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor),
            ProtectPublishedDescriptors = true
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var descriptor = RegistryPath.Parse("/descriptorgroups/g/descriptors/pump");
        var view = fixture.ResourcePath("thingdescription", "view");
        var source = fixture.ResourcePath("thingdescription", "source");
        string Document(string id) => $$$"""{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:pump","version":{"instance":"{{{id}}}"}}""";
        ValueTask<RegistryResult> Publish(RegistryPath version) =>
            descriptors.PublishResolvedWotDescriptorAsync(descriptor, Writer(), fixture.Engine, version, Writer(), "pump");
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, source, Document(firstId), "{}");
        await ExpectCode(() => Publish(VersionPath(source, firstId)), "not_found");
        await Assert.That(async () => await Publish(view)).Throws<ArgumentException>();
        await Assert.That(await descriptors.ReadEventBatchesAsync(Writer())).IsEmpty();

        foreach (var (instance, digest, sequence) in new[] { (firstId, 'a', "1"), (nextId, 'b', "2") })
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(Document(instance)));
            var current = await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(view, input,
                "sha256:" + new string(digest, 64), Writer());
            var publication = await Publish(current.Version);
            await Assert.That(publication.Path.VersionId!.Value).IsEqualTo(sequence);
            await Assert.That(publication.Metadata!.RootElement.GetProperty("self").GetString())
                .IsEqualTo("https://descriptors.example/registry" + descriptor.ToXid() + "/versions/" + sequence);
        }
        using var before = await store.ReadSnapshotAsync();
        var events = await fixture.Engine.ReadEventBatchesAsync(Writer());
        foreach (var (path, body) in new (string, string?)[]
        {
            (view.ToXid() + "/versions/" + firstId, null),
            (view.ToXid(), null),
            ("/thingdescriptiongroups/group", null),
            ("/thingdescriptiongroups/group/thingdescriptions", """{"source":{},"view":{}}""")
        })
        {
            await ExpectCode(() => Send(fixture.Engine, RegistryAction.Delete, path, body), "policy_denied");
            using var after = await store.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That((await fixture.Engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events.Count);
            await AssertStoredAssignmentAsync(fixture.Engine, source, firstId, "authored", "urn:example:pump", Document(firstId));
        }
        foreach (var (instance, sequence) in new[] { (firstId, "1"), (nextId, "2") })
        {
            var retained = await Send(descriptors, RegistryAction.Read, descriptor.ToXid() + "/versions/" + sequence);
            await Assert.That(retained.Metadata!.RootElement.GetProperty("thingdescription").GetProperty("pump").GetProperty("url").GetString())
                .IsEqualTo("https://registry.example/catalog" + view.ToXid() + "/versions/" + instance);
            await AssertStoredAssignmentAsync(fixture.Engine, view, instance, "authored", "urn:example:pump", Document(instance), "application/td+json");
        }
    }

    [Test]
    public async Task ConditionalResolvedDescriptionReusesIdenticalInputsAndPublishesEitherChange()
    {
        var persistence = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(persistence: persistence);
        var resource = fixture.ResourcePath("thingdescription", "conditional");
        const string view = """{"@context":["https://www.w3.org/2022/wot/td/v1.1",{}],"id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"unchanged resolved bytes"}""";
        var changedView = view.Replace("unchanged", "changed", StringComparison.Ordinal);
        var firstClosure = "sha256:" + new string('a', 64);
        var secondClosure = "sha256:" + new string('b', 64);
        var first = await Publish(view, firstClosure);
        await Assert.That(first.Published).IsTrue();
        await ExpectCode(async () => await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, resource,
            """{"id":"urn:example:lamp","version":{"instance":"3.0.0"},"title":"ordinary default"}""", "{}"), "policy_denied");

        using var before = await persistence.ReadSnapshotAsync();
        var unchanged = await Publish(view, firstClosure);
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(unchanged.Published).IsFalse();
        await Assert.That(unchanged.Version.ToXid()).IsEqualTo(first.Version.ToXid());
        await Assert.That(after.Generation).IsEqualTo(before.Generation);

        var staleClosure = await Assert.That(async () => await Publish(view, secondClosure)).Throws<RegistryException>();
        await Assert.That(staleClosure!.Diagnostic.Code).IsEqualTo("wot_publication_version_exists");
        var staleView = await Assert.That(async () => await Publish(changedView, firstClosure)).Throws<RegistryException>();
        await Assert.That(staleView!.Diagnostic.Code).IsEqualTo("wot_publication_version_exists");
        var closureChanged = await Publish(view.Replace("1.0.0", "2.0.0", StringComparison.Ordinal), secondClosure);
        var viewChanged = await Publish(changedView.Replace("1.0.0", "3.0.0", StringComparison.Ordinal), secondClosure);
        await Assert.That(closureChanged.Published && viewChanged.Published).IsTrue();
        await Assert.That(closureChanged.Version.ToXid()).IsEqualTo(VersionPath(resource, "2.0.0").ToXid());
        await Assert.That(viewChanged.Version.ToXid()).IsEqualTo(VersionPath(resource, "3.0.0").ToXid());

        async Task<WotDescriptionPublicationResult> Publish(string bytes, string closure)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(bytes), writable: false);
            return await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(resource, stream, closure, Writer());
        }
    }

    [Test]
    public async Task ConditionalResolvedDescriptionRejectsAConcurrentCommitAndRetryReusesTheWinner()
    {
        var fixture = CreateWotFixture();
        var resource = fixture.ResourcePath("thingdescription", "concurrent");
        var view = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"resolved"}"""u8.ToArray();
        var fingerprint = "sha256:" + new string('a', 64);
        WotDescriptionPublicationResult? winner = null;
        var contender = new RegistryOperationContext(Writer().Caller)
        {
            PrepareResponseAsync = async (_, token) =>
            {
                using var winningDocument = new MemoryStream(view, writable: false);
                winner = await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(
                    resource, winningDocument, fingerprint, Writer(), token);
            }
        };
        using var losingDocument = new MemoryStream(view, writable: false);
        await Assert.That(async () => await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(
            resource, losingDocument, fingerprint, contender)).Throws<RegistryConcurrencyException>();
        await Assert.That(winner!.Published).IsTrue();
        using var retryDocument = new MemoryStream(view, writable: false);
        var retried = await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(resource, retryDocument, fingerprint, Writer());
        await Assert.That(retried.Published).IsFalse();
        await Assert.That(retried.Version.ToXid()).IsEqualTo(winner.Version.ToXid());
    }

    [Test]
    [Arguments(false, """{"id":"urn:example:lamp"}""")]
    [Arguments(true, """{"@context":["https://www.w3.org/2022/wot/td/v1.0"],"id":"urn:example:lamp"}""")]
    public async Task ExplicitResolvedPublicationRejectsMissingTdContextButOrdinaryStorageDoesNot(
        bool conditional, string bytes)
    {
        var persistence = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(persistence: persistence);
        var resource = fixture.ResourcePath("thingdescription", "context");
        using var before = await persistence.ReadSnapshotAsync();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes(bytes), writable: false);
        var failure = await Assert.That(async () =>
        {
            if (conditional)
            {
                await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(
                    resource, document, "sha256:" + new string('a', 64), Writer());
            }
            else
            {
                await fixture.Engine.PublishResolvedWotDescriptionAsync(resource, document, Writer());
            }
        }).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Message).Contains("WoT TD 1.1 context");
        using (var after = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
        }
        await ExecuteDocumentAsync(fixture.Engine, RegistryAction.Post, resource, bytes, "{}");
        await AssertStoredAssignmentAsync(fixture.Engine, resource, "0.0.0-1", "generated", "urn:example:lamp", bytes);
    }

    [Test]
    [Arguments("same-length")]
    [Arguments("truncated")]
    [Arguments("extended")]
    public async Task ConditionalResolvedDescriptionRejectsCorruptRetainedBytes(string corruption)
    {
        var persistence = new InMemoryRegistryPersistence();
        var fixture = CreateWotFixture(persistence: persistence);
        var resource = fixture.ResourcePath("thingdescription", "corrupted");
        var original = """{"@context":"https://www.w3.org/2022/wot/td/v1.1","id":"urn:example:lamp","version":{"instance":"1.0.0"},"title":"resolved"}"""u8.ToArray();
        var closure = "sha256:" + new string('a', 64);
        using var first = new MemoryStream(original, writable: false);
        var published = await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(resource, first, closure, Writer());
        var damaged = corruption switch
        {
            "truncated" => original[..^1],
            "extended" => [.. original, (byte)' '],
            _ => (byte[])original.Clone(),
        };
        if (corruption == "same-length") { damaged[^3] ^= 1; }
        var key = published.Version.ToXid();
        using (var snapshot = await persistence.ReadSnapshotAsync())
        using (var stream = new MemoryStream(damaged, writable: false))
        using (var candidate = await persistence.PrepareAsync(snapshot.Generation,
            [RegistryMutation.PutDocument(key, snapshot.Find(key)!.Metadata, stream)]))
        {
            await candidate.CommitAsync();
        }

        using var before = await persistence.ReadSnapshotAsync();
        using var retry = new MemoryStream(original, writable: false);
        var failure = await Assert.That(async () => await fixture.Engine.PublishResolvedWotDescriptionIfChangedAsync(
            resource, retry, closure, Writer())).Throws<InvalidDataException>();
        await Assert.That(failure!.Message).Contains("differs from its recorded bytes");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    private static WotFixture CreateWotFixture(WotVersionProfile? profile = null,
        InMemoryRegistryPersistence? persistence = null, int? descriptionMaxVersions = null, RegistryLimits? limits = null)
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Wot);
        var modelSource = profile is { } selected
            ? WotRegistryProfiles.Compile(selected).Source.RootElement.GetRawText()
            : source.RootElement.GetRawText();
        var model = RegistryModel.Compile(RegistryJson.Parse(modelSource));
        var targets = model.Groups.Values.SelectMany(group => group.Resources.Values.Select(resource =>
            (Group: group, Resource: resource)));
        var thingModel = targets.Single(static item => item.Resource.Singular == "thingmodel");
        var thingDescription = targets.Single(static item => item.Resource.Singular == "thingdescription");
        if (descriptionMaxVersions is { } limit)
        {
            var authored = JsonNode.Parse(modelSource)!;
            authored["groups"]![thingDescription.Group.Plural]!["resources"]![thingDescription.Resource.Plural]!["maxversions"] = limit;
            modelSource = authored.ToJsonString();
        }
        return new(EngineTests.Create(modelSource, persistence ?? new InMemoryRegistryPersistence(), new PermitPolicy(), limits),
            new(thingModel.Group.Plural, thingModel.Resource.Plural),
            new(thingDescription.Group.Plural, thingDescription.Resource.Plural));
    }

    private static async Task<RegistryResult> ExecuteDocumentAsync(RegistryEngine engine, RegistryAction action,
        RegistryPath path, string sourceDocument, string metadata, string? contentType = null)
    {
        using var document = new MemoryStream(Encoding.UTF8.GetBytes(sourceDocument), writable: false);
        var properties = JsonNode.Parse(metadata)!.AsObject();
        if (!properties.ContainsKey("wotid") && JsonNode.Parse(sourceDocument)?["id"] is JsonValue id)
        {
            properties["wotid"] = id.DeepClone();
        }
        var operation = new RegistryOperation(action, path)
        {
            Metadata = RegistryJson.Parse(properties.ToJsonString()),
            Document = document,
            ContentType = contentType
        };
        return await engine.ExecuteAsync(operation, Writer());
    }

    private static RegistryPath VersionPath(RegistryPath resourcePath, string versionId) =>
        RegistryPath.Parse(resourcePath.EscapedPath + "/versions/" + Uri.EscapeDataString(versionId));

    private static async Task AssertStoredAssignmentAsync(RegistryEngine engine, RegistryPath resourcePath,
        string expectedVersionId, string expectedOrigin, string expectedWotId, string sourceDocument,
        string? expectedContentType = null)
    {
        var versionPath = VersionPath(resourcePath, expectedVersionId);
        var details = await engine.ExecuteAsync(
            new(RegistryAction.Read, RegistryPath.Parse(versionPath.EscapedPath + "$details")), Reader());
        var metadata = details.Metadata!.RootElement;
        await Assert.That(metadata.GetProperty("versionid").GetString()).IsEqualTo(expectedVersionId);
        await Assert.That(metadata.GetProperty("versionorigin").GetString()).IsEqualTo(expectedOrigin);
        await Assert.That(metadata.GetProperty("wotid").GetString()).IsEqualTo(expectedWotId);

        var storedDocument = await engine.ExecuteAsync(new(RegistryAction.Read, versionPath), Reader());
        await Assert.That(metadata.TryGetProperty("contenttype", out var contentType) ? contentType.GetString() : null)
            .IsEqualTo(expectedContentType);
        using var input = storedDocument.Document!.OpenRead();
        using var output = new MemoryStream();
        await input.CopyToAsync(output);
        var expectedBytes = Encoding.UTF8.GetBytes(sourceDocument);
        await Assert.That(output.ToArray().SequenceEqual(expectedBytes)).IsTrue();
    }

    private sealed record WotResourceTarget(string GroupPlural, string ResourcePlural);

    private sealed record WotFixture(RegistryEngine Engine, WotResourceTarget ThingModel,
        WotResourceTarget ThingDescription)
    {
        internal RegistryPath ResourcePath(string singular, string resourceId)
        {
            var target = singular switch
            {
                "thingmodel" => ThingModel,
                "thingdescription" => ThingDescription,
                _ => throw new ArgumentOutOfRangeException(nameof(singular))
            };
            return RegistryPath.ForResource(target.GroupPlural, RegistryId.Parse("group"), target.ResourcePlural,
                RegistryId.Parse(resourceId));
        }
    }

    [Test]
    [Arguments("012-late-patch-default")]
    [Arguments("019-generated-skip-occupied")]
    [Arguments("036-publish-authored-assignment")]
    [Arguments("058-td-publish-authored-assignment")]
    [Arguments("060-td-publish-version-mismatch")]
    [Arguments("061-td-publish-build-metadata")]
    public async Task CanonicalAssignmentVector(string vectorId)
    {
        var vector = XRegistry.WotResolution.Testing.WotResolutionVectors.Assignment(vectorId);
        var fixture = CreateWotFixture();
        var resourcePath = fixture.ResourcePath(vector.ResourceKind, "canonical-wot");
        await SeedCanonicalRegistryAsync(fixture.Engine, resourcePath, vector);
        var metadataPath = RegistryPath.Parse(resourcePath.EscapedPath + "/meta");
        var initialMetadata = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read, metadataPath), Reader());
        await Assert.That(initialMetadata.Metadata!.RootElement.GetProperty("defaultversionid").GetString())
            .IsEqualTo(vector.Registry.GetProperty("defaultversionid").GetString());
        await Assert.That(initialMetadata.Metadata.RootElement.GetProperty("defaultversionsticky").GetBoolean())
            .IsEqualTo(vector.Registry.GetProperty("defaultversionsticky").GetBoolean());

        var document = XRegistry.WotResolution.Testing.WotResolutionVectors.AssignmentDocument(vector);
        var requestedVersionId = vector.Publish.TryGetProperty("versionid", out var versionIdElement)
            ? versionIdElement.GetString()
            : null;
        var action = requestedVersionId is null ? RegistryAction.Post : RegistryAction.Replace;
        var path = requestedVersionId is null ? resourcePath : VersionPath(resourcePath, requestedVersionId);

        if (vector.Expected.TryGetProperty("error", out var expectedError))
        {
            var failure = await Assert.That(async () =>
                    await ExecuteDocumentAsync(fixture.Engine, action, path, document, "{}"))
                .Throws<RegistryException>()
                ?? throw new InvalidOperationException(
                    $"Vector '{vectorId}' expected diagnostic '{expectedError.GetString()}'.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo(expectedError.GetString());
            var unchangedMetadata = await fixture.Engine.ExecuteAsync(
                new(RegistryAction.Read, metadataPath), Reader());
            await Assert.That(unchangedMetadata.Metadata!.RootElement.GetRawText())
                .IsEqualTo(initialMetadata.Metadata.RootElement.GetRawText());
            return;
        }

        var assigned = vector.Expected.GetProperty("assigned");
        var expectedVersion = assigned.GetProperty("versionid").GetString()!;
        var expectedOrigin = assigned.GetProperty("versionorigin").GetString()!;
        var expectedDefaultVersion = assigned.GetProperty("defaultversionid").GetString()!;
        var result = await ExecuteDocumentAsync(fixture.Engine, action, path, document, "{}");
        var expectedVersionPath = VersionPath(resourcePath, expectedVersion);
        await Assert.That(result.Path.EscapedPath).IsEqualTo(expectedVersionPath.EscapedPath);
        await AssertStoredAssignmentAsync(fixture.Engine, resourcePath, expectedVersion, expectedOrigin,
            vector.WotId, document);

        var resourceMetadata = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(resourcePath.EscapedPath + "/meta")), Reader());
        await Assert.That(resourceMetadata.Metadata!.RootElement
            .GetProperty("defaultversionid").GetString()).IsEqualTo(expectedDefaultVersion);
    }

    private static async Task SeedCanonicalRegistryAsync(RegistryEngine engine, RegistryPath resourcePath,
        XRegistry.WotResolution.Testing.CanonicalWotAssignment vector)
    {
        var versions = vector.Registry.GetProperty("versions").EnumerateArray().ToArray();
        if (versions.Length == 0)
        {
            throw new InvalidDataException("A canonical assignment vector must seed at least one version.");
        }

        if (StringComparer.Ordinal.Equals(vector.Id, "019-generated-skip-occupied"))
        {
            var authoredGeneratedSlot = versions.Single(version =>
                version.GetProperty("versionid").GetString() == "0.0.0-1");
            var stableVersion = versions.Single(version =>
                version.GetProperty("versionid").GetString() == "1.1.0");
            var generatedThirdSlot = versions.Single(version =>
                version.GetProperty("versionid").GetString() == "0.0.0-3");

            await SeedCanonicalVersionAsync(engine, resourcePath, vector.WotId, authoredGeneratedSlot, first: true);
            await SeedCanonicalVersionAsync(engine, resourcePath, vector.WotId, stableVersion, first: false);

            // Fill the lower generated slot so the public assignment path can create the canonical generated 0.0.0-3.
            await ExecuteDocumentAsync(engine, RegistryAction.Post, resourcePath,
                XRegistry.WotResolution.Testing.WotResolutionVectors.Document(vector.WotId, default), "{}");
            await SeedCanonicalVersionAsync(engine, resourcePath, vector.WotId, generatedThirdSlot, first: false);
            await engine.ExecuteAsync(new(RegistryAction.Delete, VersionPath(resourcePath, "0.0.0-2")), Writer());
            return;
        }

        for (var index = 0; index < versions.Length; index++)
        {
            await SeedCanonicalVersionAsync(engine, resourcePath, vector.WotId, versions[index], first: index == 0);
        }
    }

    private static async Task SeedCanonicalVersionAsync(RegistryEngine engine, RegistryPath resourcePath,
        string wotId, System.Text.Json.JsonElement version, bool first)
    {
        var sourceDocument = XRegistry.WotResolution.Testing.WotResolutionVectors.Document(wotId, version);
        var versionId = version.GetProperty("versionid").GetString()!;
        var path = first ? resourcePath : VersionPath(resourcePath, versionId);
        await ExecuteDocumentAsync(engine, RegistryAction.Replace, path, sourceDocument, "{}");
    }
}
