// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Queries;

namespace XRegistry.Federation.Tests;

public class ProducerDocumentSelectionTests
{
    private static RegistryModel Model() => RegistryModel.Compile(RegistryJson.Parse("""
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
        """));

    [Test]
    public async Task DocumentSelectionIdentifiesTheOwnerAmongPreviouslyConsultedSources()
    {
        var model = Model();
        var first = new ProducerModelDataSource("first", model);
        first.AddGroup("g");
        first.AddResource("g", "other", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        var second = new ProducerModelDataSource("second", model);
        second.AddGroup("g");
        second.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = "{}",
            ["v2"] = "{}",
        }, "v2");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [first.Registration(), second.Registration()]);

        var earlier = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/other"));
        var selected = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
        var metadata = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v2$details"));

        await Assert.That(earlier.DocumentSelection!.Source.Name).IsEqualTo("first");
        await Assert.That(selected.Origins.Select(origin => origin.Name)).IsEquivalentTo(["first", "second"], StringComparer.Ordinal);
        await Assert.That(selected.DocumentSelection!.Source.Name).IsEqualTo("second");
        await Assert.That(selected.DocumentSelection.Source.Context).IsEqualTo(second.Context);
        await Assert.That(selected.DocumentSelection.VersionXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(selected.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(metadata.DocumentSelection).IsNull();
        await Assert.That(metadata.MemberOrigins["/gs/g/rs/item/versions/v2"].Name).IsEqualTo("second");
        await Assert.That(metadata.Metadata.GetProperty("documenturl").GetString())
            .IsEqualTo("https://view.test/registry/gs/g/rs/item/versions/v2");
        var documentView = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v2$doc"));
        await Assert.That(documentView.Metadata.TryGetProperty("documenturl", out _)).IsFalse();
        await Assert.That(documentView.Metadata.GetProperty("self").GetString()).IsEqualTo("#");
        await AssertBytes(selected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SelectedSourceVersionIsRetainedForConsumerAndProducerOwnership(bool producerOwned)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model) { ProducerOwned = producerOwned };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1"));

        await Assert.That(result.DocumentSelection!.Source.Name).IsEqualTo("selected");
        await Assert.That(result.DocumentSelection.Source.Context).IsEqualTo(source.Context);
        await Assert.That(result.DocumentSelection.VersionXid).IsEqualTo("/gs/g/rs/item/versions/v1");
        await AssertBytes(result);
    }

    [Test]
    [Arguments(false, FederationRepresentation.ApiView)]
    [Arguments(true, FederationRepresentation.ApiView)]
    [Arguments(false, FederationRepresentation.DocumentView)]
    [Arguments(true, FederationRepresentation.DocumentView)]
    public async Task ResourceDocumentMetadataUsesResourceIdentityAndSelectedVersion(
        bool producerOwned, FederationRepresentation representation)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model)
        {
            ProducerOwned = producerOwned,
            Representation = representation
        };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"name":"older"}""",
            ["v2"] = """{"name":"selected"}"""
        }, "v2");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [source.Registration()]);

        var resource = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
        var version = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v2"));

        await Assert.That(resource.SelectedXid).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(resource.Metadata.GetProperty("xid").GetString()).IsEqualTo("/gs/g/rs/item");
        await Assert.That(resource.Metadata.GetProperty("self").GetString())
            .IsEqualTo("https://view.test/registry/gs/g/rs/item$details");
        await Assert.That(resource.Metadata.GetProperty("versionid").GetString()).IsEqualTo("v2");
        await Assert.That(resource.Metadata.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(resource.Metadata.GetProperty("name").GetString()).IsEqualTo("selected");
        await Assert.That(resource.Metadata.GetProperty("metaurl").GetString())
            .IsEqualTo("https://view.test/registry/gs/g/rs/item/meta");
        await Assert.That(resource.Metadata.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://view.test/registry/gs/g/rs/item/versions");
        await Assert.That(resource.Metadata.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
        await Assert.That(version.Metadata.GetProperty("xid").GetString()).IsEqualTo("/gs/g/rs/item/versions/v2");
        await Assert.That(version.Metadata.GetProperty("self").GetString())
            .IsEqualTo("https://view.test/registry/gs/g/rs/item/versions/v2$details");
        await Assert.That(version.Metadata.TryGetProperty("metaurl", out _)).IsFalse();
        await Assert.That(version.Metadata.TryGetProperty("versionscount", out _)).IsFalse();
        await AssertBytes(resource);
        await AssertBytes(version);
    }

    [Test]
    [Arguments("https://127.1/registry/", "https://127.1/registry")]
    [Arguments("https://0x7f000001/registry/", "https://0x7f000001/registry")]
    [Arguments("https://127.0.0.1/registry/", "https://127.0.0.1/registry")]
    [Arguments("https://127.1.example/registry/", "https://127.1.example/registry")]
    [Arguments("https://127.1/", "https://127.1")]
    [Arguments("https://127.0.0.1/", "https://127.0.0.1")]
    public async Task ProducerMetadataAndQueryFactsUseTheSameAuthoredRootAuthority(string root, string expected)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        var publicRoot = new Uri(root);
        await using var view = new ProducerRegistryView(model, publicRoot, "view", [source.Registration()]);
        var path = RegistryPath.Parse("/gs/g/rs/item$details");

        var direct = await view.ReadAsync(path);
        using var budget = new RegistryQueryBudget();
        var query = await view.ReadQueryAsync(new RegistryQueryRequest(path, publicRoot)
        {
            Filters = [$"self={expected}/gs/g/rs/item$details"]
        }, new ProducerViewOptions(), budget);

        await Assert.That(direct.Metadata.GetProperty("self").GetString())
            .IsEqualTo(expected + "/gs/g/rs/item$details");
        await Assert.That(query.Metadata.GetProperty("self").GetString())
            .IsEqualTo(expected + "/gs/g/rs/item$details");
        await Assert.That(query.Metadata.GetProperty("versionsurl").GetString())
            .IsEqualTo(expected + "/gs/g/rs/item/versions");
    }

    [Test]
    [Arguments("https://127.1/registry", "https://127.0.0.1/registry")]
    [Arguments("https://127.0.0.1/registry", "https://127.1/registry")]
    public async Task ProducerQueryRejectsAReinterpretedRootBeforeOpeningSources(string viewRoot, string queryRoot)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        await using var view = new ProducerRegistryView(model, new Uri(viewRoot), "view", [source.Registration()]);
        using var budget = new RegistryQueryBudget();
        var request = new RegistryQueryRequest(RegistryPath.Parse("/gs"), new Uri(queryRoot));

        await Assert.That(async () =>
        {
            await view.ReadQueryAsync(request, new ProducerViewOptions(), budget);
        }).Throws<ArgumentException>();
        await Assert.That(source.Opens).IsEqualTo(0);
        await Assert.That(source.Reads).IsEmpty();
    }

    [Test]
    [Arguments("https://[fe80::1%253]/registry")]
    [Arguments("https://127.1/caf\u00e9")]
    public async Task ProducerRejectsUnsupportedRootIdentities(string root)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        await Assert.That(() => new ProducerRegistryView(model, new Uri(root), "view", [source.Registration()]))
            .Throws<ArgumentException>();
        await Assert.That(source.Opens).IsEqualTo(0);
    }

    [Test]
    public async Task AliasDocumentSelectionKeepsTheSourceTargetVersionSeparateFromTheViewVersion()
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("target");
        source.AddGroup("ref");
        source.AddResource("target", "real", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = """{"name":"first version"}""",
            ["v2"] = """{"name":"second version"}""",
        }, "v2");
        source.Documents.Add("/gs/target/rs/real/versions/v1", new FederationDocument([0, 255], "application/octet-stream"));
        source.Documents.Add("/gs/target/rs/real/versions/v2", new FederationDocument([1, 2], "application/octet-stream"));
        source.AddAlias("ref", "alias", "/gs/target/rs/real");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var defaultDocument = await view.ReadAsync(RegistryPath.Parse("/gs/ref/rs/alias"));
        var exactDocument = await view.ReadAsync(RegistryPath.Parse("/gs/ref/rs/alias/versions/v1"));

        await Assert.That(defaultDocument.SelectedXid).IsEqualTo("/gs/ref/rs/alias/versions/v2");
        await Assert.That(defaultDocument.DocumentSelection!.Source.Name).IsEqualTo("selected");
        await Assert.That(defaultDocument.DocumentSelection.VersionXid).IsEqualTo("/gs/target/rs/real/versions/v2");
        await Assert.That(defaultDocument.Metadata.GetProperty("xid").GetString()).IsEqualTo("/gs/ref/rs/alias");
        await Assert.That(defaultDocument.Metadata.GetProperty("self").GetString())
            .IsEqualTo("https://view.test/registry/gs/ref/rs/alias$details");
        await Assert.That(defaultDocument.Metadata.GetProperty("metaurl").GetString())
            .IsEqualTo("https://view.test/registry/gs/ref/rs/alias/meta");
        await Assert.That(defaultDocument.Metadata.GetProperty("versionsurl").GetString())
            .IsEqualTo("https://view.test/registry/gs/ref/rs/alias/versions");
        await Assert.That(defaultDocument.Metadata.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
        await Assert.That(exactDocument.SelectedXid).IsEqualTo("/gs/ref/rs/alias/versions/v1");
        await Assert.That(exactDocument.DocumentSelection!.VersionXid).IsEqualTo("/gs/target/rs/real/versions/v1");
        await Assert.That(exactDocument.Metadata.GetProperty("xid").GetString()).IsEqualTo("/gs/ref/rs/alias/versions/v1");
        await Assert.That(exactDocument.Metadata.TryGetProperty("metaurl", out _)).IsFalse();
        foreach (var (result, name, hex) in new[]
        {
            (defaultDocument, "second version", "0102"),
            (exactDocument, "first version", "00FF")
        })
        {
            await Assert.That(result.Metadata.GetProperty("name").GetString()).IsEqualTo(name);
            using var stream = result.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes.ToArray())).IsEqualTo(hex);
        }
    }

    [Test]
    [Arguments("""{"kind":"external","uri":"https://documents.test/item"}""")]
    [Arguments("""{"kind":"external","uri":"../item.json","base":"https://documents.test/base/"}""")]
    [Arguments("""{"kind":"external","binding":"opcua","expandednodeid":"nsu=urn:test;s=document"}""")]
    [Arguments("""{"uri":42,"provider":{"node":"item"}}""")]
    public async Task ExternalDescriptorRetainsItsImmediateSourceWithoutInventingDocumentBytes(string descriptor)
    {
        var source = SourceWithResource();
        var variant = new DocumentVariantSource(source, invalid: false, descriptor: descriptor);
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1"));

        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetRawText()).IsEqualTo(descriptor);
        await Assert.That(result.Metadata.TryGetProperty("rurl", out _)).IsFalse();
        await Assert.That(result.DocumentSelection!.Source.Name).IsEqualTo("selected");
        await Assert.That(result.DocumentSelection.VersionXid).IsEqualTo("/gs/g/rs/item/versions/v1");
    }

    [Test]
    [Arguments("/gs/g/rs/item$details", "/gs/g/rs/item",
        """{"kind":"external","uri":"https://provider.test/item"}""", false)]
    [Arguments("/gs/g/rs/item/versions/v1$details", "/gs/g/rs/item/versions/v1",
        """{"kind":"external","uri":"../item.json","base":"https://provider.test/base/"}""", true)]
    [Arguments("/gs/ref/rs/alias$details", "/gs/g/rs/item/versions/v2",
        """{"kind":"external","binding":"opcua","expandednodeid":"nsu=urn:test;s=document"}""", false)]
    [Arguments("/gs/ref/rs/alias/versions/v1$details", "/gs/g/rs/item/versions/v1",
        """{"uri":42,"provider":{"node":"item"}}""", false)]
    public async Task InlineRejectsUnmodeledExternalDescriptorsWithoutFallingBack(
        string path, string documentTarget, string descriptor, bool producerOwned)
    {
        var source = ExternalDescriptorSource(producerOwned);
        var variant = new DocumentVariantSource(source, invalid: false, descriptor: descriptor);
        var later = LaterDescriptorSource(source.Model);
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration(), later.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse(path), new ProducerViewOptions { Inline = ["r"] });
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(error.Message).Contains("modeled Document URL");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(documentTarget);
        await Assert.That(later.Opens).IsEqualTo(producerOwned ? 0 : 1);
        await Assert.That(later.Reads.All(r => r.Operation == FederationOperation.Collection)).IsTrue();
    }

    [Test]
    [Arguments("/gs/g/rs/item$details", "/gs/g/rs/item/versions/v2",
        """{"kind":"external","uri":"https://provider.test/item"}""", false)]
    [Arguments("/gs/g/rs/item/versions/v1$details", "/gs/g/rs/item/versions/v1",
        """{"kind":"external","uri":"../item.json","base":"https://provider.test/base/"}""", true)]
    [Arguments("/gs/ref/rs/alias$details", "/gs/g/rs/item/versions/v2",
        """{"kind":"external","binding":"opcua","expandednodeid":"nsu=urn:test;s=document"}""", false)]
    [Arguments("/gs/ref/rs/alias/versions/v1$details", "/gs/g/rs/item/versions/v1",
        """{"uri":42,"provider":{"node":"item"}}""", false)]
    public async Task QueryRejectsUnmodeledExternalDescriptorsWithoutFallingBack(
        string path, string documentTarget, string descriptor, bool producerOwned)
    {
        var source = ExternalDescriptorSource(producerOwned);
        var variant = new DocumentVariantSource(source, invalid: false, descriptor: descriptor);
        var later = LaterDescriptorSource(source.Model);
        var root = new Uri("https://view.test/registry");
        await using var view = new ProducerRegistryView(source.Model, root, "view",
            [variant.Registration(), later.Registration()]);
        using var budget = new RegistryQueryBudget();
        var request = new RegistryQueryRequest(RegistryPath.Parse(path), root) { Filters = ["r"] };

        var error = await Assert.That(async () =>
        {
            await view.ReadQueryAsync(request, new ProducerViewOptions(), budget);
        }).Throws<RegistryException>();

        await Assert.That(error!.Diagnostic.Code).IsEqualTo("query_source_incomplete");
        await Assert.That(error.Diagnostic.Message).Contains("modeled Document URL");
        await Assert.That(source.Reads.Count(read => read.Operation == FederationOperation.Document)).IsEqualTo(1);
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(documentTarget);
        await Assert.That(later.Opens).IsEqualTo(producerOwned ? 0 : 1);
        await Assert.That(later.Reads.All(r => r.Operation == FederationOperation.Collection)).IsTrue();
    }

    [Test]
    [Arguments("/gs/g/rs/item$details", "relative/v2.json",
        "/gs/g/rs/item/versions/v2", "/gs/g/rs/item/versions/v2")]
    [Arguments("/gs/g/rs/item/versions/v1$details", "https://documents.test/v1",
        "/gs/g/rs/item/versions/v1", "/gs/g/rs/item/versions/v1")]
    [Arguments("/gs/ref/rs/alias$details", "relative/v2.json",
        "/gs/ref/rs/alias/versions/v2", "/gs/g/rs/item/versions/v2")]
    [Arguments("/gs/ref/rs/alias/versions/v1$details", "https://documents.test/v1",
        "/gs/ref/rs/alias/versions/v1", "/gs/g/rs/item/versions/v1")]
    public async Task ModeledDocumentUrlRemainsDistinctFromTheSourceDescriptor(
        string path, string expectedUrl, string viewVersion, string sourceVersion)
    {
        const string descriptor = """{"kind":"external","uri":"../provider.json","base":"https://provider.test/base/"}""";
        var source = ExternalDescriptorSource();
        source.Entities["/gs/g/rs/item/versions/v1"]["rurl"] = "https://documents.test/v1";
        source.Entities["/gs/g/rs/item/versions/v2"]["rurl"] = "relative/v2.json";
        var variant = new DocumentVariantSource(source, invalid: false, descriptor: descriptor);
        var root = new Uri("https://view.test/registry");
        await using var view = new ProducerRegistryView(source.Model, root, "view", [variant.Registration()]);

        var inline = await view.ReadAsync(RegistryPath.Parse(path), new ProducerViewOptions { Inline = ["r"] });
        await Assert.That(inline.Metadata.GetProperty("rurl").GetString()).IsEqualTo(expectedUrl);
        await Assert.That(inline.Metadata.TryGetProperty("r", out _)).IsFalse();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();

        using var budget = new RegistryQueryBudget();
        var request = new RegistryQueryRequest(RegistryPath.Parse(path), root) { Filters = ["r=null"] };
        var query = await view.ReadQueryAsync(request, new ProducerViewOptions(), budget);
        await Assert.That(query.Metadata.GetProperty("rurl").GetString()).IsEqualTo(expectedUrl);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();

        var documentPath = path.Replace("$details", "", StringComparison.Ordinal);
        var document = await view.ReadAsync(RegistryPath.Parse(documentPath));
        await Assert.That(document.Document).IsNull();
        await Assert.That(document.ExternalDocument.GetRawText()).IsEqualTo(descriptor);
        await Assert.That(document.Metadata.GetProperty("rurl").GetString()).IsEqualTo(expectedUrl);
        await Assert.That(document.SelectedXid).IsEqualTo(viewVersion);
        await Assert.That(document.DocumentSelection!.Source.Name).IsEqualTo("selected");
        await Assert.That(document.DocumentSelection.VersionXid).IsEqualTo(sourceVersion);
    }

    [Test]
    [Arguments("/gs/ref/rs/alias", "/gs/ref/rs/alias/versions/v2", "/gs/g/rs/item/versions/v2")]
    [Arguments("/gs/ref/rs/alias/versions/v1", "/gs/ref/rs/alias/versions/v1", "/gs/g/rs/item/versions/v1")]
    public async Task AliasExternalDescriptorRetainsItsBaseAndExactSourceVersion(
        string path, string viewVersion, string sourceVersion)
    {
        const string descriptor = """{"kind":"external","uri":"../item.json","base":"https://provider.test/base/"}""";
        var source = ExternalDescriptorSource();
        var variant = new DocumentVariantSource(source, invalid: false, descriptor: descriptor);
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse(path));

        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetRawText()).IsEqualTo(descriptor);
        await Assert.That(result.Metadata.TryGetProperty("rurl", out _)).IsFalse();
        await Assert.That(result.SelectedXid).IsEqualTo(viewVersion);
        await Assert.That(result.DocumentSelection!.Source.Name).IsEqualTo("selected");
        await Assert.That(result.DocumentSelection.VersionXid).IsEqualTo(sourceVersion);
        await Assert.That(source.Reads.Single(read => read.Operation == FederationOperation.Document).Target)
            .IsEqualTo(sourceVersion);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DocumentSelectionPreservesExactBytesAndAuthoredBaseIncludingEmptyDocuments(bool empty)
    {
        var source = SourceWithResource();
        byte[] expected = empty ? [] : [0, 255, 13, 10, 65];
        var document = new FederationDocument(expected, "application/octet-stream",
            "https://author.test/base/", "https://author.test/source.bin");
        var variant = new DocumentVariantSource(source, invalid: false, document);
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1"));

        await Assert.That(result.DocumentSelection!.Source.Context).IsEqualTo(source.Context);
        await Assert.That(result.DocumentSelection.VersionXid).IsEqualTo("/gs/g/rs/item/versions/v1");
        await Assert.That(result.Document!.Base).IsEqualTo("https://author.test/base/");
        await Assert.That(result.Document.Origin).IsEqualTo("https://author.test/source.bin");
        await Assert.That(result.Document.ContentType).IsEqualTo("application/octet-stream");
        using var stream = result.Document.OpenRead();
        var actual = new byte[expected.Length];
        await stream.ReadExactlyAsync(actual);
        await Assert.That(Convert.ToHexString(actual)).IsEqualTo(Convert.ToHexString(expected));
        await Assert.That(stream.ReadByte()).IsEqualTo(-1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProducerInlineUsesUnmappedJsonUnlessBinaryIsSpecified(bool mappedBinary)
    {
        var model = mappedBinary ? RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{
              "singular":"r","typemap":{"application/example":"binary"}}}}}}
            """)) : Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = "application/example";
        var bytes = Encoding.UTF8.GetBytes("""{"a":1}""");
        var variant = new DocumentVariantSource(source, invalid: false,
            new FederationDocument(bytes, mappedBinary ? "application/json" : null));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);
        var path = RegistryPath.Parse("/gs/g/rs/item/versions/v1$details");

        var inline = await view.ReadAsync(path, new ProducerViewOptions { Inline = ["r"] });
        if (mappedBinary)
        {
            await Assert.That(inline.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
            await Assert.That(inline.Metadata.TryGetProperty("r", out _)).IsFalse();
        }
        else
        {
            await Assert.That(inline.Metadata.GetProperty("r").GetProperty("a").GetInt32()).IsEqualTo(1);
            await Assert.That(inline.Metadata.TryGetProperty("rbase64", out _)).IsFalse();
        }
        var binary = await view.ReadAsync(path, new ProducerViewOptions { Inline = ["r"], Binary = true });
        await Assert.That(binary.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
    }

    [Test]
    [Arguments("application/json", "null", "bnVsbA==")]
    [Arguments("application/json", " null\n", "IG51bGwK")]
    [Arguments("text/plain", "null", "bnVsbA==")]
    public async Task ProducerInlinesJsonNullAsBase64WithOrWithoutBinary(string contentType, string document, string expectedBase64)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = contentType;
        var variant = new DocumentVariantSource(source, invalid: false,
            new FederationDocument(Encoding.UTF8.GetBytes(document)));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var inline = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"),
            new ProducerViewOptions { Inline = ["r"] });
        await Assert.That(inline.Metadata.TryGetProperty("r", out _)).IsFalse();
        await Assert.That(inline.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(expectedBase64);
        var binary = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"),
            new ProducerViewOptions { Inline = ["r"], Binary = true });
        await Assert.That(binary.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(expectedBase64);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProducerRejectsOversizedBase64BeforeBuildingInlineMetadata(bool binary)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = "application/json";
        var bytes = Enumerable.Repeat((byte)'{', 800).ToArray();
        var variant = new DocumentVariantSource(source, invalid: false, new FederationDocument(bytes));
        var path = RegistryPath.Parse("/gs/g/rs/item/versions/v1$details");
        var options = new ProducerViewOptions { Inline = ["r"], Binary = binary };
        await using var bounded = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()], new FederationReadBudget(new(maxResultBytes: 1024)));

        var error = await Assert.That(async () => await bounded.ReadAsync(path, options)).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);

        await using var roomy = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()], new FederationReadBudget(new(maxResultBytes: 2048)));
        var accepted = await roomy.ReadAsync(path, options);
        await Assert.That(accepted.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
    }

    [Test]
    public async Task PaddedProducerJsonFitsItsEncodedResponseBudgetButNotAsBase64()
    {
        var source = new ProducerModelDataSource("selected", Model());
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        const string xid = "/gs/g/rs/item/versions/v1";
        const string json = """{"v":"kept"}""";
        source.Entities[xid]["contenttype"] = "application/json";
        source.Documents.Add(xid, new FederationDocument(Encoding.UTF8.GetBytes(new string(' ', 2048) + json + "\n")));
        var path = RegistryPath.Parse(xid + "$details");
        var options = new ProducerViewOptions { Inline = ["r"] };
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [source.Registration()], new FederationReadBudget(new(maxObjectBytes: 4096, maxResultBytes: 1024)));

        var accepted = await view.ReadAsync(path, options);
        await Assert.That(accepted.Metadata.GetProperty("r").GetRawText()).IsEqualTo(json);
        var error = await Assert.That(async () => await view.ReadAsync(path,
            new ProducerViewOptions { Inline = ["r"], Binary = true })).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("text/plain; charset=utf-8")]
    [Arguments("application/octet-stream")]
    [Arguments("application/json")]
    public async Task ProducerStopsReadingInlineDocumentsWhenTheirOutputCannotFitTogether(string mediaType)
    {
        var source = new ProducerModelDataSource("selected", Model());
        source.AddGroup("g");
        const string versions = "/gs/g/rs/item/versions";
        var binary = mediaType == "application/octet-stream";
        var json = mediaType == "application/json";
        var text = json ? "{\"v\":\"" + new string('x', 1090) + "\"}" : new string('+', 200);
        var bytes = binary ? Enumerable.Repeat((byte)0xfb, 400).ToArray() : Encoding.UTF8.GetBytes(text);
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = "{}",
            ["v2"] = "{}",
            ["v3"] = "{}"
        });
        foreach (var id in new[] { "v1", "v2", "v3" })
        {
            var xid = versions + "/" + id;
            source.Entities[xid]["contenttype"] = mediaType;
            source.Documents.Add(xid, new FederationDocument(bytes, mediaType));
        }
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [source.Registration()], new FederationReadBudget(new(maxResultBytes: 2048)));
        var options = new ProducerViewOptions { DocumentView = true, Inline = ["r"], Binary = binary };

        var error = await Assert.That(async () => await view.ReadAsync(RegistryPath.Parse(versions), options))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(source.Reads.Where(read => read.Operation == FederationOperation.Document)
            .Select(read => read.Target).ToArray()).IsEquivalentTo([versions + "/v1", versions + "/v2"], StringComparer.Ordinal);

        var individual = await view.ReadAsync(RegistryPath.Parse(versions + "/v3"), options);
        var content = individual.Metadata.GetProperty(binary ? "rbase64" : "r");
        await Assert.That(json ? content.GetRawText() : content.GetString())
            .IsEqualTo(binary ? Convert.ToBase64String(bytes) : text);
    }

    [Test]
    [Arguments("application/json")]
    [Arguments("application/example")]
    public async Task ProducerInlineUsesExactBase64ForInvalidUnicodeJson(string contentType)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = contentType;
        var bytes = Encoding.UTF8.GetBytes("""{"broken":"\ud800"}""");
        var variant = new DocumentVariantSource(source, invalid: false, new FederationDocument(bytes));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var inline = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"),
            new ProducerViewOptions { Inline = ["r"] });

        await Assert.That(inline.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.TryGetProperty("r", out _)).IsFalse();
    }

    [Test]
    public async Task ProducerInlineTextUsesVersionCharsetRatherThanDocumentDescriptor()
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = "text/plain; charset=iso-8859-1";
        var bytes = Encoding.Latin1.GetBytes("caf\u00e9");
        var variant = new DocumentVariantSource(source, invalid: false,
            new FederationDocument(bytes, "application/json"));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var inline = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"),
            new ProducerViewOptions { Inline = ["r"] });
        await Assert.That(inline.Metadata.GetProperty("r").GetString()).IsEqualTo("caf\u00e9");
        await Assert.That(inline.Metadata.GetProperty("contenttype").GetString()).IsEqualTo("text/plain; charset=iso-8859-1");
    }

    [Test]
    [Arguments("application/wsdl+xml", "iso-8859-1", "iso-8859-1", false)]
    [Arguments("application/wsdl+xml; charset=iso-8859-1", "iso-8859-1", "utf-8", false)]
    [Arguments("application/wsdl+xml; charset=unknown-encoding", "utf-16BE", "utf-8", true)]
    [Arguments("application/wsdl+xml", "utf-8", "1utf-8", false)]
    [Arguments("application/wsdl+xml", "utf-16", "1utf-8", false)]
    public async Task ProducerInlineXmlUsesVersionEncodingForResourceAndVersionViews(
        string contentType, string actualCharset, string declaredCharset, bool bom)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r",
            "typemap":{"application/wsdl+xml":"string"}}}}}}
            """));
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = contentType;
        var text = "<?xml version=\"1.0\" encoding=\"" + declaredCharset + "\"?><document>caf\u00e9</document>";
        var encoding = Encoding.GetEncoding(actualCharset);
        var bytes = (bom ? encoding.GetPreamble() : Array.Empty<byte>()).Concat(encoding.GetBytes(text)).ToArray();
        var variant = new DocumentVariantSource(source, invalid: false,
            new FederationDocument(bytes, "application/json"));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        foreach (var path in new[] { "/gs/g/rs/item$details", "/gs/g/rs/item/versions/v1$details" })
        {
            var inline = await view.ReadAsync(RegistryPath.Parse(path), new ProducerViewOptions { Inline = ["r"] });
            await Assert.That(inline.Metadata.GetProperty("r").GetString()).IsEqualTo(text);
            var binary = await view.ReadAsync(RegistryPath.Parse(path),
                new ProducerViewOptions { Inline = ["r"], Binary = true });
            await Assert.That(binary.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProducerInlineDoesNotInferFormatFromUnpublishedDocumentContentType(bool json)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"].Remove("contenttype");
        var bytes = json ? Encoding.UTF8.GetBytes("""{"a":1}""") : Encoding.Latin1.GetBytes("caf\u00e9");
        var variant = new DocumentVariantSource(source, invalid: false,
            new FederationDocument(bytes, json ? "application/octet-stream" : "text/plain; charset=iso-8859-1"));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var inline = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"),
            new ProducerViewOptions { Inline = ["r"] });
        if (json)
        {
            await Assert.That(inline.Metadata.GetProperty("r").GetProperty("a").GetInt32()).IsEqualTo(1);
        }
        else
        {
            await Assert.That(inline.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
        }
        await Assert.That(inline.Metadata.TryGetProperty("contenttype", out _)).IsFalse();
    }

    [Test]
    public async Task ProducerInlineTextWithUnknownCharsetUsesExactBase64()
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["contenttype"] = "text/plain; charset=unknown-encoding";
        byte[] bytes = [65, 66, 67];
        var variant = new DocumentVariantSource(source, invalid: false, new FederationDocument(bytes));
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        var inline = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1$details"),
            new ProducerViewOptions { Inline = ["r"] });
        await Assert.That(inline.Metadata.GetProperty("rbase64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
        await Assert.That(inline.Metadata.TryGetProperty("r", out _)).IsFalse();
    }

    [Test]
    public async Task DocumentSelectionAndBytesRemainDetachedAfterSourceDisposal()
    {
        var source = SourceWithResource();
        ProducerRegistryResult result;
        await using (var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"),
            "view", [source.Registration()]))
        {
            result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1"));
        }

        await Assert.That(source.Closes).IsEqualTo(1);
        await Assert.That(result.DocumentSelection!.Source.Context).IsEqualTo(source.Context);
        await Assert.That(result.DocumentSelection.VersionXid).IsEqualTo("/gs/g/rs/item/versions/v1");
        await AssertBytes(result);
    }

    [Test]
    public async Task DocumentOperationReturningMetadataFailsWithoutSelectingAnotherSource()
    {
        var source = SourceWithResource();
        var variant = new DocumentVariantSource(source, invalid: true);
        var later = new ProducerModelDataSource("later", source.Model);
        later.AddGroup("g");
        later.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration(), later.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions/v1"));
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(later.Reads.Select(r => r.Target)).IsEquivalentTo(["/gs", "/gs/g/rs"], StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false, "v1")]
    [Arguments(false, "V2")]
    [Arguments(true, "v1")]
    [Arguments(true, "V2")]
    public async Task ResourceDocumentMustMatchTheCapturedDefaultVersionWithoutFallback(bool producerOwned, string returnedVersion)
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model) { ProducerOwned = producerOwned };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = "{}",
            ["v2"] = "{}",
        }, "v2");
        var variant = new ChangedDefaultSelectionSource(source, returnedVersion);
        var later = new ProducerModelDataSource("later", model);
        later.AddGroup("g");
        later.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view",
            [variant.Registration(), later.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(later.Opens).IsEqualTo(producerOwned ? 0 : 1);
        await Assert.That(later.Reads.All(r => r.Operation == FederationOperation.Collection)).IsTrue();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Entity &&
            read.Target == "/gs/g/rs/item/versions/" + returnedVersion)).IsFalse();
    }

    [Test]
    public async Task ResourceDocumentRejectsAConflictingProducerProjectionWithoutFallback()
    {
        var source = new ProducerModelDataSource("selected", Model()) { ProducerOwned = true };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = "{}",
            ["v2"] = "{}"
        }, "v2");
        var variant = new ChangedResourceProjectionSource(source);
        var later = new ProducerModelDataSource("later", source.Model);
        later.AddGroup("g");
        later.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration(), later.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(later.Opens).IsEqualTo(0);
    }

    [Test]
    [Arguments("null", false)]
    [Arguments("request", false)]
    [Arguments("null", true)]
    [Arguments("request", true)]
    public async Task ProducerRejectsReservedVersionIdsInSelectedSourceMetadata(string id, bool documentView)
    {
        var source = new ProducerModelDataSource("selected", Model());
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "{}" }, defaultId: id);
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [source.Registration()]);

        var error = await Assert.That(async () => await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item/versions"),
            new ProducerViewOptions { DocumentView = documentView })).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    [Test]
    public async Task ResourceDocumentRejectsASelectedVersionThatIsNotDefault()
    {
        var source = new ProducerModelDataSource("selected", Model()) { ProducerOwned = true };
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        source.Entities["/gs/g/rs/item/versions/v1"]["isdefault"] = false;
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [source.Registration()]);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
    }

    [Test]
    public async Task ResourceDocumentProjectionHonorsTheCumulativeWorkBudget()
    {
        var source = SourceWithResource();
        var budget = new FederationReadBudget(new(maxWork: 1_000_000));
        var variant = new CallbackDocumentSource(source,
            () => budget.ChargeWork(budget.Limits.MaxWork - budget.Work));
        var later = new ProducerModelDataSource("later", source.Model);
        later.AddGroup("g");
        later.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration(), later.Registration()], budget);

        var error = await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"));
        }).Throws<FederationException>();

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(budget.Work).IsEqualTo(budget.Limits.MaxWork);
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsTrue();
        await Assert.That(later.Reads.Select(r => r.Target)).IsEquivalentTo(["/gs", "/gs/g/rs"], StringComparer.Ordinal);
    }

    [Test]
    public async Task ResourceDocumentProjectionStopsWhenCancellationFollowsDocumentSelection()
    {
        var source = SourceWithResource();
        using var cancellation = new CancellationTokenSource();
        var variant = new CallbackDocumentSource(source, cancellation.Cancel);
        await using var view = new ProducerRegistryView(source.Model, new("https://view.test/registry"), "view",
            [variant.Registration()]);

        await Assert.That(async () =>
        {
            await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/item"), cancellation.Token);
        }).Throws<OperationCanceledException>();

        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsTrue();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Collection &&
            read.Target == "/gs/g/rs/item/versions")).IsFalse();
    }

    [Test]
    public async Task DanglingAliasPlaceholderDoesNotNameAnAcquiredDocumentVersion()
    {
        var model = Model();
        var source = new ProducerModelDataSource("selected", model);
        source.AddGroup("g");
        source.AddAlias("g", "alias", "/gs/g/rs/missing");
        await using var view = new ProducerRegistryView(model, new("https://view.test/registry"), "view", [source.Registration()]);

        var result = await view.ReadAsync(RegistryPath.Parse("/gs/g/rs/alias"));

        await Assert.That(result.DocumentSelection).IsNull();
        await Assert.That(source.Reads.Any(read => read.Operation == FederationOperation.Document)).IsFalse();
    }

    private static ProducerModelDataSource SourceWithResource()
    {
        var source = new ProducerModelDataSource("selected", Model());
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        return source;
    }

    private static ProducerModelDataSource ExternalDescriptorSource(bool producerOwned = false)
    {
        var source = new ProducerModelDataSource("selected", Model()) { ProducerOwned = producerOwned };
        source.AddGroup("g");
        source.AddGroup("ref");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["v1"] = "{}",
            ["v2"] = "{}"
        }, "v2");
        source.AddAlias("ref", "alias", "/gs/g/rs/item");
        return source;
    }

    private static ProducerModelDataSource LaterDescriptorSource(RegistryModel model)
    {
        var source = new ProducerModelDataSource("later", model);
        source.AddGroup("g");
        source.AddResource("g", "item", new Dictionary<string, string>(StringComparer.Ordinal) { ["v1"] = "{}" });
        return source;
    }

    private static async Task AssertBytes(ProducerRegistryResult result)
    {
        using var stream = result.Document!.OpenRead();
        var bytes = new byte[5];
        await stream.ReadExactlyAsync(bytes);
        await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("00FF0D0A41");
        await Assert.That(stream.ReadByte()).IsEqualTo(-1);
    }

    private sealed class DocumentVariantSource(ProducerModelDataSource source, bool invalid,
        FederationDocument? document = null, string? descriptor = null) : IFederationReadSource
    {
        public NativeRegistryContext Context => source.Context;
        public RegistryModel Model => source.Model;
        public JsonElement Capabilities => source.Capabilities;

        internal FederationSourceRegistration Registration() => new("selected", FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask)));

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            var result = await source.ReadAsync(request, cancellationToken);
            if (request.Operation != FederationOperation.Document) { return result; }
            if (document is not null) { return FederationReadResult.FromDocument(result.SelectedXid, Context, document); }
            return invalid
                ? FederationReadResult.FromMetadata(result.SelectedXid, Context, RegistryJson.Parse("{}").RootElement)
                : FederationReadResult.FromExternalDocument(result.SelectedXid, Context,
                    RegistryJson.Parse(descriptor ?? """{"kind":"external","uri":"https://documents.test/item"}""").RootElement);
        }
    }

    private sealed class ChangedResourceProjectionSource(ProducerModelDataSource source) : IFederationReadSource
    {
        public NativeRegistryContext Context => source.Context;
        public RegistryModel Model => source.Model;
        public JsonElement Capabilities => source.Capabilities;

        internal FederationSourceRegistration Registration() => new("selected", FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask)));

        public async ValueTask<FederationReadResult> ReadAsync(
            FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            var result = await source.ReadAsync(request, cancellationToken);
            if (request.Operation != FederationOperation.Entity || request.Target != "/gs/g/rs/item")
            {
                return result;
            }

            var envelope = JsonNode.Parse(result.Metadata.GetRawText())!.AsObject();
            envelope["entity"]!["versionid"] = "v1";
            return FederationReadResult.FromMetadata(result.SelectedXid, Context,
                RegistryJson.Parse(envelope.ToJsonString()).RootElement);
        }
    }

    private sealed class CallbackDocumentSource(ProducerModelDataSource source, Action onDocument) : IFederationReadSource
    {
        public NativeRegistryContext Context => source.Context;
        public RegistryModel Model => source.Model;
        public JsonElement Capabilities => source.Capabilities;

        internal FederationSourceRegistration Registration() => new("selected", FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask)));

        public async ValueTask<FederationReadResult> ReadAsync(
            FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            var result = await source.ReadAsync(request, cancellationToken);
            if (request.Operation == FederationOperation.Document) { onDocument(); }
            return result;
        }
    }

    private sealed class ChangedDefaultSelectionSource(ProducerModelDataSource source, string returnedVersion) : IFederationReadSource
    {
        public NativeRegistryContext Context => source.Context;
        public RegistryModel Model => source.Model;
        public JsonElement Capabilities => source.Capabilities;

        internal FederationSourceRegistration Registration() => new("selected", FederationRepresentation.ApiView,
            (_, _) => ValueTask.FromResult(new FederationSourceLease(this, static () => ValueTask.CompletedTask)));

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Operation != FederationOperation.Document || request.Target != "/gs/g/rs/item")
            {
                return await source.ReadAsync(request, cancellationToken);
            }
            var actual = await source.ReadAsync(new(FederationOperation.Document, "/gs/g/rs/item/versions/v1",
                representation: request.Representation), cancellationToken);
            return FederationReadResult.FromDocument("/gs/g/rs/item/versions/" + returnedVersion, Context, actual.Document!);
        }
    }
}
