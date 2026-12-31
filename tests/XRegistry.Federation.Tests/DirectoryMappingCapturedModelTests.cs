// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;

namespace XRegistry.Federation.Tests;

public class DirectoryMappingCapturedModelTests
{
    [Test]
    public async Task PreparedTreeKeepsTheOriginalModelExpansionAcrossIncludeChanges()
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!.AsObject();
        var entity = root["entity"]!;
        var resolver = new MutableInclude(RegistryJson.Parse(entity["modelsource"]!.ToJsonString()));
        var origin = new Uri("https://capture.example/model.json");
        var model = RegistryModel.Compile(RegistryJson.Parse("""{"$include":"parts/model.json"}"""),
            new() { SourceUri = origin, Resolver = resolver });
        resolver.Current = RegistryJson.Parse("{}");
        entity["modelsource"] = JsonNode.Parse(model.Source.RootElement.GetRawText());
        entity["model"] = JsonNode.Parse(model.EffectiveModel.RootElement.GetRawText());
        root["modelbase"] = origin.AbsoluteUri;
        root["resolvedmodelsource"] = JsonNode.Parse(model.ResolvedSource.RootElement.GetRawText());
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        var prepared = await DirectoryMapping.PreparePublicationAsync(tree);
        await using var mapping = await DirectoryMapping.OpenAsync(prepared);
        var captured = (await mapping.ReadAsync(new(FederationOperation.Model, "/"))).Metadata;
        await Assert.That(captured.GetProperty("modelsource").GetProperty("$include").GetString())
            .IsEqualTo("parts/model.json");
        await Assert.That(captured.GetProperty("modelbase").GetString()).IsEqualTo(origin.AbsoluteUri);
        await Assert.That(captured.GetProperty("resolvedmodelsource").GetProperty("groups")
            .GetProperty("mirrors").GetProperty("ximportresources")[0].GetString()).IsEqualTo("/documents/assets");
        await Assert.That(ReferenceEquals(mapping.Model.Groups["documents"].Resources["assets"],
            mapping.Model.Groups["mirrors"].Resources["assets"])).IsTrue();
        root.Remove("resolvedmodelsource");
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        root["resolvedmodelsource"] = JsonNode.Parse(resolver.Current.RootElement.GetRawText());
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        await Check.Error(() => DirectoryMapping.PreparePublicationAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(resolver.Calls).IsEqualTo(1);
    }

    private sealed class MutableInclude(RegistryJson initial) : IRegistryModelResolver
    {
        public RegistryJson Current { get; set; } = initial;
        public int Calls { get; private set; }

        public RegistryJson Resolve(Uri documentUri)
        {
            if (documentUri.AbsoluteUri != "https://capture.example/parts/model.json") { throw new UnauthorizedAccessException(); }
            Calls++;
            return Current;
        }
    }

    [Test]
    [Arguments(1, false)]
    [Arguments(2, true)]
    public async Task CapturedLocalModelIncludesHonorSessionDepth(int depth, bool complete)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        var entity = root["entity"]!.AsObject();
        var original = entity["modelsource"]!.AsObject();
        var attributes = original["attributes"] as JsonObject ?? new JsonObject();
        if (attributes.Parent is null) { original["attributes"] = attributes; }
        var includes = JsonNode.Parse("""
            {"first":{"$include":"#/attributes/second"},"second":{"$include":"#/attributes/third"},"third":{"type":"string"}}
            """)!.AsObject();
        foreach (var (name, value) in includes) { attributes.Add(name, value!.DeepClone()); }
        var compiled = RegistryModel.Compile(RegistryJson.Parse(original.ToJsonString()));
        root["resolvedmodelsource"] = JsonNode.Parse(compiled.ResolvedSource.RootElement.GetRawText());
        root["modelbase"] = "https://capture.example/model.json";
        if (entity.ContainsKey("model"))
        {
            entity["model"] = JsonNode.Parse(compiled.EffectiveModel.RootElement.GetRawText());
        }
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        var budget = new FederationReadBudget(new(maxDepth: depth));
        if (complete)
        {
            await using var mapping = await DirectoryMapping.OpenAsync(tree, budget: budget);
            await Assert.That(mapping.Model.Attributes["first"].Type).IsEqualTo(RegistryValueType.String);
        }
        else
        {
            await Check.Error(() => DirectoryMapping.OpenAsync(tree, budget: budget).AsTask(), FederationErrorCode.LimitExceeded);
        }
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments("""{"$include":7}""")]
    [Arguments("""{"$includes":"https://never-fetch.invalid/model"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model","$includes":[]}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model#not-a-pointer"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model#/%ff"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model#/%GG"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model#/bad~2token"}""")]
    public async Task OriginalIncludeSyntaxCannotBeHiddenBehindAValidResolvedCopy(string original)
    {
        var tree = Captured(JsonNode.Parse(original)!);
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    [Arguments("""{"$include":"https://never-fetch.invalid/model","description":"authored"}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model","attributes":{"fixture":{"type":"integer"}}}""")]
    [Arguments("""{"$include":"https://never-fetch.invalid/model","groups":{}}""")]
    public async Task IncludedModelMaterialCannotOverrideExplicitOriginalMembers(string original)
    {
        var tree = Captured(JsonNode.Parse(original)!);
        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(tree.Reads.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OriginalAndResolvedSourcesRemainSeparateWithoutAnyIncludeAcquisition()
    {
        var source = JsonNode.Parse("""
            {"$include":"parts/model.json#/model","attributes":{"fixture":{"type":"string"}}}
            """)!;
        var tree = Captured(source);
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));

        await Assert.That(result.Metadata.GetProperty("modelsource").GetProperty("$include").GetString())
            .IsEqualTo("parts/model.json#/model");
        await Assert.That(result.Metadata.GetProperty("resolvedmodelsource").GetProperty("groups").GetProperty("mirrors")
            .GetProperty("ximportresources")[0].GetString()).IsEqualTo("/documents/assets");
        await Assert.That(result.Metadata.GetProperty("modelbase").GetString()).IsEqualTo("https://capture.example/model.json");
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("model").GetRawText()),
            JsonNode.Parse(mapping.Model.EffectiveModel.RootElement.GetRawText()))).IsTrue();
        await Assert.That(ReferenceEquals(mapping.Model.Groups["documents"].Resources["assets"],
            mapping.Model.Groups["mirrors"].Resources["assets"])).IsTrue();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments("https://capture.example/model.json#")]
    [Arguments("https://capture.example/model.json#source")]
    [Arguments("https://capture.example/model.json?revision=1#%C3%A9")]
    [Arguments("https://capture.example/model.json?revision=1#source")]
    [Arguments("https://capture.example/model%23name.json?revision=1#source")]
    public async Task ModelBaseFragmentsAreRetainedButNotUsedAsIncludeDocumentIdentity(string modelBase)
    {
        var source = JsonNode.Parse("""
            {"$include":"parts/model.json#/model","attributes":{"fixture":{"type":"string"}}}
            """)!;
        var tree = Captured(source);
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        root["modelbase"] = modelBase;
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));
        await Assert.That(result.Metadata.GetProperty("modelbase").GetString()).IsEqualTo(modelBase);
        await Assert.That(ReferenceEquals(mapping.Model.Groups["documents"].Resources["assets"],
            mapping.Model.Groups["mirrors"].Resources["assets"])).IsTrue();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FragmentedModelBasePreservesQueryWhenCheckingSameDocumentIncludes(bool inconsistent)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        var source = root["entity"]!["modelsource"]!.DeepClone();
        var resolved = source.DeepClone();
        source["attributes"]!["copied"] = new JsonObject
        {
            ["$include"] = "https://capture.example/model.json?revision=1#/attributes/fixture"
        };
        resolved["attributes"]!["copied"] = new JsonObject { ["type"] = inconsistent ? "integer" : "string" };
        root["entity"]!["modelsource"] = source;
        root["resolvedmodelsource"] = resolved;
        root["modelbase"] = "https://capture.example/model.json?revision=1#section";
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        if (inconsistent)
        {
            await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        }
        else
        {
            await using var mapping = await DirectoryMapping.OpenAsync(tree);
            var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));
            await Assert.That(result.Metadata.GetProperty("modelbase").GetString())
                .IsEqualTo("https://capture.example/model.json?revision=1#section");
        }
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    [Arguments("file:///C:/models/root%20model.json#retained", @".\root model.json#/attributes/fixture", "string", true)]
    [Arguments("file:///C:/models/root%20model.json#retained", @".\root model.json#/attributes/fixture", "integer", false)]
    [Arguments("file:///opt/models/root%20model.json#retained", "/opt/models/root model.json#/attributes/fixture", "integer", false)]
    [Arguments("file://files.example.test/share/root%20model.json#retained",
        @"\\files.example.test\other\external model.json#/attributes/fixture", "integer", true)]
    public async Task NativeIncludesUseRetainedFileModelBaseWithoutOpeningTargets(string modelBase, string include,
        string resolvedType, bool valid)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        var source = root["entity"]!["modelsource"]!.DeepClone();
        var resolved = source.DeepClone();
        source["attributes"]!["copied"] = new JsonObject { ["$include"] = include };
        resolved["attributes"]!["copied"] = new JsonObject { ["type"] = resolvedType };
        root["entity"]!["modelsource"] = source;
        root["resolvedmodelsource"] = resolved;
        root["modelbase"] = modelBase;
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        if (valid)
        {
            await using var mapping = await DirectoryMapping.OpenAsync(tree);
            var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));
            await Assert.That(result.Metadata.GetProperty("modelbase").GetString()).IsEqualTo(modelBase);
            await Assert.That(result.Metadata.GetProperty("modelsource").GetProperty("attributes")
                .GetProperty("copied").GetProperty("$include").GetString()).IsEqualTo(include);
            await Assert.That(result.Metadata.GetProperty("resolvedmodelsource").GetProperty("attributes")
                .GetProperty("copied").GetProperty("type").GetString()).IsEqualTo(resolvedType);
        }
        else
        {
            await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        }
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    [Arguments("?revision=1#/attributes/fixture", true)]
    [Arguments("http://[fe80::1]/model.json?revision=1#/attributes/fixture", false)]
    public async Task FragmentedScopedModelBaseDoesNotConflateUnscopedIncludes(string include, bool isLocal)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        var source = root["entity"]!["modelsource"]!.DeepClone();
        var resolved = source.DeepClone();
        source["attributes"]!["copied"] = new JsonObject { ["$include"] = include };
        resolved["attributes"]!["copied"] = new JsonObject { ["type"] = "integer" };
        root["entity"]!["modelsource"] = source;
        root["resolvedmodelsource"] = resolved;
        root["modelbase"] = "http://[fe80::1%251]/model.json?revision=1#section";
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        if (isLocal)
        {
            await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        }
        else
        {
            await using var mapping = await DirectoryMapping.OpenAsync(tree);
            await Assert.That(mapping.Model.Attributes["copied"].Type).IsEqualTo(RegistryValueType.Integer);
        }
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    [Arguments("resolved")]
    [Arguments("base")]
    [Arguments("relative-base")]
    [Arguments("unresolved")]
    [Arguments("full-model")]
    public async Task IncludedSourceNeedsCompleteAndConsistentCapturedModelMaterial(string problem)
    {
        var source = JsonNode.Parse("""
            {"$include":"parts/model.json#/model","attributes":{"fixture":{"type":"string"}}}
            """)!;
        var tree = Captured(source);
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        switch (problem)
        {
            case "resolved": root.AsObject().Remove("resolvedmodelsource"); break;
            case "base": root.AsObject().Remove("modelbase"); break;
            case "relative-base": root["modelbase"] = "relative/model.json"; break;
            case "unresolved": root["resolvedmodelsource"]!["$include"] = "parts/other.json"; break;
            case "full-model": root["entity"]!["model"] = new JsonObject(); break;
        }
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
        await Assert.That(tree.DisposedStreams).IsEqualTo(1);
    }

    [Test]
    public async Task PackagedMediaCaptureReplaysCorrectedMessageDefinitionsWithoutAcquisition()
    {
        var compiled = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        root["entity"]!.AsObject().Remove("fixture");
        root["entity"]!["modelsource"] = JsonNode.Parse(compiled.Source.RootElement.GetRawText());
        root["entity"]!["model"] = JsonNode.Parse(compiled.EffectiveModel.RootElement.GetRawText());
        root["resolvedmodelsource"] = JsonNode.Parse(compiled.ResolvedSource.RootElement.GetRawText());
        root["modelbase"] = "https://xregistry.invalid/spec/workingdrafts/models/media-endpoints/model.json";
        root["collections"] = new JsonArray(compiled.Groups.Keys.Order(StringComparer.Ordinal)
            .Select((name, index) => (JsonNode)new JsonObject
            {
                ["kind"] = "collection",
                ["xid"] = "/" + name,
                ["href"] = "indexes/" + index + ".json",
                ["size"] = 0,
                ["sha256"] = new string('0', 64)
            }).ToArray());
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("modelsource").GetRawText()),
            JsonNode.Parse(compiled.Source.RootElement.GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("resolvedmodelsource").GetRawText()),
            JsonNode.Parse(compiled.ResolvedSource.RootElement.GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("model").GetRawText()),
            JsonNode.Parse(compiled.EffectiveModel.RootElement.GetRawText()))).IsTrue();
        await Assert.That(ReferenceEquals(mapping.Model.Groups["endpoints"].Resources["messages"],
            mapping.Model.Groups["messagegroups"].Resources["messages"])).IsTrue();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    public async Task PackagedMediaCaptureValidatesPopulatedOfflineGraphWithoutAcquisition()
    {
        var tree = CapturedMediaGraph();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var validation = await mapping.ValidateAsync();

        await Assert.That(validation.SnapshotClass).IsEqualTo("offline-complete");
        await Assert.That(validation.MetadataObjects).IsEqualTo(15);
        await Assert.That(validation.Documents).IsEqualTo(0);
        await Assert.That(ReferenceEquals(mapping.Model.Groups["endpoints"].Resources["messages"],
            mapping.Model.Groups["messagegroups"].Resources["messages"])).IsTrue();
        foreach (var group in new[] { "endpoints", "messagegroups" })
        {
            var version = await mapping.ReadAsync(new(FederationOperation.Entity,
                $"/{group}/g/messages/m/versions/v1"));
            var options = version.Metadata.GetProperty("entity").GetProperty("protocoloptions");
            await Assert.That(options.GetProperty("status").GetString()).IsEqualTo("202");
            var query = options.GetProperty("query");
            await Assert.That(query.GetArrayLength()).IsEqualTo(1);
            await Assert.That(query[0].GetProperty("name").GetString()).IsEqualTo("channel");
            await Assert.That(query[0].GetProperty("value").GetString()).IsEqualTo("a{device}");
        }
        await Assert.That(tree.Reads.Count).IsEqualTo(15);
        await Assert.That(tree.Reads.All(path => path == "registry.json" ||
            path.StartsWith("indexes/", StringComparison.Ordinal) ||
            path.StartsWith("records/", StringComparison.Ordinal))).IsTrue();
        await Assert.That(tree.DisposedStreams).IsEqualTo(tree.Reads.Count);
    }

    [Test]
    public async Task CompactModelsApplyCoreDefaultsWithoutInferringResourceTypeSharing()
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        var groups = root["entity"]!["modelsource"]!["groups"]!;
        groups["independent"]!["resources"]!["assets"] = groups["documents"]!["resources"]!["assets"]!.DeepClone();
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var original = mapping.Model.Groups["documents"].Resources["assets"];
        var imported = mapping.Model.Groups["mirrors"].Resources["assets"];
        var independent = mapping.Model.Groups["independent"].Resources["assets"];
        await Assert.That(mapping.Model.Attributes.ContainsKey("registryid")).IsTrue();
        await Assert.That(mapping.Model.Groups["documents"].Attributes.ContainsKey("documentid")).IsTrue();
        await Assert.That(original.Attributes.ContainsKey("versionid")).IsTrue();
        await Assert.That(original.HasDocument).IsTrue();
        await Assert.That(original.MaxVersions.IsZero).IsTrue();
        await Assert.That(ReferenceEquals(original, imported)).IsTrue();
        await Assert.That(ReferenceEquals(original, independent)).IsFalse();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PackagedMediaOfflineGraphRejectsMissingOrChangedVersion(bool missing)
    {
        var tree = CapturedMediaGraph();
        const string path = "records/messagegroups-version.json";
        if (missing) { tree.Files.Remove(path); }
        else { tree.Files[path] = [0xff]; }
        await using var mapping = await DirectoryMapping.OpenAsync(tree);

        await Check.Error(() => mapping.ValidateAsync().AsTask(),
            missing ? FederationErrorCode.InvalidPackage : FederationErrorCode.IntegrityError);
        await Assert.That(tree.Reads.Contains(path)).IsTrue();
        await Assert.That(tree.Reads.All(read => read == "registry.json" ||
            read.StartsWith("indexes/", StringComparison.Ordinal) ||
            read.StartsWith("records/", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ModelReadsReturnInterpretedModelAndCapturedSource(bool includeFullModel, bool includeResolvedSource)
    {
        var tree = MemoryTreeReader.Load();
        if (includeFullModel || includeResolvedSource)
        {
            await using var original = await DirectoryMapping.OpenAsync(tree);
            var root = JsonNode.Parse(tree.Files["registry.json"])!;
            if (includeFullModel)
            {
                root["entity"]!["model"] = JsonNode.Parse(original.Model.EffectiveModel.RootElement.GetRawText());
            }
            if (includeResolvedSource)
            {
                root["resolvedmodelsource"] = root["entity"]!["modelsource"]!.DeepClone();
            }
            tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
            tree.Reads.Clear();
        }

        var bytes = tree.Files["registry.json"].ToArray();
        await using var mapping = await DirectoryMapping.OpenAsync(tree);
        var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));

        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("model").GetRawText()),
            JsonNode.Parse(mapping.Model.EffectiveModel.RootElement.GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("modelsource").GetRawText()),
            JsonNode.Parse(mapping.Model.Source.RootElement.GetRawText()))).IsTrue();
        await Assert.That(result.Metadata.TryGetProperty("resolvedmodelsource", out var resolved))
            .IsEqualTo(includeResolvedSource);
        if (includeResolvedSource)
        {
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(resolved.GetRawText()),
                JsonNode.Parse(mapping.Model.Source.RootElement.GetRawText()))).IsTrue();
        }
        await Assert.That(tree.Files["registry.json"].SequenceEqual(bytes)).IsTrue();
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    [Arguments("absent")]
    [Arguments("equal")]
    [Arguments("changed")]
    [Arguments("extra")]
    [Arguments("removed")]
    public async Task IncludeFreeDirectoryModelReadsRetainOnlyConsistentResolvedSource(string kind)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        var resolved = root["entity"]!["modelsource"]!.DeepClone().AsObject();
        switch (kind)
        {
            case "changed": resolved["attributes"]!["fixture"]!["type"] = "integer"; break;
            case "extra": resolved["description"] = "unretained"; break;
            case "removed": resolved["attributes"]!.AsObject().Remove("fixture"); break;
        }
        if (kind != "absent") { root["resolvedmodelsource"] = resolved; }
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());

        if (kind is "changed" or "extra" or "removed")
        {
            await Check.Error(() => DirectoryMapping.OpenAsync(tree).AsTask(), FederationErrorCode.InvalidPackage);
        }
        else
        {
            await using var mapping = await DirectoryMapping.OpenAsync(tree);
            var result = await mapping.ReadAsync(new(FederationOperation.Model, "/"));
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("model").GetRawText()),
                JsonNode.Parse(mapping.Model.EffectiveModel.RootElement.GetRawText()))).IsTrue();
            await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.GetProperty("modelsource").GetRawText()),
                root["entity"]!["modelsource"])).IsTrue();
            var hasResolved = result.Metadata.TryGetProperty("resolvedmodelsource", out var returned);
            await Assert.That(hasResolved).IsEqualTo(kind == "equal");
            if (hasResolved)
            {
                await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(returned.GetRawText()), resolved)).IsTrue();
            }
        }
        await Assert.That(string.Join(",", tree.Reads)).IsEqualTo("registry.json");
    }

    [Test]
    public async Task CapturedFullModelComparisonUsesTheSharedWorkBudget()
    {
        var baselineBudget = new FederationReadBudget();
        await using var baseline = await DirectoryMapping.OpenAsync(MemoryTreeReader.Load(), baselineBudget);
        var effective = baseline.Model.EffectiveModel.RootElement;
        var values = CountValues(effective);
        var tree = WithFullModel(effective);
        var measured = new FederationReadBudget();
        await using var captured = await DirectoryMapping.OpenAsync(tree, measured);
        var expectedWork = baselineBudget.Work + 3 * values;
        await Assert.That(measured.Work).IsEqualTo(expectedWork);

        var exactBudget = new FederationReadBudget(new(maxWork: expectedWork));
        await using var exact = await DirectoryMapping.OpenAsync(WithFullModel(effective), exactBudget);
        await Assert.That(exactBudget.Work).IsEqualTo(expectedWork);

        var limitedTree = WithFullModel(effective);
        var limited = new FederationReadBudget(new(maxWork: expectedWork - 1));
        await Check.Error(() => DirectoryMapping.OpenAsync(limitedTree, limited).AsTask(),
            FederationErrorCode.LimitExceeded);
        await Assert.That(string.Join(",", limitedTree.Reads)).IsEqualTo("registry.json");

        static MemoryTreeReader WithFullModel(JsonElement model)
        {
            var result = MemoryTreeReader.Load();
            var root = JsonNode.Parse(result.Files["registry.json"])!;
            root["entity"]!["model"] = JsonNode.Parse(model.GetRawText());
            result.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
            return result;
        }

        static long CountValues(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => 1L + value.EnumerateObject().Sum(property => CountValues(property.Value)),
            JsonValueKind.Array => 1L + value.EnumerateArray().Sum(CountValues),
            _ => 1L
        };
    }

    private static MemoryTreeReader Captured(JsonNode original)
    {
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        root["resolvedmodelsource"] = root["entity"]!["modelsource"]!.DeepClone();
        root["modelbase"] = "https://capture.example/model.json";
        root["entity"]!["modelsource"] = original;
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        return tree;
    }

    private static MemoryTreeReader CapturedMediaGraph()
    {
        var compiled = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var tree = MemoryTreeReader.Load();
        var root = JsonNode.Parse(tree.Files["registry.json"])!;
        tree.Files.Clear();
        root["entity"]!.AsObject().Remove("fixture");
        root["entity"]!["modelsource"] = JsonNode.Parse(compiled.Source.RootElement.GetRawText());
        root["entity"]!["model"] = JsonNode.Parse(compiled.EffectiveModel.RootElement.GetRawText());
        root["resolvedmodelsource"] = JsonNode.Parse(compiled.ResolvedSource.RootElement.GetRawText());
        root["modelbase"] = "https://xregistry.invalid/spec/workingdrafts/models/media-endpoints/model.json";
        root["collections"] = new JsonArray(Group("endpoints", "endpoint"), Group("messagegroups", "messagegroup"));
        tree.Files["registry.json"] = Encoding.UTF8.GetBytes(root.ToJsonString());
        tree.Files["unreferenced.json"] = [0xff];
        return tree;

        JsonObject Group(string plural, string singular)
        {
            var groupXid = $"/{plural}/g";
            var resourceXid = groupXid + "/messages/m";
            var versionXid = resourceXid + "/versions/v1";
            var version = Record("version", Entity(versionXid, "messageid", "m"));
            version["entity"]!["versionid"] = "v1";
            version["entity"]!["isdefault"] = true;
            version["entity"]!["ancestorid"] = "v1";
            version["entity"]!["protocol"] = "HTTP";
            version["entity"]!["protocoloptions"] = new JsonObject
            {
                ["status"] = "202",
                ["query"] = new JsonArray(new JsonObject { ["name"] = "channel", ["value"] = "a{device}" })
            };
            version["document"] = new JsonObject { ["kind"] = "none" };
            var versionReference = Store("version", versionXid, $"records/{plural}-version.json", version);
            var versions = Collection(resourceXid + "/versions", versionReference);
            var versionsReference = Store("collection", resourceXid + "/versions",
                $"indexes/{plural}-versions.json", versions);
            var meta = Record("meta", Entity(resourceXid + "/meta", "messageid", "m"));
            meta["entity"]!["readonly"] = true;
            meta["entity"]!["defaultversionid"] = "v1";
            meta["entity"]!["defaultversionsticky"] = false;
            var metaReference = Store("meta", resourceXid + "/meta", $"records/{plural}-meta.json", meta);
            var resource = Record("resource", new JsonObject { ["xid"] = resourceXid, ["messageid"] = "m" });
            resource["meta"] = metaReference;
            resource["collections"] = new JsonArray(versionsReference);
            var resourceReference = Store("resource", resourceXid, $"records/{plural}-resource.json", resource);
            var resources = Collection(groupXid + "/messages", resourceReference);
            var resourcesReference = Store("collection", groupXid + "/messages",
                $"indexes/{plural}-messages.json", resources);
            var group = Record("group", Entity(groupXid, singular + "id", "g"));
            group["collections"] = new JsonArray(resourcesReference);
            var groupReference = Store("group", groupXid, $"records/{plural}-group.json", group);
            return Store("collection", "/" + plural, $"indexes/{plural}.json",
                Collection("/" + plural, groupReference));
        }

        JsonObject Store(string kind, string xid, string path, JsonNode value)
        {
            var bytes = Encoding.UTF8.GetBytes(value.ToJsonString());
            tree.Files.Add(path, bytes);
            return new JsonObject
            {
                ["kind"] = kind,
                ["xid"] = xid,
                ["href"] = path,
                ["size"] = bytes.Length,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
            };
        }

        static JsonObject Record(string kind, JsonObject entity) => new()
        {
            ["format"] = "xregistry-document-tree",
            ["formatversion"] = "1",
            ["kind"] = kind,
            ["entity"] = entity
        };

        static JsonObject Collection(string xid, JsonObject entry) => new()
        {
            ["format"] = "xregistry-document-tree",
            ["formatversion"] = "1",
            ["kind"] = "collection",
            ["xid"] = xid,
            ["count"] = 1,
            ["entries"] = new JsonArray(entry)
        };

        static JsonObject Entity(string xid, string idName, string id) => new()
        {
            ["epoch"] = 1,
            ["createdat"] = "2026-09-04T00:00:00Z",
            ["modifiedat"] = "2026-09-04T00:00:00Z",
            ["xid"] = xid,
            [idName] = id
        };
    }
}
