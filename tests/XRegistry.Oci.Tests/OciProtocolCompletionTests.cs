// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciProtocolCompletionTests
{
    [Test]
    [Arguments("node")]
    [Arguments("descriptor")]
    [Arguments("layout")]
    public async Task UnknownNonProfileAnnotationsRemainNonAuthoritativeIncludingEmptyKeys(string placement)
    {
        var tree = MemoryLayout.Load();
        if (placement == "layout")
        {
            var layout = JsonNode.Parse(tree.Files["index.json"])!.AsObject();
            layout["annotations"] = new JsonObject { [""] = "", ["example.metadata"] = """{"registryid":"not-authoritative"}""" };
            tree.Files["index.json"] = GraphFixture.Encode(layout);
        }
        else
        {
            GraphFixture.Node(tree, "registry", "/", node =>
            {
                var annotations = placement == "node" ? node["annotations"]! : node["manifests"]![0]!["annotations"]!;
                annotations[""] = "";
                annotations["example.metadata"] = """{"registryid":"not-authoritative"}""";
            });
        }

        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var validation = await snapshot.ValidateAsync();
        var metadata = await snapshot.ReadAsync(new(FederationOperation.Entity, "/"));

        await Assert.That(validation.Configs).IsEqualTo(25);
        await Assert.That(metadata.Value.GetProperty("registryid").GetString()).IsEqualTo("fixture-offline");
        await Assert.That(metadata.Value.TryGetProperty("example.metadata", out _)).IsFalse();
    }

    [Test]
    public async Task UnsupportedApiViewFailsWithoutInventingNavigationOrAcquiringMoreObjects()
    {
        var tree = MemoryLayout.Load();
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        var reads = tree.Reads.Count;
        var request = new FederationReadRequest(FederationOperation.Entity, "/dirs/main",
            representation: FederationRepresentation.ApiView);

        await Check.Error(() => snapshot.ReadAsync(request).AsTask(), FederationErrorCode.UnsupportedOperation);
        await Check.Error(() => ((IFederationReadSource)snapshot).ReadAsync(request).AsTask(), FederationErrorCode.UnsupportedOperation);

        await Assert.That(tree.Reads.Count).IsEqualTo(reads);
    }

    [Test]
    [Arguments("offline", FederationErrorCode.InvalidPackage)]
    [Arguments(OciBootstrapTests.Offline, FederationErrorCode.InvalidPackage)]
    [Arguments("sha256:0000000000000000000000000000000000000000000000000000000000000000", FederationErrorCode.NotFound)]
    public async Task MissingAdvertisedAndUnlistedRootBlobsHaveDifferentOutcomes(string reference, FederationErrorCode expected)
    {
        var tree = MemoryLayout.Load();
        tree.Files.Remove("blobs/sha256/" + OciBootstrapTests.Offline[7..]);

        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, reference).AsTask(), expected);

        await Assert.That(tree.Reads.Count).IsEqualTo(3);
        await Assert.That(tree.Reads[^1]).IsEqualTo("blobs/sha256/" + (reference == "offline" ? OciBootstrapTests.Offline : reference)[7..]);
    }

    [Test]
    [Arguments(GraphFixture.Config, true)]
    [Arguments("application/vnd.xregistry.metadata.v1+json", false)]
    public async Task ManifestDescriptorNamesTheConfigNotTheManifestArtifact(string artifact, bool valid)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Node(tree, "registry", "/", node => node["manifests"]![0]!["artifactType"] = artifact);
        if (!valid)
        {
            await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.InvalidPackage);
            return;
        }
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "offline");
        await Assert.That(snapshot.SnapshotClass).IsEqualTo("offline-complete");
    }

    [Test]
    [Arguments("complete")]
    [Arguments("missing-size")]
    [Arguments("missing-digest")]
    [Arguments("bad-digest")]
    [Arguments("origin")]
    public async Task LinkedDocumentRetainsTheBaseAndOnlyAPairedIntegrityAssertion(string mutation)
    {
        const string version = OciDocumentTests.Sample + "/versions/v2";
        const string documentBase = "https://origin.example/folder/";
        var digest = GraphFixture.Hash("payload"u8.ToArray());
        var tree = MemoryLayout.Load();
        GraphFixture.Rewrite(tree, (node, media) =>
        {
            if (media == GraphFixture.Config && node["entity"]?["xid"]?.GetValue<string>() == version)
            {
                var document = node["document"]!;
                document["base"] = documentBase;
                if (mutation != "missing-size") { document["size"] = 7; }
                if (mutation != "missing-digest") { document["digest"] = mutation == "bad-digest" ? digest[7..] : digest; }
                if (mutation == "origin") { document["origin"] = documentBase; }
            }
            return GraphFixture.Encode(node);
        }, "linked");
        await using var snapshot = await OciSnapshot.OpenLayoutAsync(tree, "linked");
        if (mutation != "complete")
        {
            await Check.Error(() => snapshot.ReadExternalDocumentDescriptorAsync(version).AsTask(), FederationErrorCode.InvalidPackage);
            return;
        }
        var native = await snapshot.ReadExternalDocumentDescriptorAsync(version);
        var read = await ((IFederationReadSource)snapshot).ReadAsync(new(FederationOperation.Document, version));
        foreach (var value in new[] { native.ExternalDocument, read.ExternalDocument })
        {
            await Assert.That(value.GetProperty("base").GetString()).IsEqualTo(documentBase);
            await Assert.That(value.GetProperty("size").GetInt32()).IsEqualTo(7);
            await Assert.That(value.GetProperty("digest").GetString()).IsEqualTo(digest);
        }
    }
}
