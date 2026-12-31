// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingDocumentViewTests
{
    private const string Item = "/documents/main/assets/item";

    [Test]
    public async Task RootViewUsesOnlyRealResponseLocalNavigationAndKeepsCaptureContextOutsideEntities()
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Entity, "/"));
        var root = result.Metadata.GetProperty("entity");
        var group = root.GetProperty("documents").GetProperty("main");
        var resource = group.GetProperty("assets").GetProperty("item");
        var meta = resource.GetProperty("meta");
        var version = resource.GetProperty("versions").GetProperty("v1");

        await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(root.GetProperty("documentsurl").GetString()).IsEqualTo("#/entity/documents");
        await Assert.That(root.GetProperty("documentscount").GetInt32()).IsEqualTo(1);
        await Assert.That(group.GetProperty("self").GetString()).IsEqualTo("#/entity/documents/main");
        await Assert.That(resource.GetProperty("metaurl").GetString()).IsEqualTo("#/entity/documents/main/assets/item/meta");
        await Assert.That(resource.GetProperty("versionsurl").GetString()).IsEqualTo("#/entity/documents/main/assets/item/versions");
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(2);
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo("#/entity/documents/main/assets/item/meta");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo("#/entity/documents/main/assets/item/versions/v1");
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("#/entity/documents/main/assets/item/versions/v1");
        await Assert.That(version.GetProperty("purpose").GetString()).IsEqualTo("primary");
        await Assert.That(resource.TryGetProperty("purpose", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("versionid", out _)).IsFalse();
        await Assert.That(root.TryGetProperty("snapshot", out _)).IsFalse();
        await Assert.That(root.TryGetProperty("source", out _)).IsFalse();
        await Assert.That(result.Metadata.GetProperty("snapshot").GetProperty("scope").GetString()).IsEqualTo("/");
        await Assert.That(result.Metadata.GetProperty("source").GetProperty("uri").GetString())
            .IsEqualTo("https://example.com/registry");
        await Assert.That(result.Metadata.GetProperty("source").GetProperty("revision").GetString()).IsEqualTo("fixture-1");
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("absent")]
    [Arguments("without-revision")]
    [Arguments("with-revision")]
    public async Task CapturedSourceProvenanceNeverReplacesTheSelectedRevision(string sourceState)
    {
        const string revision = "0123456789abcdef0123456789abcdef01234567";
        const string origin = "https://source.example/registry?tag=v1#component";
        var tree = MemoryTreeReader.Load();
        tree.Context = new("git", "https://git.example/repo", revision, true);
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        if (sourceState == "absent")
        {
            root.AsObject().Remove("source");
        }
        else
        {
            var source = new JsonObject { ["uri"] = origin };
            if (sourceState == "with-revision") { source["revision"] = "upstream-42"; }
            root["source"] = source;
        }
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Entity, "/"));
        await Assert.That(result.Context.Revision).IsEqualTo(revision);
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("xid").GetString()).IsEqualTo("/");
        await Assert.That(result.Metadata.GetProperty("entity").TryGetProperty("source", out _)).IsFalse();
        var hasSource = result.Metadata.TryGetProperty("source", out var captured);
        await Assert.That(hasSource).IsEqualTo(sourceState != "absent");
        if (hasSource)
        {
            await Assert.That(captured.GetProperty("uri").GetString()).IsEqualTo(origin);
            await Assert.That(captured.TryGetProperty("revision", out _)).IsEqualTo(sourceState == "with-revision");
            if (sourceState == "with-revision")
            {
                await Assert.That(captured.GetProperty("revision").GetString()).IsEqualTo("upstream-42");
            }
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("""{}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"uri":"relative/registry"}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"uri":"https://user@source.example/registry"}""", FederationErrorCode.PolicyDenied)]
    [Arguments("""{"uri":"https://source.example/registry","revision":""}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"uri":"https://source.example/registry","revision":1}""", FederationErrorCode.InvalidPackage)]
    [Arguments("""{"uri":"https://source.example/registry","extra":true}""", FederationErrorCode.InvalidPackage)]
    public async Task CapturedSourceRequiresCredentialFreeAbsoluteUriAndValidRevision(
        string source, FederationErrorCode code)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        root["source"] = JsonNode.Parse(source);
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), code);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    public async Task CapturedSourceUriIsNotAnImplicitBaseForAnExternalDocument()
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/")
            {
                record["snapshot"]!["completeness"] = "linked";
                record["source"] = new JsonObject { ["uri"] = "https://source.example/base/" };
            }
            if (xid == Item + "/versions/v1")
            {
                record["entity"]!["asseturl"] = "relative.json";
                record["document"] = new JsonObject { ["kind"] = "external", ["uri"] = "relative.json" };
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v1")).AsTask(),
            FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("/contracts/api.json", true)]
    [Arguments("//documents.example/contracts/api.json", true)]
    [Arguments("//[::1]/contracts/api.json", true)]
    [Arguments("?revision=1", true)]
    [Arguments("https://documents.example/api.json", false)]
    [Arguments("https://[v1.a:~]/api.json", false)]
    [Arguments("https://documents.example:65536/api.json", false)]
    public async Task ExternalDocumentReferencesRetainTheirAuthoredSyntaxAndRequireAnExplicitRelativeBase(
        string reference, bool relative)
    {
        const string documentBase = "https://documents.example/contracts/entry.json";
        foreach (var includeBase in new[] { false, true })
        {
            var tree = Changed(record =>
            {
                var xid = record["entity"]?["xid"]?.GetValue<string>();
                if (xid == "/") { record["snapshot"]!["completeness"] = "linked"; }
                if (xid != Item + "/versions/v1") { return; }
                record["entity"]!["asseturl"] = reference;
                var descriptor = new JsonObject { ["kind"] = "external", ["uri"] = reference };
                if (includeBase) { descriptor["base"] = documentBase; }
                record["document"] = descriptor;
            });
            await using var mapping = await DirectoryMapping.OpenAsync(tree);
            if (relative && !includeBase)
            {
                await Check.Error(() => mapping.ReadAsync(
                    new(FederationOperation.Document, Item + "/versions/v1")).AsTask(),
                    FederationErrorCode.InvalidPackage);
            }
            else
            {
                var document = await mapping.ReadAsync(
                    new(FederationOperation.Document, Item + "/versions/v1"));
                await Assert.That(document.Document).IsNull();
                await Assert.That(document.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo(reference);
                var hasBase = document.ExternalDocument.TryGetProperty("base", out var retainedBase);
                await Assert.That(hasBase).IsEqualTo(includeBase);
                if (hasBase) { await Assert.That(retainedBase.GetString()).IsEqualTo(documentBase); }
            }
            await NoDocuments(tree);
        }
    }

    [Test]
    [Arguments("//documents.example:port/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//[v1.]/api.json", FederationErrorCode.InvalidPackage)]
    [Arguments("//user@documents.example/api.json", FederationErrorCode.PolicyDenied)]
    public async Task InvalidExternalDocumentAuthoritiesAreRejectedWithoutReadingDocumentBytes(
        string reference, FederationErrorCode expected)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/") { record["snapshot"]!["completeness"] = "linked"; }
            if (xid != Item + "/versions/v1") { return; }
            record["entity"]!["asseturl"] = reference;
            record["document"] = new JsonObject
            {
                ["kind"] = "external",
                ["uri"] = reference,
                ["base"] = "https://documents.example/"
            };
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(
            new(FederationOperation.Document, Item + "/versions/v1")).AsTask(), expected);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("https://[v1.a:~]/documents/")]
    [Arguments("https://documents.example:65536/")]
    public async Task ExternalDocumentRetainsAbsoluteBaseWithoutRepresentingOrFollowingIt(string documentBase)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/") { record["snapshot"]!["completeness"] = "linked"; }
            if (xid != Item + "/versions/v1") { return; }
            record["entity"]!["asseturl"] = "api.json";
            record["document"] = new JsonObject
            {
                ["kind"] = "external",
                ["uri"] = "api.json",
                ["base"] = documentBase
            };
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v1"));

        await Assert.That(result.Document).IsNull();
        await Assert.That(result.ExternalDocument.GetProperty("uri").GetString()).IsEqualTo("api.json");
        await Assert.That(result.ExternalDocument.GetProperty("base").GetString()).IsEqualTo(documentBase);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("missing")]
    [Arguments("null")]
    [Arguments("array")]
    [Arguments("unknown-kind")]
    [Arguments("none-for-document")]
    [Arguments("local-with-url")]
    [Arguments("external-uri-mismatch")]
    public async Task VersionMetadataRejectsInvalidDocumentDescriptorsBeforeReadingBytes(string change)
    {
        var tree = Changed(record =>
        {
            var xid = record["entity"]?["xid"]?.GetValue<string>();
            if (xid == "/" && change == "external-uri-mismatch")
            {
                record["snapshot"]!["completeness"] = "linked";
            }
            if (xid != Item + "/versions/v1") { return; }
            switch (change)
            {
                case "missing": record.Remove("document"); break;
                case "null": record["document"] = null; break;
                case "array": record["document"] = new JsonArray(); break;
                case "unknown-kind": record["document"] = new JsonObject { ["kind"] = "other" }; break;
                case "none-for-document": record["document"] = new JsonObject { ["kind"] = "none" }; break;
                case "local-with-url": record["entity"]!["asseturl"] = "https://source.example/document"; break;
                case "external-uri-mismatch":
                    record["entity"]!["asseturl"] = "https://source.example/one";
                    record["document"] = new JsonObject { ["kind"] = "external", ["uri"] = "https://source.example/two" };
                    break;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Item + "/versions/v1")).AsTask(),
            FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LocalDocumentRetainsExplicitBaseAndOriginWithoutAnExternalVersionUrl(bool publish)
    {
        const string documentBase = "https://documents.example/base/?version=1#section";
        const string origin = "https://origin.example/document?version=1";
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != Item + "/versions/v1") { return; }
            record["document"]!["base"] = documentBase;
            record["document"]!["origin"] = origin;
        });
        var prepared = publish ? await DirectoryMapping.PreparePublicationAsync(tree) : null;
        if (publish) { tree.Files.Clear(); }
        await using var mapping = await DirectoryMapping.OpenAsync(prepared is null ? tree : prepared);
        var metadata = await mapping.ReadAsync(new(FederationOperation.Entity, Item + "/versions/v1"));
        var result = await mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v1"));

        await Assert.That(metadata.Metadata.GetProperty("entity").TryGetProperty("asseturl", out _)).IsFalse();
        await Assert.That(result.Document!.Base).IsEqualTo(documentBase);
        await Assert.That(result.Document.Origin).IsEqualTo(origin);
        await Assert.That(result.Document.ContentType).IsEqualTo("application/json");
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document)).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
        await Assert.That(tree.Reads.Count(path => path.StartsWith("documents/", StringComparison.Ordinal)))
            .IsEqualTo(prepared?.Validation.Documents ?? 1);
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    [Arguments("base", "https://[v1.a:~]/documents/api.json")]
    [Arguments("origin", "https://[v1.a:~]/documents/api.json")]
    [Arguments("base", "https://documents.example:65536/api.json")]
    [Arguments("origin", "https://documents.example:65536/api.json")]
    [Arguments("base", "http://[fe80::1%251]/documents/api.json")]
    [Arguments("origin", "http://[fe80::1%251]/documents/api.json")]
    public async Task LocalDocumentLocationsRetainAbsoluteUriSyntaxAndScopedBases(
        string field, string uri)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Item + "/versions/v1")
            {
                record["document"]![field] = uri;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Document, Item + "/versions/v1"));

        await Assert.That(field == "base" ? result.Document!.Base : result.Document!.Origin).IsEqualTo(uri);
        await Assert.That(await DirectoryMappingTests.ReadHex(result.Document!))
            .IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
        await Assert.That(tree.Reads.Count(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    [Arguments("base", "relative/path", FederationErrorCode.InvalidPackage)]
    [Arguments("origin", "relative/path", FederationErrorCode.InvalidPackage)]
    [Arguments("base", "https://user@documents.example/path", FederationErrorCode.PolicyDenied)]
    [Arguments("origin", "https://user@documents.example/path", FederationErrorCode.PolicyDenied)]
    [Arguments("base", "", FederationErrorCode.InvalidPackage)]
    [Arguments("origin", "", FederationErrorCode.InvalidPackage)]
    public async Task LocalDocumentBaseAndOriginRequireAbsoluteCredentialFreeUris(
        string field, string uri, FederationErrorCode expected)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == Item + "/versions/v1")
            {
                record["document"]![field] = uri;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Entity, Item + "/versions/v1")).AsTask(), expected);
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("exact", null)]
    [Arguments("missing", FederationErrorCode.InvalidPackage)]
    [Arguments("nonempty", FederationErrorCode.IntegrityError)]
    [Arguments("wrong-size", FederationErrorCode.IntegrityError)]
    [Arguments("wrong-hash", FederationErrorCode.IntegrityError)]
    public async Task EmptyLocalDocumentRequiresTheActualFileAndItsExactSizeAndHash(
        string change, FederationErrorCode? expected)
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() != Item + "/versions/v2") { return; }
            if (change == "wrong-size") { record["document"]!["size"] = 1; }
            if (change == "wrong-hash") { record["document"]!["sha256"] = new string('0', 64); }
        });
        if (change == "missing") { tree.Files.Remove("documents/n2.bin"); }
        if (change == "nonempty") { tree.Files["documents/n2.bin"] = [0]; }
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var request = new FederationReadRequest(FederationOperation.Document, Item + "/versions/v2");

        if (expected is { } code)
        {
            await Check.Error(() => mapping.ReadAsync(request).AsTask(), code);
        }
        else
        {
            var result = await mapping.ReadAsync(request);
            await Assert.That(result.SelectedXid).IsEqualTo(Item + "/versions/v2");
            await Assert.That(result.Document!.Length).IsEqualTo(0L);
            await Assert.That(result.Document.ContentType).IsEqualTo("application/octet-stream");
            await Assert.That(await DirectoryMappingTests.ReadHex(result.Document)).IsEqualTo("");
        }
        await Assert.That(tree.Reads.Contains("documents/n2.bin")).IsTrue();
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count - (change == "missing" ? 1 : 0));
    }

    [Test]
    public async Task StandaloneMetaIncludesItsActualDefaultVersionInTheRelatedEnvelope()
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Entity, Item + "/meta"));
        var meta = result.Metadata.GetProperty("entity");
        var version = result.Metadata.GetProperty("related").GetProperty("defaultversion");

        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo("#/entity");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo("#/related/defaultversion");
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo("#/related/defaultversion");
        await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo(Item + "/versions/v1");
        await Assert.That(version.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsTrue();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("copy", Item)]
    [Arguments("chain", "/mirrors/local/assets/copy")]
    [Arguments("dangling", "/documents/main/assets/missing")]
    public async Task ResourceAndMetaAliasViewsRemainUnexpandedAndKeepTheSourcesOwnIdentity(string id, string target)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var xid = "/mirrors/local/assets/" + id;
        var resource = (await mapping.ReadAsync(new(FederationOperation.Entity, xid))).Metadata.GetProperty("entity");
        var metaResult = (await mapping.ReadAsync(new(FederationOperation.Entity, xid + "/meta"))).Metadata;
        var meta = metaResult.GetProperty("entity");

        await Assert.That(resource.GetProperty("xid").GetString()).IsEqualTo(xid);
        await Assert.That(resource.GetProperty("assetid").GetString()).IsEqualTo(id);
        await Assert.That(resource.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(target);
        await Assert.That(resource.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("labels", out _)).IsFalse();
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo(target);
        await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo(xid + "/meta");
        await Assert.That(meta.TryGetProperty("defaultversionid", out _)).IsFalse();
        await Assert.That(metaResult.TryGetProperty("related", out _)).IsFalse();
        await NoDocuments(tree);
    }

    [Test]
    [Arguments(FederationOperation.Collection, "/mirrors/local/assets/copy/versions")]
    [Arguments(FederationOperation.Entity, "/mirrors/local/assets/copy/versions/v1")]
    public async Task AliasVersionViewsRetainTheCoreCannotDocXrefDiagnostic(FederationOperation operation, string xid)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var error = await Check.Error(() => mapping.ReadAsync(new(operation, xid)).AsTask(), FederationErrorCode.UnsupportedOperation);

        await Assert.That(error.Diagnostic).IsEqualTo("cannot_doc_xref");
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("/documents/main/assets", "stage", "PRODUCTION", Item)]
    [Arguments("/documents/main/assets", "note", "", Item)]
    [Arguments("/mirrors/local/assets", "stage", "production", "/mirrors/local/assets/copy")]
    public async Task LiteralLabelSelectionUsesTheDefaultVersionButReturnsTheDocumentViewIdentity(
        string collection, string label, string value, string expected)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Collection, collection, new(label, value)));

        await Assert.That(result.SelectedXid).IsEqualTo(expected);
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("xid").GetString()).IsEqualTo(expected);
        await Assert.That(result.Metadata.GetProperty("entity").GetProperty("self").GetString()).IsEqualTo("#/entity");
        if (expected.StartsWith("/mirrors/", StringComparison.Ordinal))
        {
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(Item);
            await Assert.That(result.Metadata.GetProperty("entity").TryGetProperty("versions", out _)).IsFalse();
        }
        await NoDocuments(tree);
    }

    [Test]
    [Arguments("stage", "development")]
    [Arguments("stage", "prod*")]
    public async Task NondefaultLabelsAndWildcardLookingValuesDoNotSelectResources(string label, string value)
    {
        var tree = MemoryTreeReader.Load();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, "/documents/main/assets", new(label, value))).AsTask(),
            FederationErrorCode.NotFound);
        await NoDocuments(tree);
    }

    [Test]
    public async Task InvalidLabelKeyIsRejectedBeforeAnyReaderAccess()
    {
        var tree = MemoryTreeReader.Load();
        await Check.Error(() => _ = new FederationReadRequest(FederationOperation.Collection, "/documents/main/assets",
            new("Stage", "production")), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SelectionCannotHideAnInvalidNonmatchingSiblingBehindAUniqueValidMatch()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/documents/main/assets/CON")
            {
                record["entity"]!["unexpected"] = true;
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, "/documents/main/assets",
            new("stage", "production"))).AsTask(), FederationErrorCode.InvalidPackage);
        await NoDocuments(tree);
    }

    [Test]
    public async Task TwoEffectiveDefaultMatchesAreAmbiguousRatherThanIndexOrderSelection()
    {
        var tree = Changed(record =>
        {
            if (record["entity"]?["xid"]?.GetValue<string>() == "/documents/main/assets/CON/versions/a:b@c.")
            {
                record["entity"]!["labels"] = JsonNode.Parse("""{"stage":"production"}""");
            }
        });
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ReadAsync(new(FederationOperation.Collection, "/documents/main/assets",
            new("stage", "production"))).AsTask(), FederationErrorCode.Ambiguous);
        await NoDocuments(tree);
    }

    private static MemoryTreeReader Changed(Action<JsonObject> change)
    {
        var tree = new MemoryTreeReader();
        foreach (var pair in MappingUriFixture.Rewrite(MemoryTreeReader.Load().Files, change)) { tree.Files.Add(pair.Key, pair.Value); }
        return tree;
    }

    private static async Task NoDocuments(MemoryTreeReader tree)
    {
        await Assert.That(tree.Reads.Any(path => path.StartsWith("documents/", StringComparison.Ordinal))).IsFalse();
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }
}
