// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.File;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;
using XRegistry.Oci.Tests;
using IOFile = System.IO.File;

namespace XRegistry.File.Tests;

public class FileRegistrySourceTests
{
    [Test]
    public async Task LinkedOciFileSourceReturnsTheSharedUnfetchedDocumentDescriptor()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.OciLayout);
            await using var source = await FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(root.FullName),
                FileRegistryLayout.OciLayout, "linked");
            var result = await source.ReadAsync(new(FederationOperation.Document, "/imports/shared/files/alias/versions/v2"));
            await Assert.That(result.SelectedXid).IsEqualTo("/dirs/main/files/sample/versions/v2");
            await Assert.That(result.Context.Revision).IsEqualTo(FileIntegrationFixture.Linked);
            await Assert.That(result.Context.Source).IsEqualTo(FileIntegrationFixture.Uri(root.FullName).AbsoluteUri);
            await Assert.That(result.Document).IsNull();
            await Assert.That(System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(result.ExternalDocument.GetRawText()),
                System.Text.Json.Nodes.JsonNode.Parse("""
                    {"kind":"external","uri":"https://documents.example.org/sample-v2.json"}
                    """))).IsTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task CatalogAdvertisementsRequireAnExplicitAuthorizedBoundary()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        var other = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.OciLayout);
            var data = new System.Text.Json.Nodes.JsonObject
            {
                ["federationprofiles"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["binding"] = "file",
                    ["endpoint"] = FileIntegrationFixture.Uri(root.FullName).AbsoluteUri,
                    ["parameters"] = new System.Text.Json.Nodes.JsonObject { ["layout"] = "oci-layout", ["reference"] = "offline" },
                }),
            };
            var advertisement = CatalogDescription.Parse(Encoding.UTF8.GetBytes(data.ToJsonString())).Advertisements[0];
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenProfileAsync(advertisement,
                FileIntegrationFixture.Uri(other.FullName)).AsTask(), FederationErrorCode.PolicyDenied);
            await using var source = await FileRegistrySource.OpenProfileAsync(advertisement, FileIntegrationFixture.Uri(root.FullName));
            await Assert.That(source.Context.Revision).IsEqualTo(FileIntegrationFixture.Offline);
            data["federationprofiles"]![0]!["parameters"]!["unsupported"] = true;
            var unsupported = CatalogDescription.Parse(Encoding.UTF8.GetBytes(data.ToJsonString())).Advertisements[0];
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenProfileAsync(unsupported,
                FileIntegrationFixture.Uri(root.FullName)).AsTask(), FederationErrorCode.UnsupportedOperation);
        }
        finally
        {
            root.Delete(recursive: true);
            other.Delete(recursive: true);
        }
    }

    [Test]
    public async Task FailedBootstrapClosesBothOwnedRootAndBoundaryAnchors()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var child = Directory.CreateDirectory(Path.Combine(root.FullName, "child"));
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(child.FullName),
                FileRegistryLayout.DocumentTree, authorizedRoot: FileIntegrationFixture.Uri(root.FullName)).AsTask(),
                FederationErrorCode.NotFound);
            var moved = Path.Combine(root.FullName, "moved");
            Directory.Move(child.FullName, moved);
            await Assert.That(Directory.Exists(moved)).IsTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, null, "/documents/main/assets/item", "7B2268656C6C6F223A22776F726C64227D0A")]
    [Arguments(FileRegistryLayout.OciLayout, "offline", "/dirs/main/files/sample", "7B2274797065223A22737472696E67227D0A")]
    public async Task FrozenLayoutsDispatchExplicitly(FileRegistryLayout layout, string? reference, string target, string hex)
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            await using var source = await FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(root.FullName), layout, reference);
            var result = await ((IFederationReadSource)source).ReadAsync(new(FederationOperation.Document, target));
            await Assert.That(await FileIntegrationFixture.Hex(result.Document!)).IsEqualTo(hex);
            await Assert.That(result.Context.Source).IsEqualTo(FileIntegrationFixture.Uri(root.FullName).AbsoluteUri);
            await Assert.That(result.Context.Binding).IsEqualTo("file");
            await Assert.That(source.Layout).IsEqualTo(layout);
            await Assert.That(source.Model.Groups.Count > 0).IsTrue();
            await Assert.That(FederationCapabilities.GetResolutionOwner(source.Capabilities)).IsEqualTo(FederationResolutionOwner.Consumer);
            if (layout == FileRegistryLayout.OciLayout)
            {
                await Assert.That(result.Context.Revision).IsEqualTo(FileIntegrationFixture.Offline);
                await Assert.That(result.Context.RequestedRevision).IsEqualTo("offline");
                await Assert.That(result.Context.IsImmutable).IsTrue();
            }
            else
            {
                await Assert.That(result.Context.RootSha256).IsEqualTo("7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf");
                await Assert.That(result.Context.IsImmutable).IsFalse();
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, null, "/documents/main/assets/item", "document-tree")]
    [Arguments(FileRegistryLayout.OciLayout, "offline", "/dirs/main/files/sample", "oci-layout")]
    public async Task EveryFileReadRetainsTheLayoutAndFilesystemGuarantee(
        FileRegistryLayout layout, string? reference, string target, string expectedLayout)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-origin-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            var endpoint = FileIntegrationFixture.Uri(root.FullName);
            await using var source = await FileRegistrySource.OpenAsync(endpoint, layout, reference);
            var context = source.Context;

            await Assert.That(context.Source).IsEqualTo(endpoint.AbsoluteUri);
            await Assert.That(context.FileOrigin!.Layout).IsEqualTo(expectedLayout);
            await Assert.That(context.FileOrigin.HasImmutableFileSystemSnapshot).IsFalse();
            await Assert.That(context.IsImmutable).IsEqualTo(layout == FileRegistryLayout.OciLayout);
            await Assert.That(context.RootSha256).IsEqualTo(layout == FileRegistryLayout.OciLayout
                ? FileIntegrationFixture.Offline["sha256:".Length..]
                : "7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf");
            await Assert.That(context.FileOrigin.RootSha256).IsEqualTo(context.RootSha256);

            foreach (var operation in new[]
                {
                    FederationOperation.Entity, FederationOperation.Model,
                    FederationOperation.Capabilities, FederationOperation.Document
                })
            {
                var result = await source.ReadAsync(new(operation, operation == FederationOperation.Document ? target : "/"));
                await Assert.That(result.Context).IsEqualTo(context);
                await Assert.That(result.Context.FileOrigin!.Layout).IsEqualTo(expectedLayout);
                await Assert.That(result.Context.FileOrigin.HasImmutableFileSystemSnapshot).IsFalse();
                await Assert.That(result.Context.FileOrigin.RootSha256).IsEqualTo(context.RootSha256);
                if (operation == FederationOperation.Entity)
                {
                    var entity = result.Metadata.GetProperty("entity");
                    await Assert.That(entity.TryGetProperty("fileorigin", out _)).IsFalse();
                    await Assert.That(entity.TryGetProperty("filelayout", out _)).IsFalse();
                }
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, null, "/documents/main/assets/item", "document-tree")]
    [Arguments(FileRegistryLayout.OciLayout, "offline", "/dirs/main/files/sample", "oci-layout")]
    public async Task CatalogSelectionRetainsTheFileOriginOnTheSelectedDocument(
        FileRegistryLayout layout, string? reference, string target, string expectedLayout)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-catalog-origin-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            var endpoint = FileIntegrationFixture.Uri(root.FullName);
            var parameters = new System.Text.Json.Nodes.JsonObject { ["layout"] = expectedLayout };
            if (reference is not null) { parameters["reference"] = reference; }
            var data = new System.Text.Json.Nodes.JsonObject
            {
                ["versionid"] = "catalog-v2",
                ["federationprofiles"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                {
                    ["binding"] = "file",
                    ["endpoint"] = endpoint.AbsoluteUri,
                    ["parameters"] = parameters,
                }),
            };
            var description = CatalogDescription.Parse(Encoding.UTF8.GetBytes(data.ToJsonString()));
            var catalog = new NativeRegistryContext("http", "https://catalog.example/registry");
            const string descriptionXid = "/categories/public/registries/schemas/versions/catalog-v2";

            await using var lease = await CatalogSourceSelection.OpenAsync(description, catalog, descriptionXid,
                new(["file"]), async (advertisement, budget, token) =>
                {
                    var source = await FileRegistrySource.OpenProfileAsync(advertisement, endpoint, budget, token);
                    return new FederationSourceLease(source, source.DisposeAsync);
                });
            var result = await lease.Source.ReadAsync(new(FederationOperation.Document, target));

            await Assert.That(result.Context).IsEqualTo(lease.Source.Context);
            await Assert.That(result.Context.Source).IsEqualTo(endpoint.AbsoluteUri);
            await Assert.That(result.Context.FileOrigin!.Layout).IsEqualTo(expectedLayout);
            await Assert.That(result.Context.FileOrigin.HasImmutableFileSystemSnapshot).IsFalse();
            await Assert.That(result.Context.RootSha256).IsEqualTo(layout == FileRegistryLayout.OciLayout
                ? FileIntegrationFixture.Offline["sha256:".Length..]
                : "7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf");
            await Assert.That(result.Context.FileOrigin.RootSha256).IsEqualTo(result.Context.RootSha256);
            await Assert.That(result.Context.CatalogOrigin!.CatalogContext).IsEqualTo(catalog);
            await Assert.That(result.Context.CatalogOrigin.DescriptionVersionXid).IsEqualTo(descriptionXid);
            await Assert.That(result.Document!.Length > 0).IsTrue();
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, false, "document-tree")]
    [Arguments(FileRegistryLayout.DocumentTree, true, "document-tree")]
    [Arguments(FileRegistryLayout.OciLayout, false, "oci-layout")]
    [Arguments(FileRegistryLayout.OciLayout, true, "oci-layout")]
    public async Task SharedReadersRetainTheSuppliedFilesystemGuarantee(
        FileRegistryLayout layout, bool immutableFileSystem, string expectedLayout)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-supplied-origin-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            await Assert.That(reader.Context.FileOrigin!.Layout).IsNull();
            await Assert.That(reader.Context.FileOrigin.HasImmutableFileSystemSnapshot).IsFalse();
            var supplied = new FileTreeContext(reader, new(null, immutableFileSystem));

            if (layout == FileRegistryLayout.DocumentTree)
            {
                await using var mapping = await DirectoryMapping.OpenAsync(supplied);
                var result = await mapping.ReadAsync(new(FederationOperation.Entity, "/"));
                await Verify(result.Context, mapping.Context);
            }
            else
            {
                await using var snapshot = await OciSnapshot.OpenLayoutAsync(supplied, "offline");
                var result = await snapshot.ReadAsync(new(FederationOperation.Entity, "/"));
                await Verify(result.Context, snapshot.Context);
            }

            async Task Verify(NativeRegistryContext result, NativeRegistryContext selected)
            {
                await Assert.That(result).IsEqualTo(selected);
                await Assert.That(result.FileOrigin!.Layout).IsEqualTo(expectedLayout);
                await Assert.That(result.FileOrigin.HasImmutableFileSystemSnapshot).IsEqualTo(immutableFileSystem);
                await Assert.That(result.FileOrigin.RootSha256).IsEqualTo(result.RootSha256);
                await Assert.That(result.IsImmutable).IsEqualTo(layout == FileRegistryLayout.OciLayout);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, "document-tree", false)]
    [Arguments(FileRegistryLayout.DocumentTree, "document-tree", true)]
    [Arguments(FileRegistryLayout.OciLayout, "oci-layout", false)]
    [Arguments(FileRegistryLayout.OciLayout, "oci-layout", true)]
    public async Task SuppliedFileRootCommitmentsAreVerifiedAndRetained(
        FileRegistryLayout layout, string expectedLayout, bool originCommitment)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-root-pin-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            var expected = layout == FileRegistryLayout.OciLayout
                ? FileIntegrationFixture.Offline["sha256:".Length..]
                : "7e4c37ca61b2b875ee055a8fc67e5c90c48b344689823a12dc1fb0a6e33232bf";
            var supplied = new FileTreeContext(reader,
                new(expectedLayout, false, originCommitment ? expected : null),
                originCommitment ? null : expected);

            if (layout == FileRegistryLayout.DocumentTree)
            {
                await using var mapping = await DirectoryMapping.OpenAsync(supplied);
                await Verify(mapping.Context);
            }
            else
            {
                await using var snapshot = await OciSnapshot.OpenLayoutAsync(supplied, "offline");
                await Verify(snapshot.Context);
            }

            async Task Verify(NativeRegistryContext context)
            {
                await Assert.That(context.RootSha256).IsEqualTo(expected);
                await Assert.That(context.FileOrigin!.RootSha256).IsEqualTo(expected);
                await Assert.That(context.FileOrigin.Layout).IsEqualTo(expectedLayout);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, "document-tree", false)]
    [Arguments(FileRegistryLayout.DocumentTree, "document-tree", true)]
    [Arguments(FileRegistryLayout.OciLayout, "oci-layout", false)]
    [Arguments(FileRegistryLayout.OciLayout, "oci-layout", true)]
    public async Task MismatchedFileRootCommitmentsRejectBeforeRootInterpretation(
        FileRegistryLayout layout, string selectedLayout, bool originCommitment)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-root-mismatch-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            if (layout == FileRegistryLayout.DocumentTree)
            {
                IOFile.WriteAllText(Path.Combine(root.FullName, "registry.json"), "{not-json");
            }
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            var wrong = new string('0', 64);
            var supplied = new FileTreeContext(reader,
                new(selectedLayout, false, originCommitment ? wrong : null),
                originCommitment ? null : wrong);
            if (layout == FileRegistryLayout.DocumentTree)
            {
                await FileIntegrationFixture.Error(() => DirectoryMapping.OpenAsync(supplied).AsTask(),
                    FederationErrorCode.IntegrityError);
                await Assert.That(supplied.Reads).IsEqualTo(1);
            }
            else
            {
                await FileIntegrationFixture.Error(() => OciSnapshot.OpenLayoutAsync(supplied, "offline").AsTask(),
                    FederationErrorCode.IntegrityError);
                await Assert.That(supplied.Reads).IsEqualTo(2);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, "document-tree")]
    [Arguments(FileRegistryLayout.OciLayout, "oci-layout")]
    public async Task ContradictoryFileRootCommitmentsRejectBeforeReading(FileRegistryLayout layout, string selectedLayout)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-root-conflict-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            var supplied = new FileTreeContext(reader, new(selectedLayout, false, new string('a', 64)),
                new string('b', 64));
            if (layout == FileRegistryLayout.DocumentTree)
            {
                await FileIntegrationFixture.Error(() => DirectoryMapping.OpenAsync(supplied).AsTask(),
                    FederationErrorCode.IntegrityError);
            }
            else
            {
                await FileIntegrationFixture.Error(() => OciSnapshot.OpenLayoutAsync(supplied, "offline").AsTask(),
                    FederationErrorCode.IntegrityError);
            }
            await Assert.That(supplied.Reads).IsEqualTo(0);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, null, "/documents/main/assets/item", "document-tree",
        "7B2268656C6C6F223A22776F726C64227D0A")]
    [Arguments(FileRegistryLayout.OciLayout, "offline", "/dirs/main/files/sample", "oci-layout",
        "7B2274797065223A22737472696E67227D0A")]
    public async Task FileBackedProducerResultsRetainOriginOutsideCoreMetadata(
        FileRegistryLayout layout, string? reference, string target, string expectedLayout, string documentHex)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-producer-origin-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            var endpoint = FileIntegrationFixture.Uri(root.FullName);
            await using var source = await FileRegistrySource.OpenAsync(endpoint, layout, reference);
            var selectedContext = source.Context;
            var registration = new FederationSourceRegistration("selected", FederationRepresentation.DocumentView,
                (_, _) => ValueTask.FromResult(new FederationSourceLease(source, source.DisposeAsync, "access-profile")));
            await using var view = new ProducerRegistryView(source.Model, new Uri("https://view.example/registry"),
                "view", [registration]);
            var metadata = await view.ReadAsync(RegistryPath.Parse(target + "$details"));
            var document = await view.ReadAsync(RegistryPath.Parse(target));

            foreach (var result in new[] { metadata, document })
            {
                var origin = result.Origins.Single();
                await Assert.That(origin.Context).IsEqualTo(selectedContext);
                await Assert.That(origin.Context.Source).IsEqualTo(endpoint.AbsoluteUri);
                await Assert.That(origin.Context.FileOrigin!.Layout).IsEqualTo(expectedLayout);
                await Assert.That(origin.Context.FileOrigin.RootSha256).IsEqualTo(selectedContext.RootSha256);
                await Assert.That(origin.Context.FileOrigin.HasImmutableFileSystemSnapshot).IsFalse();
                await Assert.That(origin.CredentialStamp).IsEqualTo("access-profile");
            }
            await Assert.That(metadata.Metadata.TryGetProperty("fileorigin", out _)).IsFalse();
            await Assert.That(metadata.Metadata.TryGetProperty("filelayout", out _)).IsFalse();
            await Assert.That(await FileIntegrationFixture.Hex(document.Document!)).IsEqualTo(documentHex);
            await Assert.That(document.DocumentSelection!.Source.Context).IsEqualTo(selectedContext);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(FileRegistryLayout.DocumentTree, "oci-layout")]
    [Arguments(FileRegistryLayout.OciLayout, "document-tree")]
    public async Task AConflictingFileLayoutIsRejectedBeforeReadingContent(FileRegistryLayout layout, string selectedLayout)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-layout-conflict-");
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, layout);
            using var reader = FileDocumentTreeReader.Open(FileIntegrationFixture.Uri(root.FullName));
            var supplied = new FileTreeContext(reader, new(selectedLayout, false));
            if (layout == FileRegistryLayout.DocumentTree)
            {
                await FileIntegrationFixture.Error(() => DirectoryMapping.OpenAsync(supplied).AsTask(),
                    FederationErrorCode.InconsistentSnapshot);
            }
            else
            {
                await FileIntegrationFixture.Error(() => OciSnapshot.OpenLayoutAsync(supplied, "offline").AsTask(),
                    FederationErrorCode.InconsistentSnapshot);
            }
            await Assert.That(supplied.Reads).IsEqualTo(0);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments("")]
    [Arguments("DOCUMENT-TREE")]
    [Arguments("automatic")]
    public async Task FileOriginRejectsUnknownLayoutNames(string layout)
    {
        await Assert.That(() => new NativeFileOrigin(layout, false)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task FileOriginRejectsMalformedRootCommitments()
    {
        foreach (var invalid in new[]
            {
                "", new string('a', 63), new string('a', 65), new string('A', 64),
                new string('g', 64), "sha256:" + new string('a', 64)
            })
        {
            await Assert.That(() => new NativeFileOrigin("document-tree", false, invalid)).Throws<ArgumentException>();
        }
        var valid = new NativeFileOrigin("document-tree", false, new string('0', 64));
        await Assert.That(valid.RootSha256).IsEqualTo(new string('0', 64));
    }

    [Test]
    [Arguments("document-tree", "not-allowed", FederationErrorCode.InvalidPackage)]
    [Arguments("document-tree", "", FederationErrorCode.InvalidPackage)]
    [Arguments("oci-layout", null, FederationErrorCode.InvalidPackage)]
    [Arguments("oci-layout", "", FederationErrorCode.InvalidPackage)]
    [Arguments("automatic", null, FederationErrorCode.UnsupportedOperation)]
    public async Task ReferenceRulesAndUnknownLayoutsFailBeforeReads(string layout, string? reference, FederationErrorCode code)
    {
        var missing = FileIntegrationFixture.Uri(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(missing, layout, reference).AsTask(), code);
    }

    [Test]
    public async Task SelectedLayoutNeverFallsBack()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.OciLayout);
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(root.FullName),
                FileRegistryLayout.DocumentTree).AsTask(), FederationErrorCode.NotFound);
            FileIntegrationFixture.CopyFixture(root.FullName, FileRegistryLayout.DocumentTree);
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(root.FullName),
                FileRegistryLayout.OciLayout, "absent").AsTask(), FederationErrorCode.NotFound);
            await using var mapping = await FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(root.FullName), "document-tree");
            var result = await mapping.ReadAsync(new(FederationOperation.Document, "/documents/main/assets/item"));
            await Assert.That(await FileIntegrationFixture.Hex(result.Document!)).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task AuthorizedBoundaryIsComponentAware()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var boundary = Directory.CreateDirectory(Path.Combine(root.FullName, "root"));
            var child = Directory.CreateDirectory(Path.Combine(boundary.FullName, "selected"));
            var other = Directory.CreateDirectory(Path.Combine(root.FullName, "root-other"));
            FileIntegrationFixture.CopyFixture(child.FullName, FileRegistryLayout.OciLayout);
            FileIntegrationFixture.CopyFixture(other.FullName, FileRegistryLayout.OciLayout);
            await using var source = await FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(child.FullName),
                FileRegistryLayout.OciLayout, "offline", FileIntegrationFixture.Uri(boundary.FullName));
            var result = await source.ReadAsync(new(FederationOperation.Entity, "/"));
            await Assert.That(result.Metadata.GetProperty("entity").GetProperty("registryid").GetString()).IsEqualTo("fixture-offline");
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(other.FullName),
                FileRegistryLayout.OciLayout, "offline", FileIntegrationFixture.Uri(boundary.FullName)).AsTask(),
                FederationErrorCode.PolicyDenied);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments("backslash")]
    [Arguments("empty-component")]
    [Arguments("dot")]
    [Arguments("encoded-parent")]
    [Arguments("bad-escape")]
    [Arguments("bad-utf8")]
    [Arguments("remote")]
    [Arguments("query")]
    [Arguments("fragment")]
    [Arguments("missing-scheme")]
    [Arguments("encoded-separator")]
    [Arguments("separator-before-utf8")]
    [Arguments("backslash-before-utf8")]
    [Arguments("encoded-control")]
    [Arguments("nested-drive")]
    [Arguments("credentials")]
    public async Task UnsafeOriginalLocatorsCannotBecomeNormalizedAuthorizedPaths(string mutation)
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var endpoint = FileIntegrationFixture.Uri(root.FullName).AbsoluteUri;
            endpoint = mutation switch
            {
                "backslash" => endpoint + "a\\b",
                "empty-component" => endpoint + "/a",
                "dot" => endpoint + "./",
                "encoded-parent" => endpoint + "%2e%2e/",
                "bad-escape" => endpoint + "%zz/",
                "bad-utf8" => endpoint + "%C0%AE/",
                "remote" => "file://remote.example/registry/",
                "query" => endpoint + "?token=not-a-credential",
                "fragment" => endpoint + "#other",
                "missing-scheme" => root.FullName,
                "encoded-separator" => endpoint + "a%2fb",
                "separator-before-utf8" => endpoint + "%ff%2F",
                "backslash-before-utf8" => endpoint + "%ff%5c",
                "encoded-control" => endpoint + "%00/",
                "nested-drive" => endpoint + "data/D%3A/registry/",
                "credentials" => "file://user:password@localhost/C:/registry/",
                _ => throw new InvalidOperationException(),
            };
            var expected = mutation is "bad-escape" or "bad-utf8" or "query" or "fragment" or "missing-scheme" or "credentials"
                ? FederationErrorCode.InvalidPackage : FederationErrorCode.PolicyDenied;
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(endpoint, "document-tree").AsTask(), expected);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task AuthorizedRootsAndSelectedRootsNeverFollowReparseOrSymbolicLinks()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        var outside = FileIntegrationFixture.CreateDirectory();
        var link = Path.Combine(root.FullName, "link");
        try
        {
            FileIntegrationFixture.CopyFixture(outside.FullName, FileRegistryLayout.OciLayout);
            await FileIntegrationFixture.CreateDirectoryLink(link, outside.FullName);
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(link),
                FileRegistryLayout.OciLayout, "offline", FileIntegrationFixture.Uri(root.FullName)).AsTask(),
                FederationErrorCode.PolicyDenied);
            await FileIntegrationFixture.Error(() => FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(link),
                FileRegistryLayout.OciLayout, "offline", FileIntegrationFixture.Uri(link)).AsTask(),
                FederationErrorCode.PolicyDenied);
        }
        finally
        {
            if (Directory.Exists(link)) { Directory.Delete(link); }
            root.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Test]
    public async Task OwnedSourceAndReturnedResultsHaveSeparateLifetimes()
    {
        var root = FileIntegrationFixture.CreateDirectory();
        var selected = Directory.CreateDirectory(Path.Combine(root.FullName, "selected"));
        try
        {
            FileIntegrationFixture.CopyFixture(selected.FullName, FileRegistryLayout.OciLayout);
            var source = await FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(selected.FullName),
                FileRegistryLayout.OciLayout, "offline", FileIntegrationFixture.Uri(root.FullName));
            var result = await source.ReadAsync(new(FederationOperation.Document, "/dirs/main/files/binary"));
            await source.DisposeAsync();
            await source.DisposeAsync();
            await Assert.That(async () => { await source.ReadAsync(new(FederationOperation.Entity, "/")); })
                .Throws<ObjectDisposedException>();
            Directory.Move(selected.FullName, Path.Combine(root.FullName, "moved"));
            await Assert.That(await FileIntegrationFixture.Hex(result.Document!)).IsEqualTo("00017F80FF0D0A");
            await Assert.That(result.Context.Revision).IsEqualTo(FileIntegrationFixture.Offline);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class FileTreeContext(IDocumentTreeReader inner, NativeFileOrigin origin, string? rootSha256 = null)
        : IDocumentTreeReader
    {
        public NativeRegistryContext Context { get; } = new(inner.Context.Binding, inner.Context.Source,
            inner.Context.Revision, inner.Context.IsImmutable, rootSha256 ?? inner.Context.RootSha256)
        {
            RootPath = inner.Context.RootPath,
            RequestedRevision = inner.Context.RequestedRevision,
            CatalogOrigin = inner.Context.CatalogOrigin,
            FileOrigin = origin
        };
        public int Reads { get; private set; }

        public ValueTask<Stream?> OpenReadAsync(string rootRelativePath, CancellationToken cancellationToken = default)
        {
            Reads++;
            return inner.OpenReadAsync(rootRelativePath, cancellationToken);
        }
    }
}

internal static class FileIntegrationFixture
{
    internal const string Offline = AuthoredCapture.Offline;
    internal const string Linked = AuthoredCapture.Linked;

    internal static DirectoryInfo CreateDirectory(string prefix = "xregistry-file-integration-")
    {
        var directory = Directory.CreateTempSubdirectory(prefix);
        return OperatingSystem.IsWindows() ? new DirectoryInfo(CanonicalWindowsDirectory(directory.FullName)) : directory;
    }

    internal static Uri Uri(string path) => new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) + Path.DirectorySeparatorChar);

    internal static string Corpus => Path.Combine(AppContext.BaseDirectory, "Oracle");
    internal static string OciFixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Oci");

    internal static void CopyFixture(string destination, FileRegistryLayout layout)
    {
        if (layout == FileRegistryLayout.OciLayout)
        {
            foreach (var (path, bytes) in AuthoredCapture.LoadLayout(OciFixture))
            {
                var target = Path.Combine(destination, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                IOFile.WriteAllBytes(target, bytes);
            }
            return;
        }
        var source = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            IOFile.Copy(file, target, overwrite: false);
        }
    }

    internal static async Task<string> Hex(FederationDocument document)
    {
        using var stream = document.OpenRead();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return Convert.ToHexString(buffer.ToArray());
    }

    internal static async Task<FederationException> Error(Func<Task> action, FederationErrorCode expected)
    {
        var error = await Assert.That(action).Throws<FederationException>() ?? throw new InvalidOperationException("Expected failure.");
        await Assert.That(error.Code).IsEqualTo(expected);
        return error;
    }

    internal static async Task CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, RedirectStandardError = true };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path '" +
            link.Replace("'", "''", StringComparison.Ordinal) + "' -Target '" +
            target.Replace("'", "''", StringComparison.Ordinal) + "' | Out-Null");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not create test link.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); } }
        await Assert.That(process.ExitCode).IsEqualTo(0);
    }

    private static string CanonicalWindowsDirectory(string path)
    {
        using var handle = CreateFile(path, GenericRead, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero,
            OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not open the temporary File test directory.");
        }

        var buffer = new char[16_384];
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not resolve the temporary File test directory.");
        }

        if (length >= buffer.Length) { throw new InvalidOperationException("The temporary File test path is too long."); }
        var actual = new string(buffer, 0, (int)length);
        if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) { actual = @"\\" + actual[8..]; }
        else if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) { actual = actual[4..]; }
        return Path.TrimEndingDirectorySeparator(actual);
    }

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, char[] path, uint count, uint flags);

    internal static async ValueTask<OciSnapshotPackage> Package(string reference = "offline", string? registryId = null,
        string? registryUri = null)
    {
        var files = AuthoredCapture.LoadLayout(OciFixture);
        using var entrypoint = JsonDocument.Parse(files["index.json"]);
        var root = entrypoint.RootElement.GetProperty("manifests").EnumerateArray().Single(e =>
            e.GetProperty("annotations").GetProperty("org.opencontainers.image.ref.name").GetString() == reference);
        var records = new List<RegistryJson>();
        var documents = new Dictionary<string, FederationDocument>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        Walk(root);
        return await OciSnapshotWriter.CreateAsync(new(records, documents));

        void Walk(JsonElement descriptor)
        {
            var digest = descriptor.GetProperty("digest").GetString()!;
            if (!visited.Add(digest)) { return; }
            var media = descriptor.GetProperty("mediaType").GetString();
            using var node = JsonDocument.Parse(files["blobs/sha256/" + digest[7..]]);
            if (media == "application/vnd.oci.image.index.v1+json")
            {
                foreach (var edge in node.RootElement.GetProperty("manifests").EnumerateArray()) { Walk(edge); }
                return;
            }
            var config = node.RootElement.GetProperty("config").GetProperty("digest").GetString()!;
            var record = RegistryJson.Parse(files["blobs/sha256/" + config[7..]]);
            if ((registryId is not null || registryUri is not null) && record.RootElement.GetProperty("kind").GetString() == "registry")
            {
                var changed = JsonNode.Parse(record.RootElement.GetRawText())!;
                if (registryId is not null) { changed["entity"]!["registryid"] = registryId; }
                if (registryUri is not null)
                {
                    var entity = changed["entity"]!;
                    entity["registryuri"] = registryUri;
                    var resolved = changed["modelresolved"]!;
                    foreach (var source in new[] { entity["modelsource"]!, resolved })
                    {
                        source["attributes"] ??= new JsonObject();
                        source["attributes"]!["registryuri"] = JsonNode.Parse("""{"type":"uriabsolute","readonly":true}""");
                    }
                    var model = RegistryModel.Compile(RegistryJson.Parse(resolved.ToJsonString()));
                    entity["model"] = JsonNode.Parse(model.EffectiveModel.RootElement.GetRawText());
                }
                record = RegistryJson.Parse(changed.ToJsonString());
            }
            records.Add(record);
            if (record.RootElement.TryGetProperty("document", out var document) && document.GetProperty("mode").GetString() == "embedded")
            {
                var layer = node.RootElement.GetProperty("layers")[0].GetProperty("digest").GetString()!;
                documents.Add(record.RootElement.GetProperty("entity").GetProperty("xid").GetString()!,
                    new FederationDocument(files["blobs/sha256/" + layer[7..]]));
            }
        }
    }
}
