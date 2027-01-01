// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Queries;

namespace XRegistry.Federation.Tests;

public class ProducerModelCatalogOriginTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ComposingCatalogsRetainsCyclicAdvertisementsAsDescriptionsOnly(bool producerOwned)
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Registry);
        var left = new ProducerModelDataSource("left", model);
        var right = new ProducerModelDataSource("right", model) { ProducerOwned = producerOwned };
        AddCategory(left, "public", "right", right.Context.Source);
        AddCategory(right, "public", "left", left.Context.Source);
        AddCategory(right, "private", "third", "https://unopened.test/registry");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [left.Registration(), right.Registration()], new(new(maxSources: 2)));

        var categories = await view.ReadAsync(RegistryPath.Parse("/categories"));
        await Assert.That(categories.Metadata.EnumerateObject().Select(p => p.Name))
            .IsEquivalentTo(["public", "private"], StringComparer.Ordinal);
        const string collection = "/categories/public/registries";
        var entries = await view.ReadAsync(RegistryPath.Parse(collection));
        await Assert.That(entries.Metadata.EnumerateObject().Select(p => p.Name))
            .IsEquivalentTo(["left", "right"], StringComparer.Ordinal);
        foreach (var (id, supplier, advertised) in new[] { ("right", left, right), ("left", right, left) })
        {
            await Assert.That(entries.Metadata.GetProperty(id).GetProperty("xregurl").GetString())
                .IsEqualTo(advertised.Context.Source);
            await Assert.That(entries.MemberOrigins[collection + "/" + id].Context).IsEqualTo(supplier.Context);
            await Assert.That(supplier.Opens).IsEqualTo(1);
            await Assert.That(supplier.Reads.All(read => read.Target == "/" ||
                read.Target.StartsWith("/categories", StringComparison.Ordinal))).IsTrue();
        }
    }

    private static void AddCategory(ProducerModelDataSource source, string category, string id, string endpoint)
    {
        var group = "/categories/" + category;
        var path = group + "/registries/" + id;
        var entities = source.Entities;
        entities[group] = source.Common(group, "categoryid", category);
        entities[group]["registriescount"] = 1;
        entities[group]["registriesurl"] = source.Context.Source + group + "/registries";
        entities[path] = source.Common(path, "registryid", id);
        entities[path]["metaurl"] = source.Context.Source + path + "/meta";
        entities[path]["versionsurl"] = source.Context.Source + path + "/versions";
        entities[path]["versionscount"] = 1;
        var meta = entities[path + "/meta"] = source.Common(path + "/meta", "registryid", id);
        meta["readonly"] = false;
        meta["defaultversionsticky"] = false;
        meta["defaultversionid"] = "v1";
        meta["defaultversionurl"] = source.Context.Source + path + "/versions/v1";
        var version = entities[path + "/versions/v1"] = source.Common(path + "/versions/v1", "registryid", id);
        version["versionid"] = "v1";
        version["isdefault"] = true;
        version["ancestorid"] = "v1";
        version["xregurl"] = endpoint;
    }

    [Test]
    public async Task CatalogOriginSurvivesProducerMetadataDocumentAndQueryResultsOutsideCoreMetadata()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{"domain":{"type":"any"}}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"domain":{"catalogorigin":"opaque","revision":"domain-revision"}}""",
        });
        var description = CatalogDescription.Parse("""
            {"versionid":"description-v2","registryid":"description-id","federationprofiles":[
              {"binding":"http","endpoint":"https://selected.test/registry"},
              {"binding":"http","endpoint":"https://never-open.test/registry","priority":2}]}
            """u8.ToArray());
        var catalog = new NativeRegistryContext("git", "https://catalog.test/repository", "catalog-commit", true);
        const string descriptionXid = "/categories/public/registries/example/versions/description-v2";
        CatalogAdvertisement? selectedAdvertisement = null;
        NativeRegistryContext? acquiredContext = null;
        var acquisitions = 0;
        var releases = 0;
        var registration = new FederationSourceRegistration("catalog-selected", FederationRepresentation.ApiView, async (budget, token) =>
        {
            var lease = await CatalogSourceSelection.OpenAsync(description, catalog, descriptionXid, new(["http"]),
                (advertisement, _, _) =>
                {
                    acquisitions++;
                    selectedAdvertisement = advertisement;
                    return ValueTask.FromResult(new FederationSourceLease(source,
                        () => { releases++; return ValueTask.CompletedTask; }, "access-profile-v1"));
                }, budget, token);
            acquiredContext = lease.Source.Context;
            return lease;
        });
        var root = new Uri("https://view.test/registry");
        await using (var view = new ProducerRegistryView(model, root, "view", [registration]))
        {
            var api = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"));
            var doc = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$doc"));
            var document = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1"));
            using var queryBudget = new RegistryQueryBudget();
            var query = await view.ReadQueryAsync(new RegistryQueryRequest(RegistryPath.Parse("/gs/g/rs"), root),
                new ProducerViewOptions(), queryBudget);

            foreach (var result in new[] { api, doc, document, query })
            {
                var origin = result.Origins.Single();
                await Assert.That(origin.Context).IsEqualTo(acquiredContext);
                await Assert.That(origin.Context.Revision).IsNull();
                await Assert.That(origin.Context.CatalogOrigin!.CatalogContext.Revision).IsEqualTo("catalog-commit");
                await Assert.That(origin.Context.CatalogOrigin.DescriptionVersionXid).IsEqualTo(descriptionXid);
                await Assert.That(ReferenceEquals(origin.Context.CatalogOrigin.Advertisement, selectedAdvertisement)).IsTrue();
                await Assert.That(origin.Context.CatalogOrigin.Advertisement.Endpoint).IsEqualTo("https://selected.test/registry");
                await Assert.That(origin.CredentialStamp).IsEqualTo("access-profile-v1");
                await Assert.That(result.Metadata.TryGetProperty("CatalogOrigin", out _)).IsFalse();
                await Assert.That(result.Metadata.TryGetProperty("catalogorigin", out _)).IsFalse();
            }
            await Assert.That(api.Metadata.GetProperty("domain").GetProperty("catalogorigin").GetString()).IsEqualTo("opaque");
            await Assert.That(doc.Metadata.GetProperty("domain").GetProperty("revision").GetString()).IsEqualTo("domain-revision");
            await Assert.That(document.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v1");
            using var stream = document.Document!.OpenRead();
            var bytes = new byte[5];
            await stream.ReadExactlyAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("00FF0D0A41");
            await Assert.That(acquisitions).IsEqualTo(1);
            await Assert.That(releases).IsEqualTo(0);
        }
        await Assert.That(releases).IsEqualTo(1);
    }
}
