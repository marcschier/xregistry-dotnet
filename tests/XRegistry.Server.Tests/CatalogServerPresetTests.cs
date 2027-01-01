// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class CatalogServerPresetTests
{
    [Test]
    public async Task CatalogAllowsAnEmptyCategoryAlongsideUnrelatedGroups()
    {
        var engine = CreatePreset(true, new InMemoryRegistryPersistence());
        await Send(engine, RegistryAction.Replace, "/categories/mqtt", "{}");
        await Send(engine, RegistryAction.Replace, "/schemagroups/other", "{}");
        var empty = (await Send(engine, RegistryAction.Read, "/categories/mqtt")).Metadata!.RootElement;
        await Assert.That(empty.GetProperty("categoryid").GetString()).IsEqualTo("mqtt");
        await Assert.That(empty.GetProperty("registriescount").GetInt32()).IsZero();
        var entries = (await Send(engine, RegistryAction.Read, "/categories/mqtt/registries")).Metadata!.RootElement;
        await Assert.That(entries.EnumerateObject()).IsEmpty();
        var entry = await Send(engine, RegistryAction.Replace, "/categories/mqtt/registries/http",
            """{"xregurl":"https://example.test/registry"}""");
        await Assert.That(entry.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("https://example.test/registry");
        await Assert.That(entry.Metadata.RootElement.TryGetProperty("federationprofiles", out _)).IsFalse();
        await Assert.That(entry.Metadata.RootElement.GetProperty("registryid").GetString()).IsEqualTo("http");
        await Assert.That(entry.Metadata.RootElement.GetProperty("xid").GetString()).IsEqualTo("/categories/mqtt/registries/http");
        await Send(engine, RegistryAction.Delete, "/categories/mqtt/registries/http/versions/1");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/categories/mqtt/registries/http"), "not_found");
        var retained = (await Send(engine, RegistryAction.Read, "/categories/mqtt")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("registriescount").GetInt32()).IsZero();
    }

    private const string Entry = "/categories/public/registries/entry";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BuiltInServerPresetsRejectInvalidCatalogPublication(bool all)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreatePreset(all, store);
        using var before = await store.ReadSnapshotAsync();

        var exception = await Assert.That(async () => await Send(engine, RegistryAction.Replace, Entry,
            """{"xregurl":"relative/root"}""")).Throws<RegistryException>();

        await Assert.That(exception!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(exception.Diagnostic.Path).IsEqualTo(Entry + "/versions/1");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement
            .GetProperty("categoriescount").GetInt32()).IsEqualTo(0);

        var accepted = await Send(engine, RegistryAction.Replace, Entry, "{}");
        await Assert.That(accepted.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(accepted.Metadata.RootElement.TryGetProperty("xregurl", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ServerPresetsRejectInvalidBindingDeclarationsWithoutRequiringResolution(bool all)
    {
        var engine = CreatePreset(all, new InMemoryRegistryPersistence());
        await ExpectCode(() => Send(engine, RegistryAction.Replace, Entry,
            """{"federationprofiles":[{"binding":"git","endpoint":"https://git.example/repo","parameters":{"revision":"HEAD"}}]}"""),
            "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var accepted = await Send(engine, RegistryAction.Replace, Entry, """
            {"federationprofiles":[{"binding":"git","endpoint":"https://git.example/repo",
              "parameters":{"revision":"refs/heads/main","path":""}},
              {"binding":"future","endpoint":"urn:example:opaque","parameters":{"revision":false}}]}
            """);
        var profiles = accepted.Metadata!.RootElement.GetProperty("federationprofiles");
        await Assert.That(profiles.GetArrayLength()).IsEqualTo(2);
        await Assert.That(profiles[0].GetProperty("parameters").GetProperty("revision").GetString()).IsEqualTo("refs/heads/main");
        await Assert.That(profiles[0].GetProperty("parameters").GetProperty("path").GetString()).IsEqualTo("");
        await Assert.That(profiles[1].GetProperty("parameters").GetProperty("revision").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CatalogIdsKeepCoreCaseSensitiveLookupAndScopedSiblingUniqueness(bool all)
    {
        var engine = CreatePreset(all, new InMemoryRegistryPersistence());
        await Send(engine, RegistryAction.Replace, "/categories/Category/registries/Entry", "{}");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/categories/Category/registries/entry"), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/categories/Category/registries/entry", "{}"),
            "mismatched_id");

        var inAnotherCategory = await Send(engine, RegistryAction.Replace, "/categories/Other/registries/Entry", "{}");
        await Assert.That(inAnotherCategory.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That((await Send(engine, RegistryAction.Read, "/categories/Other/registries/Entry"))
            .Metadata!.RootElement.GetProperty("xid").GetString()).IsEqualTo("/categories/Other/registries/Entry");

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/categories/category/registries/Another", "{}"),
            "mismatched_id");
        await Assert.That((await Send(engine, RegistryAction.Read, "/categories")).Metadata!.RootElement
            .EnumerateObject().Select(static category => category.Name).ToArray())
            .IsEquivalentTo(["Category", "Other"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ServerPresetCompatibilityPersistsAcrossFrozenModelRestart(bool all)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreatePreset(all, store);
        await Send(engine, RegistryAction.Replace, Entry, """{"weburl":"about/catalog"}""");
        var source = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement;
        await Assert.That(source.GetProperty("groups").GetProperty("categories").GetProperty("resources")
            .GetProperty("registries").GetProperty("modelcompatiblewith").GetString())
            .IsEqualTo("https://xregistry.io/xreg/domains/registry/specs/model.json");
        var before = (await Send(engine, RegistryAction.Read, Entry)).Metadata!.RootElement.GetRawText();
        using var snapshot = await store.ReadSnapshotAsync();

        var restarted = CreateEngine(BuiltInRegistryModels.Compile(RegistryModelKind.Registry), store);
        await ExpectCode(() => Send(restarted, RegistryAction.Patch, Entry, """{"xregurl":"relative/root"}"""), "invalid_attribute");
        await Assert.That((await Send(restarted, RegistryAction.Read, Entry)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
        await Assert.That((await restarted.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OrdinaryCompilationDoesNotAcquireServerPresetRules(bool all)
    {
        var model = all ? BuiltInRegistryModels.CompileAll() : BuiltInRegistryModels.Compile(RegistryModelKind.Registry);
        var engine = CreateEngine(model, new InMemoryRegistryPersistence());
        var created = await Send(engine, RegistryAction.Replace, Entry, """{"xregurl":"relative/root","registrytypes":["schema"]}""");
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(created.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("relative/root");
        await Assert.That(model.Groups["categories"].Resources["registries"].Annotations.ModelCompatibleWith).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CustomModelSourcesRequireAnExplicitCompatibilityClaim(bool compatible)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Registry);
        var source = JsonNode.Parse(packaged.RootElement.GetRawText())!.AsObject();
        if (compatible)
        {
            source["groups"]!["categories"]!["resources"]!["registries"]!["modelcompatiblewith"] =
                "https://xregistry.io/xreg/domains/registry/specs/model.json";
        }
        var model = RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()),
            new() { SourceUri = new Uri("file:///D:/models/custom.json") });
        var engine = CreateEngine(model, new InMemoryRegistryPersistence());
        if (compatible)
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, Entry, """{"xregurl":"relative/root"}"""), "invalid_attribute");
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        }
        else
        {
            var accepted = await Send(engine, RegistryAction.Replace, Entry, """{"xregurl":"relative/root"}""");
            await Assert.That(accepted.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("relative/root");
            await Assert.That(model.Source.RootElement.GetProperty("groups").GetProperty("categories")
                .GetProperty("resources").GetProperty("registries").TryGetProperty("modelcompatiblewith", out _)).IsFalse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExistingCustomStoreIsNotSilentlyOptedInByAServerPreset(bool all)
    {
        var store = new InMemoryRegistryPersistence();
        var original = CreateEngine(BuiltInRegistryModels.Compile(RegistryModelKind.Registry), store);
        await Send(original, RegistryAction.Replace, Entry, """{"xregurl":"relative/original"}""");
        var restarted = CreatePreset(all, store);
        var accepted = await Send(restarted, RegistryAction.Patch, Entry, """{"xregurl":"relative/updated"}""");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("xregurl").GetString()).IsEqualTo("relative/updated");
        var retainedSource = (await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement;
        await Assert.That(retainedSource.GetProperty("groups").GetProperty("categories").GetProperty("resources")
            .GetProperty("registries").TryGetProperty("modelcompatiblewith", out _)).IsFalse();
    }

    [Test]
    public async Task CatalogDocumentViewRebasesNavigationWithoutRewritingRelationshipsOrExpandingAliases()
    {
        var engine = CreatePreset(false, new InMemoryRegistryPersistence());
        const string target = "/categories/public/registries/target~one";
        const string alias = "/categories/public/registries/alias";
        await Send(engine, RegistryAction.Replace, target, """
            {"xregurl":"https://target.example/registry",
             "relationships":[{"type":"mirrors","target":"/categories/public/registries/alias"}]}
            """);
        await Send(engine, RegistryAction.Replace, alias, """
            {"meta":{"xref":"/categories/public/registries/target~one"}}
            """);

        var partial = (await Send(engine, RegistryAction.Read, target, null,
            new KeyValuePair<string, string?>("doc", null), new("inline", "meta"))).Metadata!.RootElement;
        await Assert.That(partial.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(partial.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(partial.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://registry.example/catalog" + target + "/versions/1");

        var export = (await Send(engine, RegistryAction.Read, "/export")).Metadata!.RootElement;
        var entries = export.GetProperty("categories").GetProperty("public").GetProperty("registries");
        var ordinary = entries.GetProperty("target~one");
        var aliasView = entries.GetProperty("alias");
        const string pointer = "#/categories/public/registries/target~0one";
        await Assert.That(ordinary.GetProperty("self").GetString()).IsEqualTo(pointer);
        await Assert.That(ordinary.GetProperty("xid").GetString()).IsEqualTo(target);
        await Assert.That(ordinary.TryGetProperty("xregurl", out _)).IsFalse();
        await Assert.That(ordinary.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo(pointer + "/versions/1");
        var current = ordinary.GetProperty("versions").GetProperty("1");
        await Assert.That(current.GetProperty("self").GetString()).IsEqualTo(pointer + "/versions/1");
        await Assert.That(current.GetProperty("relationships")[0].GetProperty("target").GetString()).IsEqualTo(alias);
        await Assert.That(aliasView.GetProperty("xid").GetString()).IsEqualTo(alias);
        await Assert.That(aliasView.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(target);
        await Assert.That(aliasView.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(aliasView.TryGetProperty("xregurl", out _)).IsFalse();
        foreach (var suffix in new[] { "/versions", "/versions/1" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Read, alias + suffix, null,
                new KeyValuePair<string, string?>("doc", null)), "cannot_doc_xref");
        }
    }

    private static RegistryEngine CreatePreset(bool all, IRegistryPersistence persistence) =>
        CreateEngine(all ? BuiltInRegistryModels.CompileAllForServer() :
            BuiltInRegistryModels.CompileForServer(RegistryModelKind.Registry), persistence);

    private static RegistryEngine CreateEngine(RegistryModel model, IRegistryPersistence persistence) =>
        new(new()
        {
            RegistryId = "catalog-server-preset",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = model
        }, persistence, new PermitPolicy());
}
