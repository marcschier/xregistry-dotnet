// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.Oci;
using XRegistry.Federation;
using XRegistry.Models;

namespace XRegistry.Oci.Tests;

public class OciPackagedModelTests
{
    [Test]
    [Arguments(RegistryModelKind.Core)]
    [Arguments(RegistryModelKind.Endpoint)]
    [Arguments(RegistryModelKind.Message)]
    [Arguments(RegistryModelKind.Schema)]
    [Arguments(RegistryModelKind.CloudEvents)]
    [Arguments(RegistryModelKind.Registry)]
    [Arguments(RegistryModelKind.OpenUsd)]
    [Arguments(RegistryModelKind.Api)]
    [Arguments(RegistryModelKind.Publication)]
    [Arguments(RegistryModelKind.Wot)]
    [Arguments(RegistryModelKind.Media)]
    public async Task EveryPackagedModelProducesACompleteNativeSnapshotWithoutRuntimeModelGeneration(RegistryModelKind kind)
    {
        var compiled = BuiltInRegistryModels.Compile(kind);
        var source = JsonNode.Parse(compiled.Source.RootElement.GetRawText())!;
        var resolved = JsonNode.Parse(compiled.ResolvedSource.RootElement.GetRawText())!;
        var root = JsonNode.Parse(AuthoredCapture.Registry(RegistryJson.Parse(resolved.ToJsonString())).RootElement.GetRawText())!;
        root["entity"]!["modelsource"] = source;
        root["entity"]!["model"] = JsonNode.Parse(compiled.EffectiveModel.RootElement.GetRawText());
        var package = await OciSnapshotWriter.CreateAsync(new([RegistryJson.Parse(root.ToJsonString())]));
        await Assert.That(package.Validation.Configs).IsEqualTo(1);
        await Assert.That(package.Validation.Documents).IsEqualTo(0);
        await using var snapshot = await OciSnapshot.OpenAsync(package.CreateReader(), package.RootDigest,
            new(OciWriteOptionsForModels()));
        var metadata = await snapshot.ReadAsync(new(FederationOperation.Entity, "/"));
        foreach (var group in compiled.Groups.Values)
        {
            await Check.Json(metadata.Value.GetProperty(group.Plural), "{}");
            await Assert.That(metadata.Value.GetProperty(group.Plural + "count").GetInt32()).IsEqualTo(0);
        }
        await Assert.That(snapshot.Model.Groups.Count).IsEqualTo(compiled.Groups.Count);
        await Assert.That(JsonNode.DeepEquals(source, JsonNode.Parse(snapshot.ModelSource.GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(resolved, JsonNode.Parse(snapshot.ResolvedModelSource.GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(compiled.EffectiveModel.RootElement.GetRawText()),
            JsonNode.Parse(snapshot.Model.EffectiveModel.RootElement.GetRawText()))).IsTrue();
        if (kind == RegistryModelKind.CloudEvents)
        {
            await Assert.That(snapshot.ModelSource.GetProperty("groups").GetProperty("$includes").GetArrayLength()).IsEqualTo(3);
            await Assert.That(snapshot.ResolvedModelSource.GetProperty("groups").TryGetProperty("$includes", out _)).IsFalse();
        }
        if (kind == RegistryModelKind.Media)
        {
            await Assert.That(ReferenceEquals(snapshot.Model.Groups["endpoints"].Resources["messages"],
                snapshot.Model.Groups["messagegroups"].Resources["messages"])).IsTrue();
        }
    }

    private static FederationReadLimits OciWriteOptionsForModels() => new(maxWork: 4_000_000);
}
