// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;

namespace XRegistry.Oci.Tests;

public class OciCapturedModelTests
{
    [Test]
    public async Task PublicationUsesTheModelUpdateExpansionAndRejectsMissingHistory()
    {
        var resolver = new MutableInclude();
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"$include":"https://models.example/items"}"""),
            new() { Resolver = resolver });
        resolver.Current = RegistryJson.Parse("""{"groups":{"other":{"singular":"otheritem"}}}""");
        var records = AuthoredCapture.Groups(1);
        var root = JsonNode.Parse(records[0].RootElement.GetRawText())!.AsObject();
        root["entity"]!["modelsource"] = JsonNode.Parse(model.Source.RootElement.GetRawText());
        root["entity"]!["model"] = JsonNode.Parse(model.EffectiveModel.RootElement.GetRawText());
        root["modelresolved"] = JsonNode.Parse(model.ResolvedSource.RootElement.GetRawText());
        records[0] = RegistryJson.Parse(root.ToJsonString());
        var package = await OciSnapshotWriter.CreateAsync(new(records));
        await using var snapshot = await OciSnapshot.OpenAsync(package.CreateReader(), package.RootDigest);
        var stored = await snapshot.ReadAsync(new(FederationOperation.Model, "/"));
        await Assert.That(stored.Value.GetProperty("modelsource").GetProperty("$include").GetString())
            .IsEqualTo("https://models.example/items");
        await Assert.That(snapshot.ResolvedModelSource.GetProperty("groups").GetProperty("items")
            .GetProperty("singular").GetString()).IsEqualTo("item");
        await Assert.That(snapshot.ResolvedModelSource.TryGetProperty("attributes", out _)).IsFalse();
        root.Remove("modelresolved");
        records[0] = RegistryJson.Parse(root.ToJsonString());
        await Check.Error(() => OciSnapshotWriter.CreateAsync(new(records)).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    private sealed class MutableInclude : IRegistryModelResolver
    {
        public RegistryJson Current { get; set; } = RegistryJson.Parse("""{"groups":{"items":{"singular":"item"}}}""");
        public int Calls { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            if (documentUri.AbsoluteUri != "https://models.example/items") { throw new UnauthorizedAccessException(); }
            Calls++;
            return Current;
        }
    }

    [Test]
    [Arguments("""{"$include":"https://never-fetch.invalid/model","description":"authored"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model","groups":{}}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model#/%ff"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model#/%GG"}""")]
    public async Task OriginalSourceContradictionsAndMalformedPointersFailBeforeReadingEntityContent(string original)
    {
        var tree = MemoryLayout.Load();
        GraphFixture.Record(tree, "/", record => record["entity"]!["modelsource"] = JsonNode.Parse(original));

        await Check.Error(() => OciSnapshot.OpenLayoutAsync(tree, "offline").AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Count).IsEqualTo(5);
    }
}
