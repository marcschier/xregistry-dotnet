// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.File;
using XRegistry.Federation;
using XRegistry.Federation.Tests;

namespace XRegistry.File.Tests;

public class FileRegistryXidTests
{
    [Test]
    [Arguments("all")]
    [Arguments("indexes")]
    [Arguments("records")]
    public async Task FileMappingReadsInlineAndMixedTreesWithoutChangingBytes(string placement)
    {
        var root = FileIntegrationFixture.CreateDirectory("xregistry-file-inline-");
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping");
            var files = MappingUriFixture.Inline(MappingUriFixture.Load(fixture), path => placement switch
            {
                "all" => true,
                "indexes" => path.StartsWith("indexes/", StringComparison.Ordinal),
                _ => path.StartsWith("records/", StringComparison.Ordinal)
            });
            foreach (var pair in files)
            {
                var path = Path.Combine(root.FullName, pair.Key.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllBytes(path, pair.Value);
            }
            const string version = "/documents/main/assets/item/versions/v1";
            var endpoint = FileIntegrationFixture.Uri(root.FullName);
            await using var source = await FileRegistrySource.OpenAsync(endpoint, FileRegistryLayout.DocumentTree,
                authorizedRoot: endpoint);
            var metadata = await source.ReadAsync(new(FederationOperation.Entity, version));
            var document = await source.ReadAsync(new(FederationOperation.Document, version));
            await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("versionid").GetString()).IsEqualTo("v1");
            await Assert.That(await FileIntegrationFixture.Hex(document.Document!)).IsEqualTo("7B2268656C6C6F223A22776F726C64227D0A");
            await Assert.That(document.Context.RootSha256).IsEqualTo(
                Convert.ToHexString(SHA256.HashData(files["registry.json"])).ToLowerInvariant());
            await Assert.That(document.Context.IsImmutable).IsFalse();

            using var reader = FileDocumentTreeReader.Open(endpoint);
            await using var mapping = await DirectoryMapping.OpenAsync(reader);
            var validation = await mapping.ValidateAsync();
            await Assert.That(validation.MetadataObjects).IsEqualTo(files.Keys.Count(path =>
                path == "registry.json" || path.StartsWith("indexes/", StringComparison.Ordinal) ||
                path.StartsWith("records/", StringComparison.Ordinal)));
            await Assert.That(validation.Documents).IsEqualTo(3);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FileMappingComposesEscapedEntityCollectionAndDocumentSelection(bool rewritten)
    {
        var root = FileIntegrationFixture.CreateDirectory();
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mapping");
            var files = rewritten ? MappingUriFixture.Renamed(fixture, true) : MappingUriFixture.Load(fixture);
            foreach (var pair in files)
            {
                var path = Path.Combine(root.FullName, pair.Key.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllBytes(path, pair.Value);
            }
            await using var source = await FileRegistrySource.OpenAsync(FileIntegrationFixture.Uri(root.FullName),
                FileRegistryLayout.DocumentTree, authorizedRoot: FileIntegrationFixture.Uri(root.FullName));
            var target = rewritten ? "/documents/group%3aone/assets/item%40stable/%76ersions/v%3a1" :
                "/%64ocuments/%6dain/assets/CON/%76ersions/a%3ab%40c.";
            var stored = rewritten ? "/%64ocuments/group%3Aone/%61ssets/item%40stable/%76ersions/v%3A1" :
                "/documents/main/assets/CON/versions/a:b@c.";
            var metadata = await source.ReadAsync(new(FederationOperation.Entity, target));
            await Assert.That(metadata.SelectedXid).IsEqualTo(stored);
            await Assert.That(metadata.Metadata.GetProperty("entity").GetProperty("xid").GetString()).IsEqualTo(stored);
            var collection = await source.ReadAsync(new(FederationOperation.Collection, target[..target.LastIndexOf('/')]));
            var id = rewritten ? "v:1" : "a:b@c.";
            await Assert.That(collection.Metadata.GetProperty("entities").GetProperty(id).GetProperty("versionid").GetString()).IsEqualTo(id);
            var document = await source.ReadAsync(new(FederationOperation.Document, target));
            await Assert.That(document.SelectedXid).IsEqualTo(stored);
            await Assert.That(await FileIntegrationFixture.Hex(document.Document!))
                .IsEqualTo(rewritten ? "7B2268656C6C6F223A22776F726C64227D0A" : "0001FF7F0A");
            await Assert.That(document.Context.Binding).IsEqualTo("file");
            await Assert.That(document.Context.Source).IsEqualTo(FileIntegrationFixture.Uri(root.FullName).AbsoluteUri);
            await source.DisposeAsync();
            await Assert.That(await FileIntegrationFixture.Hex(document.Document!))
                .IsEqualTo(rewritten ? "7B2268656C6C6F223A22776F726C64227D0A" : "0001FF7F0A");
        }
        finally { root.Delete(recursive: true); }
    }
}
