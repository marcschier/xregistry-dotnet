// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class OpenUsdHostIntegrationTests
{
    [Test]
    [Arguments("image/png", "textures/surface.png")]
    [Arguments("application/octet-stream; profile=Volume", "volumes/cache.vdb")]
    public async Task OpaqueArtifactsNeverReachTheFormatValidatorOrReceiveFabricatedValidationFlags(
        string mediaType, string identifier)
    {
        var validator = new RecordingValidator();
        var engine = CreateOpenUsd(validator: validator);
        await Seed(engine);
        validator.Calls = 0;
        validator.FormatsSeen.Clear();
        var metadata = Artifact(identifier, "Texture", "Opaque/1.0");
        metadata["contenttype"] = mediaType;
        metadata["usdassetbase64"] = "/wAB";
        var assigned = OpenUsdIdentifiers.CreateSymbolicIdCandidate(identifier, 4096);
        var path = "/usdassetgroups/g/usdassets/" + assigned;
        var result = await Send(engine, RegistryAction.Replace, path + "$details", metadata.ToJsonString());

        await Assert.That(validator.Calls).IsEqualTo(0);
        await Assert.That(validator.FormatsSeen.Count).IsEqualTo(0);
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidatedreason").GetString()).Contains("does not permit format validation");
        await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(result.Metadata.RootElement.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        await Assert.That(result.Metadata.RootElement.GetProperty("contenttype").GetString()).IsEqualTo(mediaType);
        var stored = await Send(engine, RegistryAction.Read, path + "/versions/1");
        await Assert.That(stored.IsDocument).IsTrue();
        await Assert.That(stored.ContentType).IsEqualTo(mediaType);
        using var content = stored.Document!.OpenRead();
        await Assert.That(content.ReadByte()).IsEqualTo(255);
        await Assert.That(content.ReadByte()).IsEqualTo(0);
        await Assert.That(content.ReadByte()).IsEqualTo(1);
        await Assert.That(content.ReadByte()).IsEqualTo(-1);
    }

    [Test]
    [Arguments("a/b.png", "a.b.png")]
    [Arguments("texture.png", "./texture.png")]
    public async Task AnExistingResourcesAssetIdentifierCannotBeReboundEvenWhenItsSymbolicIdWouldMatch(string original, string changed)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var id = OpenUsdIdentifiers.CreateSymbolicIdCandidate(original, 4096);
        var path = "/usdassetgroups/g/usdassets/" + id + "$details";
        await Send(engine, RegistryAction.Replace, path, Artifact(original, "Texture", "Opaque/1.0").ToJsonString());
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Replace, path,
            Artifact(changed, "Texture", "Opaque/1.0").ToJsonString()), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Post, path,
            Artifact(changed, "Texture", "Opaque/1.0").ToJsonString()), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RevisionsKeepTheSymbolicResourceIdentityAndTheirOwnDigests(bool sticky)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        const string identifier = "textures/a.png";
        const string resource = "/usdassetgroups/g/usdassets/textures.a.png";
        var first = Revision([0, 255]);
        var second = Revision([255, 0]);
        await Send(engine, RegistryAction.Replace, resource + "$details", first.ToJsonString());
        await Send(engine, RegistryAction.Post, resource + "$details", second.ToJsonString());
        if (sticky)
        {
            await Send(engine, RegistryAction.Patch, resource + "/meta", """{"defaultversionid":"1","defaultversionsticky":true}""");
        }

        foreach (var (version, revision) in new[] { ("1", first), ("2", second) })
        {
            var path = resource + "/versions/" + version;
            var metadata = (await Send(engine, RegistryAction.Read, path + "$details")).Metadata!.RootElement;
            await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(path);
            await Assert.That(metadata.GetProperty("usdassetid").GetString()).IsEqualTo("textures.a.png");
            await Assert.That(metadata.GetProperty("assetidentifier").GetString()).IsEqualTo(identifier);
            await Assert.That(metadata.GetProperty("digest").GetString()).IsEqualTo(revision["digest"]!.GetValue<string>());
        }
        var current = await Send(engine, RegistryAction.Read, resource);
        using var document = current.Document!.OpenRead();
        await Assert.That(Convert.ToHexString(await SHA256.HashDataAsync(document)).ToLowerInvariant())
            .IsEqualTo((sticky ? first : second)["digest"]!.GetValue<string>());

        static JsonObject Revision(byte[] bytes)
        {
            var artifact = Artifact(identifier, "Texture", "Opaque/1.0");
            artifact["usdassetbase64"] = Convert.ToBase64String(bytes);
            artifact["digest"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            artifact["digestalg"] = "Sha256";
            return artifact;
        }
    }

    [Test]
    [Arguments("wrong-id")]
    [Arguments("wrong-name")]
    [Arguments("unnormalized")]
    [Arguments("missing-name")]
    [Arguments("missing-identifier")]
    public async Task AssetIdentityAndVerbatimNamesAreValidatedBeforePublishing(string mutation)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var artifact = Artifact("textures/a.png", "Texture", "Opaque/1.0");
        var id = "textures.a.png";
        if (mutation == "wrong-id") { id = "other"; }
        if (mutation == "wrong-name") { artifact["name"] = "display name"; }
        if (mutation == "unnormalized") { artifact["assetidentifier"] = "./textures/a.png"; artifact["name"] = "./textures/a.png"; }
        if (mutation == "missing-name") { artifact.Remove("name"); }
        if (mutation == "missing-identifier") { artifact.Remove("assetidentifier"); }

        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/" + id + "$details",
            artifact.ToJsonString()), mutation == "missing-identifier" ? "required_attribute_missing" : "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement.GetProperty("usdassetscount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task SymbolicOpenUsdIdsDoNotReplaceAuthoredNamesInGenericMetadata()
    {
        var engine = CreateOpenUsd();
        const string groupPath = "/usdassetgroups/a.b";
        const string artifactPath = groupPath + "/usdassets/textures.a.png";
        var group = Group();
        group["name"] = "a/b";
        group["usdassets"]!["textures.a.png"] = Artifact("textures/a.png", "Texture", "Opaque/1.0");
        await Send(engine, RegistryAction.Replace, groupPath, group.ToJsonString());

        var container = (await Send(engine, RegistryAction.Read, groupPath)).Metadata!.RootElement;
        await Assert.That(container.GetProperty("usdassetgroupid").GetString()).IsEqualTo("a.b");
        await Assert.That(container.GetProperty("name").GetString()).IsEqualTo("a/b");
        foreach (var path in new[] { artifactPath + "$details", artifactPath + "/versions/1$details" })
        {
            var artifact = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
            await Assert.That(artifact.GetProperty("usdassetid").GetString()).IsEqualTo("textures.a.png");
            await Assert.That(artifact.GetProperty("assetidentifier").GetString()).IsEqualTo("textures/a.png");
            await Assert.That(artifact.GetProperty("name").GetString()).IsEqualTo("textures/a.png");
        }
    }

    [Test]
    [Arguments("missing-root")]
    [Arguments("duplicate-root")]
    [Arguments("wrong-rootlayer")]
    [Arguments("missing-dependency")]
    [Arguments("missing-group-name")]
    public async Task InvalidFinalGroupGraphsFailAtomically(string mutation)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = CreateOpenUsd(persistence);
        var group = Group();
        var assets = group["usdassets"]!.AsObject();
        if (mutation == "missing-root") { assets.Clear(); }
        if (mutation == "duplicate-root") { assets["second.usda"] = Artifact("second.usda", "RootLayer", "OpenUSD/1.0"); }
        if (mutation == "wrong-rootlayer") { group["rootlayer"] = "missing.usda"; }
        if (mutation == "missing-dependency") { assets["scene.usda"]!["dependson"] = new JsonArray("missing.png"); }
        if (mutation == "missing-group-name") { group.Remove("name"); }

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g", group.ToJsonString()), "invalid_attribute");
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task DependenciesMustBeUpdatedBeforeAReferencedArtifactCanBeDeleted()
    {
        var engine = CreateOpenUsd();
        var group = Group();
        group["usdassets"]!["textures.a.png"] = Artifact("textures/a.png", "Texture", "Opaque/1.0");
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray("textures/a.png");
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", group.ToJsonString());
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/usdassetgroups/g/usdassets/textures.a.png"), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", Group().ToJsonString());
        await Send(engine, RegistryAction.Delete, "/usdassetgroups/g/usdassets/textures.a.png");
        var result = (await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement;
        await Assert.That(result.GetProperty("usdassetscount").GetInt32()).IsEqualTo(1);
        await Send(engine, RegistryAction.Delete, "/usdassetgroups/g");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("usdassetgroupscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task RootRolesAndTheEntryPointCanMoveTogetherInOneAtomicGroupUpdate()
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var replacement = Group();
        replacement["rootlayer"] = "second.usda";
        replacement["usdassets"]!["scene.usda"]!["assetkind"] = "Reference";
        replacement["usdassets"]!["second.usda"] = Artifact("second.usda", "RootLayer", "OpenUSD/1.0");
        replacement["usdassets"]!["second.usda"]!["dependson"] = new JsonArray("scene.usda");
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", replacement.ToJsonString());

        var group = (await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement;
        await Assert.That(group.GetProperty("rootlayer").GetString()).IsEqualTo("second.usda");
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g/usdassets/scene.usda$details"))
            .Metadata!.RootElement.GetProperty("assetkind").GetString()).IsEqualTo("Reference");
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g/usdassets/second.usda$details"))
            .Metadata!.RootElement.GetProperty("assetkind").GetString()).IsEqualTo("RootLayer");
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, null)]
    [Arguments(false, "application/zip")]
    [Arguments(true, "application/zip")]
    [Arguments(false, null, "UsDz/1.0")]
    public Task UsdzWritesUseTheRecommendedMediaTypeUnlessTheCallerSuppliesOne(
        bool raw, string? contentType, string format = "USDZ/1.0") =>
        AssertOpenUsdMediaTypeAsync("assets.usdz", "Package", format, raw, contentType, contentType ?? "model/vnd.usdz+zip");

    [Test]
    [Arguments("layers/detail.usda", false, null, "model/vnd.usda")]
    [Arguments("layers/detail.USDC", true, null, "model/vnd.usdc")]
    [Arguments("https://assets.example/detail.usdc?revision=one", false, null, "model/vnd.usdc")]
    [Arguments("layers/detail.usd", true, null, "model/vnd.usd")]
    [Arguments("layers/detail", false, null, "model/vnd.usd")]
    [Arguments("layers/detail.usda", true, "application/octet-stream", "application/octet-stream")]
    [Arguments("layers/detail.usda", false, null, "model/vnd.usda", "openusd/1.0")]
    public Task UsdLayerWritesUseTheAuthoredSuffixForTheMediaTypeDefault(
        string identifier, bool raw, string? contentType, string expected, string format = "OpenUSD/1.0") =>
        AssertOpenUsdMediaTypeAsync(identifier, "SubLayer", format, raw, contentType, expected);

    private static async Task AssertOpenUsdMediaTypeAsync(
        string identifier, string kind, string format, bool raw, string? contentType, string expected)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var path = "/usdassetgroups/g/usdassets/" + OpenUsdIdentifiers.CreateSymbolicIdCandidate(identifier, 4096);
        var submitted = Artifact(identifier, kind, format);
        submitted.Remove("contenttype");
        var original = submitted["usdassetbase64"]!.GetValue<string>();
        using var bytes = new MemoryStream(Convert.FromBase64String(original));
        if (raw)
        {
            submitted.Remove("usdassetbase64");
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
            {
                Metadata = RegistryJson.Parse(submitted.ToJsonString()),
                Document = bytes,
                ContentType = contentType
            }, Writer());
        }
        else
        {
            if (contentType is not null) { submitted["contenttype"] = contentType; }
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path + "$details"))
            {
                Metadata = RegistryJson.Parse(submitted.ToJsonString()),
                ContentType = "application/json; charset=utf-8"
            }, Writer());
        }
        var metadata = await Send(engine, RegistryAction.Read, path + "/versions/1$details");
        await Assert.That(metadata.Metadata!.RootElement.GetProperty("contenttype").GetString()).IsEqualTo(expected);
        await Assert.That(metadata.Metadata.RootElement.GetProperty("format").GetString()).IsEqualTo(format);
        var document = await Send(engine, RegistryAction.Read, path + "/versions/1");
        await Assert.That(document.ContentType).IsEqualTo(expected);
        using var stored = document.Document!.OpenRead();
        using var actual = new MemoryStream();
        await stored.CopyToAsync(actual);
        await Assert.That(Convert.ToBase64String(actual.ToArray())).IsEqualTo(original);
    }

    [Test]
    [Arguments("OpenUSD/1.0", "SubLayer")]
    [Arguments("usdz/1.0", "Package")]
    [Arguments("USD-GeneratedSchema/1.0", "GeneratedSchema")]
    public async Task ReservedUsdFormatsRejectUnrelatedBytesEvenWithAdvisoryValidation(string format, string kind)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var artifact = Artifact("other", kind, format);
        artifact["usdassetbase64"] = "AP8B";
        var before = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/other$details",
            artifact.ToJsonString()), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(before);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/usdassetgroups/g/usdassets/other$details"), "not_found");
    }

    [Test]
    [Arguments("Package")]
    [Arguments("Reference")]
    [Arguments("Reference", "usdz/1.0")]
    public async Task AnEmbeddedOnlyMemberRequiresThePackageIdentifierInDependsOn(string assetKind, string format = "USDZ/1.0")
    {
        var engine = CreateOpenUsd();
        var group = Group();
        group["usdassets"]!["assets.usdz"] = Artifact("assets.usdz", assetKind, format);
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray("assets.usdz[tex/a.png]");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g", group.ToJsonString()), "invalid_attribute");
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray("assets.usdz");
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", group.ToJsonString());
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement.GetProperty("usdassetscount").GetInt32()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeclaredDependencyRequiresTheAuthoredIdentifierInTheSameGroup(bool useSymbolicId)
    {
        const string authored = "textures/a.png";
        const string symbolic = "textures.a.png";
        const string consumer = "/usdassetgroups/g";
        var persistence = new InMemoryRegistryPersistence();
        var engine = CreateOpenUsd(persistence);
        var vendor = Group();
        vendor["name"] = "vendor";
        vendor["usdassets"]![symbolic] = Artifact(authored, "Texture", "Opaque/1.0");
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/vendor", vendor.ToJsonString());

        var group = Group();
        if (useSymbolicId)
        {
            group["usdassets"]![symbolic] = Artifact(authored, "Texture", "Opaque/1.0");
        }
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray(useSymbolicId ? symbolic : authored);
        using var before = await persistence.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, consumer, group.ToJsonString()), "invalid_attribute");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await ExpectCode(() => Send(engine, RegistryAction.Read, consumer), "not_found");

        group["usdassets"]![symbolic] = Artifact(authored, "Texture", "Opaque/1.0");
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray(authored);
        await Send(engine, RegistryAction.Replace, consumer, group.ToJsonString());
        var scene = (await Send(engine, RegistryAction.Read, consumer + "/usdassets/scene.usda$details")).Metadata!.RootElement;
        await Assert.That(scene.GetProperty("dependson")[0].GetString()).IsEqualTo(authored);
    }

    [Test]
    public async Task RemovingAnArtifactCannotBreakADependencyOfARetainedVersion()
    {
        var engine = CreateOpenUsd();
        const string container = "/usdassetgroups/g";
        const string layer = container + "/usdassets/scene.usda";
        const string texture = container + "/usdassets/texture.png";
        var group = Group();
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray("texture.png", "another.png", "texture.png");
        group["usdassets"]!["texture.png"] = Artifact("texture.png", "Texture", "Opaque/1.0");
        group["usdassets"]!["another.png"] = Artifact("another.png", "Texture", "Opaque/1.0");
        await Send(engine, RegistryAction.Replace, container, group.ToJsonString());
        await Send(engine, RegistryAction.Post, layer + "$details",
            Artifact("scene.usda", "RootLayer", "OpenUSD/1.0").ToJsonString());

        var current = (await Send(engine, RegistryAction.Read, layer + "$details")).Metadata!.RootElement;
        await Assert.That(current.GetProperty("versionid").GetString()).IsEqualTo("2");
        await Assert.That(current.GetProperty("ancestorid").GetString()).IsEqualTo("1");
        await Assert.That(current.TryGetProperty("dependson", out _)).IsFalse();
        var historical = (await Send(engine, RegistryAction.Read, layer + "/versions/1$details")).Metadata!.RootElement;
        await Assert.That(historical.GetProperty("ancestorid").GetString()).IsEqualTo("1");
        await Assert.That(historical.GetProperty("isdefault").GetBoolean()).IsFalse();
        await Assert.That(historical.GetProperty("dependson").EnumerateArray().Select(static item => item.GetString())
            .SequenceEqual(["texture.png", "another.png", "texture.png"])).IsTrue();
        var before = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Delete, texture), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(before);
        var retained = (await Send(engine, RegistryAction.Read, texture + "/versions/1$details")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("assetidentifier").GetString()).IsEqualTo("texture.png");

        await Send(engine, RegistryAction.Delete, layer + "/versions/1");
        await Send(engine, RegistryAction.Delete, texture);
        await ExpectCode(() => Send(engine, RegistryAction.Read, texture + "$details"), "not_found");
    }

    [Test]
    [Arguments("assets.usdz[]")]
    [Arguments("./assets.usdz")]
    [Arguments("assets.usdz[tex/]")]
    [Arguments("assets.usdz[tex.png[image.png]]")]
    [Arguments("")]
    [Arguments("././")]
    [Arguments(".//usdassetgroups/g/usdassets/assets.usdz/versions/1")]
    public async Task MalformedDependencyDoesNotCommit(string selector)
    {
        var engine = CreateOpenUsd();
        var group = Group();
        group["usdassets"]!["assets.usdz"] = Artifact("assets.usdz", "Package", "USDZ/1.0");
        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray("assets.usdz");
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", group.ToJsonString());
        var before = (await engine.ReadEventBatchesAsync(Writer())).Count;

        group["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray(selector);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g", group.ToJsonString()),
            "invalid_attribute");

        var retained = (await Send(engine, RegistryAction.Read, "/usdassetgroups/g/usdassets/scene.usda$details")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("dependson")[0].GetString()).IsEqualTo("assets.usdz");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(before);
    }

    [Test]
    public async Task UpdatingATargetCannotInvalidateASeparateGroupsBorrowedRoot()
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/borrowed", """
            {"name":"borrowed","rootlayer":"scene.usda","usdassets":{
              "scene.usda":{"meta":{"xref":"/usdassetgroups/g/usdassets/scene.usda"}}
            }}
            """);
        var replacement = Group();
        replacement["rootlayer"] = "second.usda";
        replacement["usdassets"]!["scene.usda"]!["assetkind"] = "Reference";
        replacement["usdassets"]!["second.usda"] = Artifact("second.usda", "RootLayer", "OpenUSD/1.0");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g", replacement.ToJsonString()), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement.GetProperty("rootlayer").GetString())
            .IsEqualTo("scene.usda");
    }

    [Test]
    public async Task ReverseConstraintChecksDoNotDiscloseOrRequireReadAccessToTheReferringGroup()
    {
        var policy = new ReadPolicy();
        var engine = CreateOpenUsd(authorization: policy);
        await Seed(engine);
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/borrowed", """
            {"name":"borrowed","rootlayer":"scene.usda","usdassets":{
              "scene.usda":{"meta":{"xref":"/usdassetgroups/g/usdassets/scene.usda"}}
            }}
            """);
        policy.DenyBorrowedReads = true;
        await Send(engine, RegistryAction.Patch, "/usdassetgroups/g/usdassets/scene.usda$details", """{"description":"still valid"}""");
        var replacement = Group();
        replacement["rootlayer"] = "second.usda";
        replacement["usdassets"]!["scene.usda"]!["assetkind"] = "Reference";
        replacement["usdassets"]!["second.usda"] = Artifact("second.usda", "RootLayer", "OpenUSD/1.0");
        var error = await Assert.That(async () => await Send(engine, RegistryAction.Replace,
            "/usdassetgroups/g", replacement.ToJsonString())).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected the existing reverse constraint to reject the update.");

        await Assert.That(error.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo("/usdassetgroups/g");
        await Assert.That(error.Message.Contains("borrowed", StringComparison.Ordinal)).IsFalse();
        await Assert.That(policy.Denied).IsEqualTo(0);
    }

    [Test]
    [Arguments("missing-algorithm")]
    [Arguments("malformed")]
    [Arguments("wrong-bytes")]
    public async Task PublishedDigestDeclarationsMustMatchTheStoredDocument(string mutation)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var artifact = Artifact("empty.bin", "Texture", "Opaque/1.0");
        artifact["digest"] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        artifact["digestalg"] = "Sha256";
        if (mutation == "missing-algorithm") { artifact.Remove("digestalg"); }
        if (mutation == "malformed") { artifact["digest"] = "not-hex"; }
        if (mutation == "wrong-bytes") { artifact["usdassetbase64"] = "AQ=="; }

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/empty.bin$details",
            artifact.ToJsonString()), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement.GetProperty("usdassetscount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task AnExactZeroByteDigestIsVerifiedWithoutImplyingFormatValidity()
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var artifact = Artifact("empty.bin", "Texture", "Opaque/1.0");
        artifact["digest"] = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        artifact["digestalg"] = "Sha256";
        var result = await Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/empty.bin$details", artifact.ToJsonString());

        await Assert.That(result.Metadata!.RootElement.GetProperty("digest").GetString()).IsEqualTo("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        await Assert.That(result.Metadata.RootElement.GetProperty("formatvalidated").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task MixedOpaqueAndInspectableVersionsDoNotFabricateCrossVersionCompatibility()
    {
        var validator = new RecordingValidator();
        var engine = CreateOpenUsd(validator: validator);
        await Seed(engine);
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/texture.png$details",
            Artifact("texture.png", "Texture", "Opaque/1.0").ToJsonString());
        await Send(engine, RegistryAction.Patch, "/usdassetgroups/g/usdassets/texture.png/meta", """{"compatibility":"backward"}""");
        validator.Calls = 0;
        validator.FormatsSeen.Clear();
        var next = Artifact("texture.png", "Texture", "ImageTest/1.0");
        var result = await Send(engine, RegistryAction.Post, "/usdassetgroups/g/usdassets/texture.png$details", next.ToJsonString());

        await Assert.That(validator.Calls).IsEqualTo(1);
        await Assert.That(string.Join(",", validator.FormatsSeen)).IsEqualTo("ImageTest/1.0");
        await Assert.That(result.Metadata!.RootElement.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        var old = (await Send(engine, RegistryAction.Read, "/usdassetgroups/g/usdassets/texture.png/versions/1$details")).Metadata!.RootElement;
        await Assert.That(old.GetProperty("formatvalidated").GetBoolean()).IsFalse();
        await Assert.That(old.GetProperty("compatibilityvalidated").GetBoolean()).IsFalse();
        await Assert.That(old.GetProperty("compatibilityvalidatedreason").GetString()).Contains("opaque OpenUSD artifact");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncompatibleDependencyChangeRequiresAnExplicitNewResource(bool explicitVersion)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = CreateOpenUsd(persistence, new RecordingValidator { RejectDependencyChanges = true });
        await Seed(engine);
        const string collection = "/usdassetgroups/g/usdassets/";
        var original = Artifact("layer.usda", "Reference", "OpenUSD/1.0");
        await Send(engine, RegistryAction.Replace, collection + "layer.usda$details", original.ToJsonString());
        await Send(engine, RegistryAction.Patch, collection + "layer.usda/meta", """{"compatibility":"backward"}""");
        await Send(engine, RegistryAction.Replace, collection + "texture.png$details",
            Artifact("texture.png", "Texture", "Opaque/1.0").ToJsonString());
        var changed = Artifact("layer.usda", "Reference", "OpenUSD/1.0");
        changed["dependson"] = new JsonArray("texture.png");

        using var before = await persistence.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, explicitVersion ? RegistryAction.Replace : RegistryAction.Post,
            collection + (explicitVersion ? "layer.usda/versions/2$details" : "layer.usda$details"), changed.ToJsonString()),
            "compatibility_violation");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var kept = (await Send(engine, RegistryAction.Read, collection + "layer.usda$details")).Metadata!.RootElement;
        await Assert.That(kept.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(kept.TryGetProperty("dependson", out _)).IsFalse();
        await ExpectCode(() => Send(engine, RegistryAction.Read, collection + "layer.usda/versions/2$details"), "not_found");

        changed["assetidentifier"] = "replacement.usda";
        changed["name"] = "replacement.usda";
        var created = (await Send(engine, RegistryAction.Replace, collection + "replacement.usda$details",
            changed.ToJsonString())).Metadata!.RootElement;
        await Assert.That(created.GetProperty("usdassetid").GetString()).IsEqualTo("replacement.usda");
        await Assert.That(created.GetProperty("dependson")[0].GetString()).IsEqualTo("texture.png");
    }

    [Test]
    public async Task DelegatingARegistryArtifactPreservesTheAuthoredIdentifierAndSceneBytes()
    {
        const string identifier = "assets/turbine.usda";
        const string assetPath = "/usdassetgroups/g/usdassets/assets.turbine.usda";
        const string vendorUri = "https://documents.example/vendor" + assetPath + "/versions/1";
        const string scene = """
            #usda 1.0
            (subLayers = [@assets/turbine.usda@])
            """;
        const string turbine = """
            #usda 1.0
            def Xform "Turbine" {}
            """;
        var vendor = Registry("vendor", "https://documents.example/vendor");
        var integrator = Registry("integrator", "https://registry.example/integrator");
        var vendorGroup = Group();
        var vendorAsset = Artifact(identifier, "SubLayer", "OpenUSD/1.0");
        vendorAsset["usdassetbase64"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(turbine));
        vendorGroup["usdassets"]!["assets.turbine.usda"] = vendorAsset;
        await Send(vendor, RegistryAction.Replace, "/usdassetgroups/g", vendorGroup.ToJsonString());

        var localGroup = Group();
        localGroup["usdassets"]!["scene.usda"]!["dependson"] = new JsonArray(identifier);
        localGroup["usdassets"]!["scene.usda"]!["usdassetbase64"] =
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(scene));
        var delegated = Artifact(identifier, "SubLayer", "OpenUSD/1.0");
        delegated.Remove("usdassetbase64");
        delegated["usdasseturl"] = vendorUri;
        localGroup["usdassets"]!["assets.turbine.usda"] = delegated;
        await Send(integrator, RegistryAction.Replace, "/usdassetgroups/g", localGroup.ToJsonString());

        var remote = (await Send(vendor, RegistryAction.Read, assetPath + "/versions/1$details")).Metadata!.RootElement;
        var local = (await Send(integrator, RegistryAction.Read, assetPath + "$details")).Metadata!.RootElement;
        await Assert.That(remote.GetProperty("self").GetString()).IsEqualTo(vendorUri + "$details");
        await Assert.That(remote.GetProperty("assetidentifier").GetString()).IsEqualTo(identifier);
        await Assert.That(local.GetProperty("assetidentifier").GetString()).IsEqualTo(identifier);
        await Assert.That(local.GetProperty("usdasseturl").GetString()).IsEqualTo(vendorUri);
        var redirect = await Send(integrator, RegistryAction.Read, assetPath);
        await Assert.That(redirect.AuthoredDocumentRedirect).IsEqualTo(vendorUri);
        var vendorResult = await Send(vendor, RegistryAction.Read, assetPath + "/versions/1");
        using var turbineBytes = vendorResult.Document!.OpenRead();
        using var turbineText = new StreamReader(turbineBytes);
        await Assert.That(await turbineText.ReadToEndAsync()).IsEqualTo(turbine);
        var sceneResult = await Send(integrator, RegistryAction.Read, "/usdassetgroups/g/usdassets/scene.usda");
        using var sceneBytes = sceneResult.Document!.OpenRead();
        using var text = new StreamReader(sceneBytes);
        await Assert.That(await text.ReadToEndAsync()).IsEqualTo(scene);

        static RegistryEngine Registry(string id, string root) => new(new()
        {
            RegistryId = id,
            PublicRoot = new Uri(root),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.OpenUsd),
            DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
    }

    [Test]
    public async Task SimilarCustomModelsDoNotInheritOpenUsdRestrictionsOrBypassTheirValidators()
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "ordinary",
            PublicRoot = new Uri("https://registry.example/ordinary"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"usdassetgroups":{"singular":"usdassetgroup","resources":{
                  "usdassets":{"singular":"usdasset","validateformat":true,"attributes":{"*":{"type":"any"}}}
                }}}}
                """)),
            ResourceValidator = new RecordingValidator(),
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/arbitrary$details",
            """{"format":"Opaque/1.0"}"""), "format_violation");
    }

    [Test]
    public async Task UnreadableGraphMembersPreventPublicationWithoutRevealingTheirContents()
    {
        var persistence = new InMemoryRegistryPersistence();
        var policy = new ReadPolicy();
        var engine = CreateOpenUsd(persistence, authorization: policy);
        await Seed(engine);
        using var before = await persistence.ReadSnapshotAsync();
        policy.DenyVersionReads = true;

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/usdassetgroups/g/usdassets/texture.png$details",
            Artifact("texture.png", "Texture", "Opaque/1.0").ToJsonString()), "forbidden");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(policy.Denied).IsGreaterThan(0);
        policy.DenyVersionReads = false;
        await Assert.That((await Send(engine, RegistryAction.Read, "/usdassetgroups/g")).Metadata!.RootElement.GetProperty("usdassetscount").GetInt32()).IsEqualTo(1);
    }

    [Test]
    public async Task DeletingTheEntireGroupDoesNotRequireReadingItsAlreadyRemovedDomainGraph()
    {
        var policy = new ReadPolicy();
        var engine = CreateOpenUsd(authorization: policy);
        await Seed(engine);
        policy.DenyAllReads = true;
        await Send(engine, RegistryAction.Delete, "/usdassetgroups/g");
        await Assert.That(policy.Denied).IsEqualTo(0);
        policy.DenyAllReads = false;
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("usdassetgroupscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments("root")]
    [Arguments("root-attribute")]
    [Arguments("manifest-format")]
    [Arguments("schema-format")]
    [Arguments("manifest-name")]
    [Arguments("manifest-name-case")]
    [Arguments("manifest-first-plugin")]
    [Arguments("manifest-second-plugin")]
    [Arguments("manifest-includes")]
    [Arguments("manifest-code")]
    [Arguments("schema-identifier")]
    [Arguments("group-id")]
    public async Task PluginGroupsEnforceTheirDistinctRolesAndDeclaredPluginName(string mutation)
    {
        var engine = CreateOpenUsd();
        var group = Plugin();
        if (mutation == "root") { group["usdassets"]!["generatedSchema.usda"]!["assetkind"] = "RootLayer"; }
        if (mutation == "root-attribute") { group["rootlayer"] = "generatedSchema.usda"; }
        if (mutation == "manifest-format") { group["usdassets"]!["plugInfo.json"]!["format"] = "OpenUSD/1.0"; }
        if (mutation == "schema-format") { group["usdassets"]!["generatedSchema.usda"]!["format"] = "OpenUSD/1.0"; }
        if (mutation == "schema-identifier")
        {
            group["usdassets"]!.AsObject().Remove("generatedSchema.usda");
            group["usdassets"]!["custom.usda"] = Artifact("custom.usda", "GeneratedSchema", "USD-GeneratedSchema/1.0");
        }
        var manifest = mutation switch
        {
            "manifest-name" => """{"Plugins":[{"Name":"Other"}]}""",
            "manifest-name-case" => """{"Plugins":[{"Name":"vendor"}]}""",
            "manifest-first-plugin" => """{"Plugins":[{"Name":"Other"},{"Name":"Vendor"}]}""",
            "manifest-second-plugin" => """{"Plugins":[{"Name":"Vendor"},{"Name":"Other"}]}""",
            "manifest-includes" => """{"Plugins":[{"Name":"Vendor"}],"Includes":["other.json"]}""",
            "manifest-code" => """{"Name":"Vendor","Type":"library"}""",
            _ => null
        };
        if (manifest is not null)
        {
            group["usdassets"]!["plugInfo.json"]!["usdassetbase64"] =
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(manifest));
        }

        var path = mutation == "group-id" ? "/usdschemaplugingroups/Other" : "/usdschemaplugingroups/Vendor";
        var failure = await Assert.That(async () =>
            await Send(engine, RegistryAction.Replace, path, group.ToJsonString()))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        if (mutation == "root-attribute")
        {
            await Assert.That(failure.Diagnostic.Message).Contains("Schema Plugin Groups do not define a root layer.");
        }
        await ExpectCode(() => Send(engine, RegistryAction.Read, path), "not_found");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task PluginNameCanComeFromASingleTopLevelDeclaration()
    {
        var engine = CreateOpenUsd();
        var group = Plugin();
        group["usdassets"]!["plugInfo.json"]!["usdassetbase64"] =
            Convert.ToBase64String("""{"Name":"Vendor","Type":"resource"}"""u8);
        await Send(engine, RegistryAction.Replace, "/usdschemaplugingroups/Vendor", group.ToJsonString());
        var actual = await Send(engine, RegistryAction.Read, "/usdschemaplugingroups/Vendor");
        await Assert.That(actual.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("Vendor");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnknownOpenUsdExtensionsSurviveReopeningTheRegistry(bool plugin)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = CreateOpenUsd(persistence);
        var group = plugin ? Plugin() : Group();
        var path = plugin ? "/usdschemaplugingroups/Vendor" : "/usdassetgroups/g";
        var asset = plugin ? "generatedSchema.usda" : "scene.usda";
        const string extension = "vendorhints";
        group[extension] = JsonNode.Parse("""{"revision":7,"values":[true,"vendor"]}""");
        group["usdassets"]![asset]![extension] = JsonNode.Parse("""{"object":{"value":null},"text":"Preserve Case"}""");
        await Send(engine, RegistryAction.Replace, path, group.ToJsonString());

        var reopened = CreateOpenUsd(persistence);
        var storedGroup = (await Send(reopened, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty(extension);
        var storedVersion = (await Send(reopened, RegistryAction.Read, $"{path}/usdassets/{asset}/versions/1$details"))
            .Metadata!.RootElement.GetProperty(extension);
        await Assert.That(storedGroup.GetProperty("revision").GetInt32()).IsEqualTo(7);
        await Assert.That(storedGroup.GetProperty("values")[0].GetBoolean()).IsTrue();
        await Assert.That(storedGroup.GetProperty("values")[1].GetString()).IsEqualTo("vendor");
        await Assert.That(storedVersion.GetProperty("object").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(storedVersion.GetProperty("text").GetString()).IsEqualTo("Preserve Case");
    }

    [Test]
    [Arguments("plugInfo.json")]
    [Arguments("generatedSchema.usda")]
    public async Task PluginRulesApplyToNondefaultVersionsWithoutChangingTheCurrentArtifact(string file)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateOpenUsd(store);
        const string group = "/usdschemaplugingroups/Vendor";
        var plugin = Plugin();
        await Send(engine, RegistryAction.Replace, group, plugin.ToJsonString());
        var path = group + "/usdassets/" + file;
        var artifact = plugin["usdassets"]![file]!;
        await Send(engine, RegistryAction.Post, path + "$details", artifact.ToJsonString());
        var original = (await Send(engine, RegistryAction.Read, path + "/versions/1$details")).Metadata!;
        await Assert.That(original.RootElement.GetProperty("isdefault").GetBoolean()).IsFalse();
        if (file == "plugInfo.json")
        {
            artifact["usdassetbase64"] = Convert.ToBase64String("""{"Plugins":[{"Name":"Other","Type":"resource"}]}"""u8);
        }
        else
        {
            artifact["assetkind"] = "RootLayer";
        }
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path + "/versions/1$details", artifact.ToJsonString()),
            "invalid_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var current = (await Send(engine, RegistryAction.Read, path + "$details")).Metadata!.RootElement;
        await Assert.That(current.GetProperty("versionid").GetString()).IsEqualTo("2");
        if (file == "plugInfo.json")
        {
            plugin["name"] = "Other";
            var renamed = await Send(engine, RegistryAction.Replace, "/usdschemaplugingroups/Other", plugin.ToJsonString());
            await Assert.That(renamed.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("Other");
        }
    }

    [Test]
    public async Task ManifestOnlyPluginCanBeStagedBeforeAddingItsGeneratedSchema()
    {
        var engine = CreateOpenUsd();
        const string group = "/usdschemaplugingroups/Vendor";
        var plugin = Plugin();
        var artifacts = plugin["usdassets"]!.AsObject();
        var schema = artifacts["generatedSchema.usda"]!.ToJsonString();
        artifacts.Remove("generatedSchema.usda");
        await Send(engine, RegistryAction.Replace, group, plugin.ToJsonString());
        var staged = await Send(engine, RegistryAction.Read, group);
        await Assert.That(staged.Metadata!.RootElement.GetProperty("usdassetscount").GetInt32()).IsEqualTo(1);
        await Send(engine, RegistryAction.Replace, group + "/usdassets/generatedSchema.usda$details", schema);
        var completed = await Send(engine, RegistryAction.Read, group);
        await Assert.That(completed.Metadata!.RootElement.GetProperty("usdassetscount").GetInt32()).IsEqualTo(2);
    }

    [Test]
    public async Task AValidPluginRetainsExactManifestIdentityAndBothArtifactRoles()
    {
        var engine = CreateOpenUsd();
        const string group = "/usdschemaplugingroups/Vendor";
        await Send(engine, RegistryAction.Replace, group, Plugin().ToJsonString());
        var result = (await Send(engine, RegistryAction.Read, group)).Metadata!.RootElement;
        await Assert.That(result.GetProperty("name").GetString()).IsEqualTo("Vendor");
        await Assert.That(result.GetProperty("usdassetscount").GetInt32()).IsEqualTo(2);
        await Assert.That(result.TryGetProperty("rootlayer", out _)).IsFalse();
        foreach (var (identifier, kind, format) in new[]
        {
            ("plugInfo.json", "SchemaPlugin", "USD-PlugInfo/1.0"),
            ("generatedSchema.usda", "GeneratedSchema", "USD-GeneratedSchema/1.0")
        })
        {
            var artifact = (await Send(engine, RegistryAction.Read, $"{group}/usdassets/{identifier}$details"))
                .Metadata!.RootElement;
            await Assert.That(artifact.GetProperty("assetkind").GetString()).IsEqualTo(kind);
            await Assert.That(artifact.GetProperty("format").GetString()).IsEqualTo(format);
        }
    }

    [Test]
    [Arguments("generatedSchema.usda", "GeneratedSchema", "usd-generatedschema/1.0")]
    [Arguments("plugInfo.json", "SchemaPlugin", "usd-pluginfo/1.0")]
    public async Task PluginArtifactsRequireTheirOwnFormatsEvenWhenStoredInAnAssetContainer(
        string identifier, string kind, string format)
    {
        var engine = CreateOpenUsd();
        await Seed(engine);
        var path = "/usdassetgroups/g/usdassets/" + identifier;
        var mislabeled = Artifact(identifier, kind, "OpenUSD/1.0");
        var before = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path + "$details", mislabeled.ToJsonString()),
            "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(before);
        await ExpectCode(() => Send(engine, RegistryAction.Read, path + "$details"), "not_found");

        mislabeled["format"] = format;
        await Send(engine, RegistryAction.Replace, path + "$details", mislabeled.ToJsonString());
        var version = (await Send(engine, RegistryAction.Read, path + "/versions/1$details")).Metadata!.RootElement;
        await Assert.That(version.GetProperty("format").GetString()).IsEqualTo(format);
        await Assert.That(version.GetProperty("assetkind").GetString()).IsEqualTo(kind);
    }

    [Test]
    public async Task PluginGroupsCanAliasTheSameResourceTypeDeclaredInAnAssetContainer()
    {
        var engine = CreateOpenUsd();
        var container = Group();
        var manifest = Artifact("plugInfo.json", "SchemaPlugin", "USD-PlugInfo/1.0");
        const string document = """{"Plugins":[{"Name":"Vendor","Type":"resource"}]}""";
        manifest["usdassetbase64"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(document));
        container["usdassets"]!["plugInfo.json"] = manifest;
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", container.ToJsonString());
        var plugin = Plugin();
        plugin["usdassets"]!["plugInfo.json"] = JsonNode.Parse("""
            {"meta":{"xref":"/usdassetgroups/g/usdassets/plugInfo.json"}}
            """);
        await Send(engine, RegistryAction.Replace, "/usdschemaplugingroups/Vendor", plugin.ToJsonString());

        var metadata = (await Send(engine, RegistryAction.Read, "/usdschemaplugingroups/Vendor/usdassets/plugInfo.json$details"))
            .Metadata!.RootElement;
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo("/usdschemaplugingroups/Vendor/usdassets/plugInfo.json");
        await Assert.That(metadata.GetProperty("assetidentifier").GetString()).IsEqualTo("plugInfo.json");
        var result = await Send(engine, RegistryAction.Read, "/usdschemaplugingroups/Vendor/usdassets/plugInfo.json");
        using var stream = result.Document!.OpenRead();
        using var reader = new StreamReader(stream);
        await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(document);
    }

    internal static JsonObject Artifact(string identifier, string kind, string format) => new()
    {
        ["name"] = identifier,
        ["assetidentifier"] = identifier,
        ["assetkind"] = kind,
        ["format"] = format,
        ["contenttype"] = "application/octet-stream",
        ["usdassetbase64"] = format.ToUpperInvariant() switch
        {
            "OPENUSD/1.0" => Convert.ToBase64String("#usda 1.0\n"u8),
            "USD-GENERATEDSCHEMA/1.0" => Convert.ToBase64String("#usda 1.0\nclass \"Vendor\" {}\n"u8),
            "USD-PLUGINFO/1.0" => Convert.ToBase64String("""{"Name":"Vendor","Type":"resource"}"""u8),
            // Empty scene.usda packaged and reopened by OpenUSD 26.05.
            "USDZ/1.0" => "UEsDBAoAAAAAALNen13vqIYxCwAAAAsAAAAKABgAc2NlbmUudXNkYYYZFAAAAAAAAAAAAAAAAAAAAAAAAAAAACN1c2RhIDEuMAoKUEsBAgAACgAAAAAAs16fXe+ohjELAAAACwAAAAoAGAAAAAAAAAAAAAAAAAAAAHNjZW5lLnVzZGGGGRQAAAAAAAAAAAAAAAAAAAAAAAAAAABQSwUGAAAAAAEAAQBQAAAASwAAAAAA",
            _ => ""
        },
    };

    internal static JsonObject Group() => new()
    {
        ["name"] = "g",
        ["rootlayer"] = "scene.usda",
        ["usdassets"] = new JsonObject { ["scene.usda"] = Artifact("scene.usda", "RootLayer", "OpenUSD/1.0") },
    };

    private static JsonObject Plugin()
    {
        var manifest = Artifact("plugInfo.json", "SchemaPlugin", "USD-PlugInfo/1.0");
        manifest["usdassetbase64"] = Convert.ToBase64String("""{"Plugins":[{"Name":"Vendor","Type":"resource"}]}"""u8);
        return new()
        {
            ["name"] = "Vendor",
            ["usdassets"] = new JsonObject
            {
                ["plugInfo.json"] = manifest,
                ["generatedSchema.usda"] = Artifact("generatedSchema.usda", "GeneratedSchema", "USD-GeneratedSchema/1.0"),
            },
        };
    }

    internal static async Task Seed(RegistryEngine engine) =>
        await Send(engine, RegistryAction.Replace, "/usdassetgroups/g", Group().ToJsonString());

    internal static RegistryEngine CreateOpenUsd(InMemoryRegistryPersistence? persistence = null,
        IRegistryResourceValidator? validator = null, IRegistryAuthorizationPolicy? authorization = null) => new(new()
        {
            RegistryId = "openusd-host",
            PublicRoot = new Uri("https://registry.example/openusd"),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.OpenUsd),
            ResourceValidator = validator,
        }, persistence ?? new InMemoryRegistryPersistence(), authorization ?? new PermitPolicy());

    private sealed class RecordingValidator : IRegistryResourceValidator
    {
        internal int Calls { get; set; }
        internal bool RejectDependencyChanges { get; init; }
        internal List<string> FormatsSeen { get; } = [];
        public IReadOnlyList<string> Formats => ["OpenUSD/1.0", "Opaque/1.0", "ImageTest/1.0"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["ImageTest/1.0"] = new[] { "backward" },
                ["OpenUSD/1.0"] = new[] { "backward" }
            };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            var dependencyChange = RejectDependencyChanges && context.Versions.Count > 1 &&
                context.Versions.Any(static version => version.Metadata.RootElement.TryGetProperty("dependson", out _)) &&
                context.Versions.Any(static version => !version.Metadata.RootElement.TryGetProperty("dependson", out _));
            var result = new Dictionary<string, RegistryVersionValidation>(StringComparer.Ordinal);
            foreach (var version in context.Versions)
            {
                var format = version.Metadata.RootElement.GetProperty("format").GetString()!;
                FormatsSeen.Add(format);
                result.Add(version.VersionId, new(format == "Opaque/1.0" ? RegistryValidationStatus.Invalid : RegistryValidationStatus.Valid,
                    dependencyChange ? RegistryValidationStatus.Invalid : RegistryValidationStatus.Valid));
            }
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(result);
        }
    }

    private sealed class ReadPolicy : IRegistryAuthorizationPolicy
    {
        internal bool DenyVersionReads { get; set; }
        internal bool DenyAllReads { get; set; }
        internal bool DenyBorrowedReads { get; set; }
        internal int Denied { get; private set; }

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default)
        {
            var denied = access == RegistryAccess.Read && (DenyAllReads || DenyVersionReads && path.Kind == RegistryPathKind.Version ||
                DenyBorrowedReads && path.EscapedPath.StartsWith("/usdassetgroups/borrowed", StringComparison.Ordinal));
            if (denied) { Denied++; }
            return ValueTask.FromResult(!denied);
        }
    }
}
