// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.CatalogPublicationTests;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class CatalogPublicationTransactionTests
{
    private const string Entry = "/categories/public/registries/entry";
    private const string ValidHttp = """
        {"xregurl":"https://registry.example/root","labels":{"note":"retained"},
         "federationprofiles":[{"binding":"http","endpoint":"https://registry.example/root"}]}
        """;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RegistryIdentityIsOperatorOwnedAcrossReplacementAndRestart(bool readOnly)
    {
        const string identity = "https://EXAMPLE.test:443/registry%41";
        var model = RegistryModel.Compile(RegistryJson.Parse($$$$"""
            {"attributes":{"registryuri":{"type":"uriabsolute","readonly":{{{{(readOnly ? "true" : "false")}}}}}}}
            """));
        var options = new RegistryEngineOptions
        {
            RegistryId = "catalog",
            PublicRoot = new("https://public.example"),
            Model = model,
            InitialMetadata = RegistryJson.Parse($$"""{"registryuri":"{{identity}}"}""")
        };
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/", """{"name":"renamed"}""");
        foreach (var change in new[] { """{"registryuri":"https://example.test/registryA"}""", """{"registryuri":null}""" })
        {
            if (readOnly)
            {
                await Send(engine, RegistryAction.Patch, "/", change);
            }
            else
            {
                await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", change), "invalid_attribute");
            }
        }
        var reopened = new RegistryEngine(options with { InitialMetadata = RegistryJson.Parse("{}") }, store, new PermitPolicy());
        var root = (await Send(reopened, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("registryuri").GetString()).IsEqualTo(identity);
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("renamed");
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(reopened, RegistryAction.Replace, "/modelsource",
            """{"attributes":{"*":{"type":"any"}}}"""), "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
    }

    [Test]
    [Arguments("""{"attributes":{"registryuri":"uriabsolute"}}""", "urn:registry#fragment")]
    [Arguments("""{"attributes":{"registryuri":"uriabsolute"}}""", "urn:registry#")]
    [Arguments("""{"attributes":{"registryuri":"string"}}""", "urn:registry")]
    [Arguments("""{"attributes":{"*":"any"}}""", "urn:registry")]
    public async Task OperatorIdentityRequiresAnExplicitAbsoluteUriWithoutFragment(string model, string identity)
    {
        var options = new RegistryEngineOptions
        {
            RegistryId = "catalog",
            PublicRoot = new("https://public.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            InitialMetadata = RegistryJson.Parse($$"""{"registryuri":"{{identity}}"}""")
        };
        var error = await Assert.That(() => new RegistryEngine(options, new InMemoryRegistryPersistence(), new PermitPolicy()))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
    }

    [Test]
    public async Task UnassignedRegistryIdentityCannotBeInjectedByMetadataOrModelDefaults()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create("""{"attributes":{"registryuri":"uriabsolute"}}""", store);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", """{"registryuri":"urn:test:forged"}"""),
            "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource",
            """{"attributes":{"registryuri":{"type":"uriabsolute","required":true,"default":"urn:test:forged"}}}"""),
            "model_compliance_error");
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.TryGetProperty("registryuri", out _)).IsFalse();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsZero();
    }

    [Test]
    public async Task RejectedPatchRetainsDataOutboxGenerationAndVersionAllocation()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(), store);
        await Send(engine, RegistryAction.Replace, Entry, ValidHttp);
        var before = await Capture(engine, store);

        await ExpectCode(() => Send(engine, RegistryAction.Patch, Entry,
            """{"xregurl":"https://other.example/root","labels":{"note":"must-not-publish"}}"""), "invalid_attribute");
        await AssertUnchanged(engine, store, before);
        await ExpectCode(() => Send(engine, RegistryAction.Post, Entry,
            """{"federationprofiles":[{"binding":"git","endpoint":"https://git.example/repo","parameters":{"revision":"HEAD"}}]}"""),
            "invalid_attribute");
        await AssertUnchanged(engine, store, before);

        var next = await Send(engine, RegistryAction.Post, Entry, "{}");
        await Assert.That(next.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(next.Metadata.RootElement.TryGetProperty("xregurl", out _)).IsFalse();
        await Assert.That((await Send(engine, RegistryAction.Read, Entry + "/meta")).Metadata!.RootElement
            .GetProperty("defaultversionid").GetString()).IsEqualTo("2");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation + 1);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(2);
    }

    [Test]
    public async Task IntermediaryRequiresTargetIdentityAndCannotAlsoBeTheImplicitHttpRoot()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(), store);
        const string profiles = """[{"binding":"http","endpoint":"https://registry.example/root","via":"urn:bridge"}]""";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Entry,
            $$"""{"federationprofiles":{{profiles}}}"""), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);

        var published = await Send(engine, RegistryAction.Replace, Entry,
            $$"""{"registryuri":"urn:target","federationprofiles":{{profiles}}}""");
        await Assert.That(published.Metadata!.RootElement.GetProperty("registryuri").GetString()).IsEqualTo("urn:target");
        var before = await Capture(engine, store);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, Entry,
            """{"xregurl":"https://registry.example/root"}"""), "invalid_attribute");
        await AssertUnchanged(engine, store, before);
    }

    [Test]
    [Arguments("{}", """{"registryuri":"urn:first"}""")]
    [Arguments("""{"registryuri":"urn:first"}""", """{"registryuri":null}""")]
    [Arguments("""{"registryuri":"urn:first"}""", """{"registryuri":"urn:First"}""")]
    public async Task PublishedEntryIdentityCannotBeRewrittenEvenAfterPruning(string initial, string changed)
    {
        var model = JsonNode.Parse(CatalogModelSource())!;
        model["groups"]!["categories"]!["resources"]!["registries"]!["maxversions"] = 1;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        await Send(engine, RegistryAction.Replace, Entry, initial);
        foreach (var version in new[] { "1", "2" })
        {
            if (version == "2")
            {
                await Send(engine, RegistryAction.Post, Entry, initial.Replace("first", @"\u0066irst", StringComparison.Ordinal));
                await ExpectCode(() => Send(engine, RegistryAction.Read, Entry + "/versions/1"), "not_found");
                engine = Create(model.ToJsonString(), store);
            }
            var before = await Capture(engine, store);
            foreach (var action in new[] { RegistryAction.Patch, RegistryAction.Replace })
            {
                foreach (var path in new[] { Entry, Entry + "/versions/" + version })
                {
                    await ExpectCode(() => Send(engine, action, path, changed), "mismatched_version_attribute");
                    await AssertUnchanged(engine, store, before);
                }
            }
            await ExpectCode(() => Send(engine, RegistryAction.Post, Entry, changed), "mismatched_version_attribute");
            await AssertUnchanged(engine, store, before);
        }
        await Send(engine, RegistryAction.Patch, Entry, """{"name":"same target"}""");
        await Send(engine, RegistryAction.Replace, Entry + "-other", changed);
    }

    [Test]
    [Arguments("{}", """{"registryuri":"urn:target"}""")]
    [Arguments("""{"registryuri":"urn:target"}""", "{}")]
    [Arguments("""{"registryuri":"urn:target"}""", """{"registryuri":"urn:Target"}""")]
    [Arguments("""{"registryuri":"https://EXAMPLE.test/"}""", """{"registryuri":"https://example.test/"}""")]
    public async Task DescriptionIdentityMustMatchExactlyAcrossVersions(string initial, string changed)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(), store);
        await Send(engine, RegistryAction.Replace, Entry, initial);
        var before = await Capture(engine, store);
        await ExpectCode(() => Send(engine, RegistryAction.Post, Entry, changed), "mismatched_version_attribute");
        await AssertUnchanged(engine, store, before);

        var next = await Send(engine, RegistryAction.Post, Entry, initial.Replace("target", @"\u0074arget", StringComparison.Ordinal));
        await Assert.That(next.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("2");
    }

    [Test]
    public async Task InvalidNestedDescriptionRollsBackValidSiblings()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(), store);
        await Send(engine, RegistryAction.Replace, Entry, ValidHttp);
        var before = await Capture(engine, store);
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/", """
            {"categories":{"batch":{"registries":{
              "a-good":{"xregurl":"https://registry.example/root"},
              "z-bad":{"registrytypes":["schema"]}
            }}}}
            """), "invalid_attribute");
        await AssertUnchanged(engine, store, before);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/categories/batch"), "not_found");
    }

    [Test]
    public async Task NondefaultAndExplicitVersionWritesHaveTheSameCatalogRules()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(), store);
        await Send(engine, RegistryAction.Replace, Entry, ValidHttp);
        await Send(engine, RegistryAction.Post, Entry, "{}");
        var before = await Capture(engine, store);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, Entry + "/versions/1",
            """{"registrytypes":["schema"]}"""), "invalid_attribute");
        await AssertUnchanged(engine, store, before);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Entry + "/versions/explicit",
            """{"relationships":[{"type":"mirrors","target":"../entry"}]}"""), "invalid_attribute");
        await AssertUnchanged(engine, store, before);
        await ExpectCode(() => Send(engine, RegistryAction.Read, Entry + "/versions/explicit"), "not_found");
    }

    [Test]
    public async Task AddingCompatibilityValidatesAllStoredVersionsAndSurvivesRestart()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(compatible: false), store);
        await Send(engine, RegistryAction.Replace, Entry, """{"registrytypes":["schema"]}""");
        await Send(engine, RegistryAction.Post, Entry, "{}");
        var before = await Capture(engine, store);
        var modelBefore = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();

        var exception = await Assert.That(async () => await Send(engine, RegistryAction.Replace, "/modelsource", CatalogModelSource()))
            .Throws<RegistryException>();
        await Assert.That(exception!.Diagnostic.Code).IsEqualTo("model_compliance_error");
        await Assert.That(exception.Diagnostic.Path).IsEqualTo("/model");
        await AssertUnchanged(engine, store, before);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo(modelBefore);

        await Send(engine, RegistryAction.Patch, Entry + "/versions/1", """{"registrytypes":["urn:example:schema"]}""");
        await Send(engine, RegistryAction.Replace, "/modelsource", CatalogModelSource());
        var restarted = Create(CatalogModelSource(compatible: false), store);
        var optedIn = await Capture(restarted, store);
        await ExpectCode(() => Send(restarted, RegistryAction.Patch, Entry + "/versions/1",
            """{"registrytypes":["schema"]}"""), "invalid_attribute");
        await AssertUnchanged(restarted, store, optedIn);
        var retainedModel = (await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement;
        await Assert.That(retainedModel.GetProperty("groups").GetProperty("categories").GetProperty("resources")
            .GetProperty("registries").GetProperty("modelcompatiblewith").GetString())
            .IsEqualTo("https://xregistry.io/xreg/domains/registry/specs/model.json");
    }

    [Test]
    public async Task RemovingCompatibilityDoesNotWeakenOrdinaryCoreMetadataConstraints()
    {
        var engine = Create(CatalogModelSource());
        await Send(engine, RegistryAction.Replace, Entry, "{}");
        await Send(engine, RegistryAction.Replace, "/modelsource", CatalogModelSource(compatible: false));
        var ordinary = await Send(engine, RegistryAction.Patch, Entry, """{"registrytypes":["schema"]}""");
        await Assert.That(ordinary.Metadata!.RootElement.GetProperty("registrytypes")[0].GetString()).IsEqualTo("schema");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, Entry, """{"registrytypes":[17]}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, Entry)).Metadata!.RootElement
            .GetProperty("registrytypes")[0].GetString()).IsEqualTo("schema");
    }

    [Test]
    [Arguments("")]
    [Arguments("https://xregistry.io/xreg/domains/registry/specs/model.json#other")]
    [Arguments("https://xregistry.io/xreg/domains/Registry/specs/model.json")]
    public async Task SameSpellingDoesNotOptOrdinaryResourceModelsIntoCatalogRules(string compatibility)
    {
        var model = JsonNode.Parse(CatalogModelSource(compatible: false))!.AsObject();
        if (compatibility.Length != 0)
        {
            model["groups"]!["categories"]!["resources"]!["registries"]!["modelcompatiblewith"] = compatibility;
        }
        var engine = Create(model.ToJsonString());
        var accepted = await Send(engine, RegistryAction.Replace, Entry, """
            {"xregurl":"relative/root","registrytypes":["schema"],
             "federationprofiles":[{"binding":"","endpoint":"relative"}],
             "relationships":[{"type":"","target":"../entry"}]}
            """);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("relative/root");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("federationprofiles")[0].GetProperty("binding").GetString()).IsEqualTo("");
        await Assert.That(accepted.Metadata.RootElement.GetProperty("relationships")[0].GetProperty("target").GetString()).IsEqualTo("../entry");
    }

    [Test]
    public async Task GroupCompatibilityAloneDoesNotActivateResourceDescriptionRules()
    {
        var model = JsonNode.Parse(CatalogModelSource(compatible: false))!.AsObject();
        model["groups"]!["categories"]!["modelcompatiblewith"] = "https://xregistry.io/xreg/domains/registry/specs/model.json";
        var engine = Create(model.ToJsonString());
        await Send(engine, RegistryAction.Replace, "/categories/public", """{"xregurl":"relative/group"}""");
        var accepted = await Send(engine, RegistryAction.Replace, Entry, """{"xregurl":"relative/entry"}""");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("relative/entry");
        await Assert.That((await Send(engine, RegistryAction.Read, "/categories/public")).Metadata!.RootElement
            .GetProperty("xregurl").GetString()).IsEqualTo("relative/group");
    }

    [Test]
    public async Task ExplicitCompatibilityDispatchDoesNotDependOnCollectionSpelling()
    {
        var source = CatalogModelSource().Replace("\"categories\"", "\"buckets\"", StringComparison.Ordinal)
            .Replace("\"category\"", "\"bucket\"", StringComparison.Ordinal)
            .Replace("\"registries\"", "\"entries\"", StringComparison.Ordinal)
            .Replace("\"registry\"", "\"entry\"", StringComparison.Ordinal);
        var engine = Create(source);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/buckets/public/entries/entry",
            """{"xregurl":"relative/root"}"""), "invalid_attribute");
        var accepted = await Send(engine, RegistryAction.Replace, "/buckets/public/entries/entry", "{}");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("entryid").GetString()).IsEqualTo("entry");
        await Assert.That(accepted.Metadata.RootElement.TryGetProperty("xregurl", out _)).IsFalse();
    }

    [Test]
    public async Task CatalogRulesInspectCompletedReadonlyDefaultsNotDiscardedInput()
    {
        var model = JsonNode.Parse(CatalogModelSource())!.AsObject();
        var root = model["groups"]!["categories"]!["resources"]!["registries"]!["attributes"]!["xregurl"]!;
        root["readonly"] = true;
        root["required"] = true;
        root["default"] = "relative/root";
        await ExpectCode(() => Send(Create(model.ToJsonString()), RegistryAction.Replace, Entry, "{}"), "invalid_attribute");
        root["default"] = "https://registry.example/root";
        var engine = Create(model.ToJsonString());
        await Send(engine, RegistryAction.Replace, Entry, """{"xregurl":"relative/discarded"}""");
        var patched = await Send(engine, RegistryAction.Patch, Entry, """{"xregurl":null}""");
        await Assert.That(patched.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("https://registry.example/root");
    }

    [Test]
    public async Task UnapprovedCatalogDefaultsBlockModelActivationAndNestedWrites()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "publisher",
            PublicRoot = new("https://publisher.example/root"),
            Model = RegistryModel.Compile(RegistryJson.Parse(CatalogModelSource(compatible: false))),
            ApprovePublicMetadata = static (_, metadata, _) =>
                !metadata.TryGetProperty("authority", out var party) || party.GetString() == "urn:public"
        }, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, Entry, """{"authority":"urn:other"}""");
        var before = await Capture(engine, store);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", CatalogModelSource()), "forbidden");
        await AssertUnchanged(engine, store, before);
        await Send(engine, RegistryAction.Patch, Entry, """{"authority":"urn:public"}""");
        var model = JsonNode.Parse(CatalogModelSource())!;
        var authority = model["groups"]!["categories"]!["resources"]!["registries"]!["attributes"]!["authority"]!;
        authority["default"] = "urn:other";
        authority["required"] = true;
        await Send(engine, RegistryAction.Replace, "/modelsource", model.ToJsonString());
        var activated = await Capture(engine, store);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/categories/batch", """
            {"registries":{"ok":{"authority":"urn:public"},"unreviewed":{}}}
            """), "forbidden");
        await AssertUnchanged(engine, store, activated);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/categories/batch"), "not_found");
    }

    [Test]
    public async Task PublisherChecksCompletedDescriptionsAgainstIndependentCatalogEvidence()
    {
        const string administrator = "urn:example:administrators:catalog";
        const string endpoint = "https://service.example/registry";
        var other = Create(CatalogModelSource());
        await Send(other, RegistryAction.Replace, Entry, """{"xregurl":"https://service.example/registry"}""");
        var remoteEntry = (await Send(other, RegistryAction.Read, Entry)).Metadata!.RootElement;
        var approvedTarget = remoteEntry.GetProperty("self").GetString()!;
        await Assert.That(approvedTarget).IsEqualTo("https://registry.example/catalog" + Entry);
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "publisher",
            PublicRoot = new("https://publisher.example/root"),
            Model = RegistryModel.Compile(RegistryJson.Parse(CatalogModelSource())),
            ApprovePublicMetadata = (path, metadata, _) =>
            {
                if (path.Kind != RegistryPathKind.Version ||
                    !metadata.TryGetProperty("authority", out var party) || party.GetString() != administrator ||
                    !metadata.TryGetProperty("xregurl", out var url) || url.GetString() != endpoint) { return false; }
                if (metadata.TryGetProperty("relationships", out var links) && links.EnumerateArray().Any(link =>
                    link.GetProperty("target").GetString() != approvedTarget)) { return false; }
                if (metadata.TryGetProperty("labels", out var labels) && labels.EnumerateObject().Any(label =>
                    label.Name != "region" || label.Value.GetString() != "west")) { return false; }
                return !metadata.TryGetProperty("federationprofiles", out var profiles) ||
                    profiles.EnumerateArray().All(profile => profile.GetProperty("binding").GetString() == "vendor" &&
                        profile.GetProperty("endpoint").GetString() == "urn:public:vendor" &&
                        profile.TryGetProperty("parameters", out var parameters) &&
                        parameters.GetRawText() == """{"publicid":"plant"}""");
            }
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        var approved = $$$"""
            {"authority":"{{{administrator}}}","xregurl":"{{{endpoint}}}",
             "relationships":[{"type":"mirrors","target":"{{{approvedTarget}}}"}],
             "federationprofiles":[{"binding":"vendor","endpoint":"urn:public:vendor","parameters":{"publicid":"plant"}}]}
            """;
        await Send(engine, RegistryAction.Replace, Entry, approved);
        await Send(engine, RegistryAction.Post, Entry, approved);
        await Send(engine, RegistryAction.Patch, Entry, """{"labels":{"region":"west"}}""");
        var before = await Capture(engine, store);
        foreach (var patch in new[]
        {
            """{"authority":"urn:example:unverified"}""",
            """{"authority":null}""",
            """{"labels":{"region":"private-marker"}}""",
            """{"xregurl":"https://service.example/private-marker"}""",
            """{"relationships":[{"type":"mirrors","target":"https://service.example/registry"}]}""",
            """{"relationships":[{"type":"mirrors","target":"https://publisher.example/root/categories/public/registries/entry"}]}""",
            """{"federationprofiles":[{"binding":"vendor","endpoint":"urn:public:vendor","parameters":{"publicid":"plant","extra":{"opaque":"private-marker"}}}]}"""
        })
        {
            var failure = await Assert.That(async () => await Send(engine, RegistryAction.Patch, Entry + "/versions/1", patch))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("forbidden");
            await Assert.That(failure.ToString()).DoesNotContain("private-marker");
            await AssertUnchanged(engine, store, before);
        }
        var restarted = new RegistryEngine(options, store, new PermitPolicy());
        await ExpectCode(() => Send(restarted, RegistryAction.Post, Entry, """{"labels":{"note":"private-marker"}}"""), "forbidden");
        await AssertUnchanged(restarted, store, before);
        var next = await Send(restarted, RegistryAction.Post, Entry, approved);
        await Assert.That(next.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("3");
        await Assert.That(next.Metadata.RootElement.GetProperty("relationships")[0].GetProperty("target").GetString()).IsEqualTo(approvedTarget);
        foreach (var batch in await restarted.ReadEventBatchesAsync(Writer()))
        {
            await Assert.That(batch.Events.RootElement.GetRawText()).DoesNotContain("private-marker");
        }
    }

    [Test]
    public async Task AdvertisementsNeverAcquireReferencesOrForwardIncomingCredentials()
    {
        var forbidden = new ForbiddenReferenceAccess();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "no-acquisition",
            PublicRoot = new Uri("https://catalog.example/root"),
            Model = RegistryModel.Compile(RegistryJson.Parse(CatalogModelSource())),
            ModelCompilation = new() { Resolver = forbidden },
            DocumentReferencePolicy = forbidden
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "catalog-writer"), new Claim("test-secret", "never-forward")], "test")));
        var result = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(Entry))
        {
            Metadata = RegistryJson.Parse("""
                {"weburl":"https://127.0.0.1:1/site","authority":"urn:example:untrusted",
                 "registrytypes":["https://127.0.0.1:1/model.json"],
                 "federationprofiles":[
                  {"binding":"http","endpoint":"https://127.0.0.1:1/root"},
                  {"binding":"git","endpoint":"https://127.0.0.1:1/repo","parameters":{"revision":"refs/heads/main"}},
                  {"binding":"file","endpoint":"file:///catalog-advertisement-not-acquired","parameters":{"layout":"document-tree"}},
                  {"binding":"oci","endpoint":"oci://127.0.0.1:1/team/repo","parameters":{"reference":"stable"}}],
                 "relationships":[{"type":"mirrors","target":"https://127.0.0.1:1/categories/missing/registries/missing"}]}
                """)
        }, caller);
        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(result.Metadata!.RootElement.GetProperty("federationprofiles").GetArrayLength()).IsEqualTo(4);
        await Assert.That(result.Metadata.RootElement.GetRawText().Contains("never-forward", StringComparison.Ordinal)).IsFalse();
        var events = await engine.ReadEventBatchesAsync(caller);
        await Assert.That(events.Count).IsEqualTo(1);
        await Assert.That(events[0].Events.RootElement.GetRawText().Contains("never-forward", StringComparison.Ordinal)).IsFalse();
        await Assert.That(forbidden.ModelCalls).IsEqualTo(0);
        await Assert.That(forbidden.ReferenceCalls).IsEqualTo(0);
    }

    [Test]
    public async Task CanceledCatalogWritesNeverPublish()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(CatalogModelSource(), store);
        using var before = await store.ReadSnapshotAsync();
        await Assert.That(async () => await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(Entry))
        {
            Metadata = RegistryJson.Parse(ValidHttp)
        }, Writer(), new CancellationToken(canceled: true))).Throws<OperationCanceledException>();
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    private static async Task<CatalogState> Capture(RegistryEngine engine, IRegistryPersistence store)
    {
        using var snapshot = await store.ReadSnapshotAsync();
        var metadata = new List<string>();
        foreach (var path in new[] { "/", "/categories/public", Entry, Entry + "/meta", Entry + "/versions" })
        {
            metadata.Add((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText());
        }
        var events = await engine.ReadEventBatchesAsync(Writer());
        return new(snapshot.Generation, metadata.ToArray(),
            events.Select(static batch => batch.CorrelationId + ":" + batch.Events.RootElement.GetRawText()).ToArray());
    }

    private static async Task AssertUnchanged(RegistryEngine engine, IRegistryPersistence store, CatalogState expected)
    {
        var actual = await Capture(engine, store);
        await Assert.That(actual.Generation).IsEqualTo(expected.Generation);
        await Assert.That(actual.Metadata).IsEquivalentTo(expected.Metadata, StringComparer.Ordinal);
        await Assert.That(actual.Events).IsEquivalentTo(expected.Events, StringComparer.Ordinal);
    }

    private sealed record CatalogState(long Generation, string[] Metadata, string[] Events);

    private sealed class ForbiddenReferenceAccess : IRegistryModelResolver, IRegistryDocumentReferencePolicy
    {
        internal int ModelCalls { get; private set; }
        internal int ReferenceCalls { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            ModelCalls++;
            throw new InvalidOperationException("Catalog publication must not acquire a model reference.");
        }

        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default)
        {
            ReferenceCalls++;
            throw new InvalidOperationException("An advertisement must not authorize an external Document reference.");
        }
    }
}
