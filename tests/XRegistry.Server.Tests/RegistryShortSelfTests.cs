// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;
using static XRegistry.Server.Tests.RegistryCapabilityTests;

namespace XRegistry.Server.Tests;

public class RegistryShortSelfTests
{
    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("meta")]
    [Arguments("version")]
    public async Task DisabledShortSelfCannotBeRedeclaredAsAnExtension(string plane)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store);
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(capabilities.GetProperty("shortself").GetBoolean()).IsFalse();
        var beforeSource = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        long beforeGeneration;
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            beforeGeneration = snapshot.Generation;
        }
        var beforeEvents = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var source = JsonNode.Parse(Model)!.AsObject();
        var group = source["groups"]!["teams"]!.AsObject();
        var resource = group["resources"]!["notes"]!.AsObject();
        var target = plane switch
        {
            "registry" => source,
            "group" => group,
            _ => resource
        };
        var member = plane switch
        {
            "resource" => "resourceattributes",
            "meta" => "metaattributes",
            _ => "attributes"
        };
        target[member] = new JsonObject { ["shortself"] = "string" };

        var failure = await Assert.That(async () =>
            await Send(engine, RegistryAction.Replace, "/modelsource", source.ToJsonString()))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected the model update to fail.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("model_error");
        var cause = failure.InnerException as RegistryException
            ?? throw new InvalidOperationException("Expected a model compilation error.");
        var expectedPath = plane switch
        {
            "registry" => "/attributes/shortself",
            "group" => "/groups/teams/attributes/shortself",
            "resource" => "/groups/teams/resources/notes/resourceattributes/shortself",
            "meta" => "/groups/teams/resources/notes/metaattributes/shortself",
            _ => "/groups/teams/resources/notes/attributes/shortself"
        };
        await Assert.That(cause.Diagnostic.Code).IsEqualTo("model_error");
        await Assert.That(cause.Diagnostic.Path).IsEqualTo(expectedPath);

        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(beforeGeneration);
        }
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeEvents);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(beforeSource);

        target[member]!["shortself"] = "url";
        if (plane == "registry")
        {
            target[member]!["customshort"] = "string";
        }
        else
        {
            source["attributes"] = new JsonObject { ["customshort"] = "string" };
        }
        await Send(engine, RegistryAction.Replace, "/modelsource", source.ToJsonString());
        await Send(engine, RegistryAction.Patch, "/", """{"customshort":"accepted"}""");
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("customshort").GetString()).IsEqualTo("accepted");
        await Assert.That(root.TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DisabledShortSelfIsNotStoredAsAWildcardExtension(bool previouslyEnabled)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"attributes":{"*":{"type":"any"}},"groups":{"teams":{"singular":"team",
              "attributes":{"*":{"type":"any"}},"resources":{"notes":{"singular":"note","hasdocument":false,
                "attributes":{"*":{"type":"any"}},"metaattributes":{"*":{"type":"any"}}}}}}}
            """));
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store, model);
        if (previouslyEnabled)
        {
            await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
            await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":false}""");
        }
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("shortself").GetBoolean()).IsFalse();

        await Send(engine, RegistryAction.Patch, "/",
            """{"shortself":"https://attacker.example/root","marker":"root"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g",
            """{"shortself":"https://attacker.example/group","marker":"group"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n",
            """{"shortself":"https://attacker.example/resource","marker":"resource"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta",
            """{"shortself":"https://attacker.example/meta","marker":"meta"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/versions/1",
            """{"shortself":"https://attacker.example/version","marker":"version"}""");

        foreach (var (path, marker) in new[]
        {
            ("/", "root"),
            ("/teams/g", "group"),
            ("/teams/g/notes/n", "version"),
            ("/teams/g/notes/n/meta", "meta"),
            ("/teams/g/notes/n/versions/1", "version")
        })
        {
            var entity = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
            await Assert.That(entity.TryGetProperty("shortself", out _)).IsFalse();
            await Assert.That(entity.GetProperty("marker").GetString()).IsEqualTo(marker);
        }
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            foreach (var key in new[] { "/", "/teams/g", "/teams/g/notes/n", "/teams/g/notes/n/versions/1" })
            {
                var attributes = snapshot.Find(key)!.Metadata.RootElement.GetProperty("attributes");
                await Assert.That(attributes.TryGetProperty("shortself", out _)).IsFalse();
            }
        }

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        foreach (var path in new[] { "/", "/teams/g", "/teams/g/notes/n", "/teams/g/notes/n/meta", "/teams/g/notes/n/versions/1" })
        {
            var shortSelf = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty("shortself").GetString()!;
            await Assert.That(shortSelf.StartsWith("https://registry.example/catalog/~/", StringComparison.Ordinal)).IsTrue();
        }
    }

    [Test]
    [Arguments("/teams/g")]
    [Arguments("/teams/g/notes/n")]
    public async Task GroupAndResourceShortLinksIdentifyTheirOwnEntitiesAndIgnoreInput(string path)
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Replace, path, """{"shortself":"https://ignored.invalid/initial"}""");
        var disabled = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(disabled.TryGetProperty("shortself", out _)).IsFalse();

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var original = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty("shortself").GetString()!;
        await Send(engine, RegistryAction.Patch, path, """{"shortself":"https://ignored.invalid/replacement","name":"updated"}""");
        var updated = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(updated.GetProperty("shortself").GetString()).IsEqualTo(original);
        await Assert.That(updated.GetProperty("name").GetString()).IsEqualTo("updated");
        var resolved = await engine.ResolvePathAsync(RegistryAction.Read,
            new Uri(original).AbsolutePath["/catalog".Length..], Writer());
        await Assert.That(resolved.ToXid()).IsEqualTo(path);
    }

    [Test]
    public async Task ReadonlyShortSelfCannotBeOverriddenByResourceOrMetaUpdates()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var created = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"before"}""");
        var shortSelf = created.Metadata!.RootElement.GetProperty("shortself").GetString();
        var metadata = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        var metaShortSelf = metadata.GetProperty("shortself").GetString()!;
        await Assert.That(metaShortSelf).IsNotEqualTo(shortSelf);
        var resolved = await engine.ResolvePathAsync(RegistryAction.Read,
            new Uri(metaShortSelf).AbsolutePath["/catalog".Length..], Writer());
        await Assert.That(resolved.ToXid()).IsEqualTo("/teams/g/notes/n/meta");

        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n",
            """{"shortself":"https://attacker.example/forged","name":"updated"}""");
        var afterResourceUpdate = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement;
        var epoch = afterResourceUpdate.GetProperty("epoch").GetUInt64();
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta",
            """{"shortself":"https://attacker.example/forged"}""");

        var resource = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement;
        var updatedMeta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(resource.GetProperty("shortself").GetString()).IsEqualTo(shortSelf);
        await Assert.That(updatedMeta.GetProperty("shortself").GetString()).IsEqualTo(metaShortSelf);
        await Assert.That(resource.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(resource.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch);

        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":false}""");
        var disabledMeta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/n/meta")).Metadata!.RootElement;
        await Assert.That(disabledMeta.TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    public async Task ShortSelfIsStableAcrossDisableEnableAndFrozenRestart()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"kept"}""");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var first = await Send(engine, RegistryAction.Read, "/teams/g/notes/n");
        var shortUrl = first.Metadata!.RootElement.GetProperty("shortself").GetString()!;
        await Assert.That(shortUrl.StartsWith("https://registry.example/catalog/~/", StringComparison.Ordinal)).IsTrue();
        await Assert.That(shortUrl.Contains('$', StringComparison.Ordinal)).IsFalse();
        var path = await engine.ResolvePathAsync(RegistryAction.Read, new Uri(shortUrl).AbsolutePath["/catalog".Length..], Writer());
        await Assert.That(path.ToXid()).IsEqualTo("/teams/g/notes/n");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":false}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement.TryGetProperty("shortself", out _)).IsFalse();
        var restarted = MutableEngine(store);
        await Send(restarted, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement.GetProperty("shortself").GetString()).IsEqualTo(shortUrl);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/teams/g/notes/n", null,
            new KeyValuePair<string, string?>("doc", null))).Metadata!.RootElement.TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    public async Task ShortSelfCoversEntityPlanesWithoutRewritingDomainUrlsOrDocuments()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f$details", """
            {"documentation":"https://registry.example/catalog/teams/g/files/f",
             "file":{"shortself":"domain value","url":"https://registry.example/catalog/teams/g/files/f"}}
            """);
        const string versionPath = "/teams/g/files/f/versions/1";
        var disabledVersion = (await Send(engine, RegistryAction.Read, versionPath + "$details")).Metadata!.RootElement;
        await Assert.That(disabledVersion.TryGetProperty("shortself", out _)).IsFalse();
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/files/f$details")).Metadata!.RootElement.GetProperty("epoch").GetInt32();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var urls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in new[] { "/", "/teams/g", "/teams/g/files/f$details", "/teams/g/files/f/meta", "/teams/g/files/f/versions/1$details" })
        {
            var entity = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
            var shortUrl = entity.GetProperty("shortself").GetString()!;
            await Assert.That(urls.Add(shortUrl)).IsTrue();
            await Assert.That(shortUrl.Contains('$', StringComparison.Ordinal)).IsFalse();
            if (path is "/teams/g/files/f$details" or "/teams/g/files/f/versions/1$details")
            {
                await Assert.That(shortUrl.Length)
                    .IsLessThan(entity.GetProperty("self").GetString()!.Length);
            }
        }

        var result = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null, new KeyValuePair<string, string?>("inline", "file,meta"));
        await Assert.That(result.Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(before);
        await Assert.That(result.Metadata.RootElement.GetProperty("documentation").GetString()).IsEqualTo("https://registry.example/catalog/teams/g/files/f");
        await Assert.That(result.Metadata.RootElement.GetProperty("file").GetProperty("shortself").GetString()).IsEqualTo("domain value");
        await Assert.That(result.Metadata.RootElement.GetProperty("file").GetProperty("url").GetString()).IsEqualTo("https://registry.example/catalog/teams/g/files/f");
        var document = await Send(engine, RegistryAction.Read, "/teams/g/files/f", null, new("doc", null), new("inline", "*"));
        await Assert.That(document.Metadata!.RootElement.TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(document.Metadata.RootElement.GetProperty("meta").TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(document.Metadata.RootElement.GetProperty("versions").GetProperty("1").TryGetProperty("shortself", out _)).IsFalse();
        await Assert.That(document.Metadata.RootElement.GetProperty("versions").GetProperty("1").GetProperty("file").GetProperty("shortself").GetString()).IsEqualTo("domain value");

        var shortVersion = (await Send(engine, RegistryAction.Read, versionPath + "$details"))
            .Metadata!.RootElement.GetProperty("shortself").GetString()!;
        var resolved = await engine.ResolvePathAsync(RegistryAction.Read,
            new Uri(shortVersion).AbsolutePath["/catalog".Length..], Writer());
        await Assert.That(resolved.ToXid()).IsEqualTo(versionPath);
        var patched = await Send(engine, RegistryAction.Patch, versionPath + "$details",
            """{"shortself":{},"description":"accepted Version update"}""");
        await Assert.That(patched.Metadata!.RootElement.GetProperty("description").GetString())
            .IsEqualTo("accepted Version update");
        await Assert.That(patched.Metadata.RootElement.GetProperty("shortself").GetString()).IsEqualTo(shortVersion);
    }

    [Test]
    public async Task ShortNavigationRetainsLocalAliasIdentityAndDeletedAliasesDoNotRebind()
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", """{"name":"target name"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/alias", """{"meta":{"xref":"/teams/g/notes/target"}}""");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var source = (await Send(engine, RegistryAction.Read, "/teams/g/notes/alias")).Metadata!.RootElement.GetProperty("shortself").GetString()!;
        var target = (await Send(engine, RegistryAction.Read, "/teams/g/notes/target")).Metadata!.RootElement.GetProperty("shortself").GetString();
        await Assert.That(source == target).IsFalse();
        var versionPath = await engine.ResolvePathAsync(RegistryAction.Read, new Uri(source).AbsolutePath["/catalog".Length..] + "/versions/1$details", Writer());
        var version = await engine.ExecuteAsync(new(RegistryAction.Read, versionPath), Writer());
        await Assert.That(version.Metadata!.RootElement.GetProperty("noteid").GetString()).IsEqualTo("alias");
        await Assert.That(version.Metadata.RootElement.GetProperty("name").GetString()).IsEqualTo("target name");
        await Assert.That(version.Metadata.RootElement.GetProperty("shortself").GetString()).IsEqualTo(source + "/versions/1");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/alias");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/alias", "{}");
        await Assert.That(async () => await engine.ResolvePathAsync(RegistryAction.Read,
            new Uri(source).AbsolutePath["/catalog".Length..], Writer())).Throws<RegistryException>();
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/alias")).Metadata!.RootElement.GetProperty("shortself").GetString() == source).IsFalse();
    }

    [Test]
    public async Task ShortRepresentationChangesInvalidateFrozenPagesInsteadOfLeakingAnOldVariant()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MutableEngine(store);
        await Send(engine, RegistryAction.Post, "/teams", """{"a":{},"b":{}}""");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");
        var first = await Send(engine, RegistryAction.Read, "/teams", null, new KeyValuePair<string, string?>("limit", "1"));
        await Assert.That(first.Metadata!.RootElement.GetProperty("a").TryGetProperty("shortself", out _)).IsTrue();
        var other = MutableEngine(store);
        await Send(other, RegistryAction.Patch, "/capabilities", """{"shortself":false}""");
        await ExpectCode(() => RegistryPaginationQueryTests.Follow(engine,
            first.Page!.Links.Single(static link => link.Relation == "next").Target), "bad_cursor");
        var current = await Send(engine, RegistryAction.Read, "/teams");
        await Assert.That(current.Metadata!.RootElement.GetProperty("a").TryGetProperty("shortself", out _)).IsFalse();
    }

    [Test]
    public async Task ShortMappingQuotaFailureDoesNotPublishCapabilitiesOrPartialAliases()
    {
        var store = new InMemoryRegistryPersistence(maxRecords: 9);
        var engine = MutableEngine(store);
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}"""), "operation_limit");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetProperty("shortself").GetBoolean()).IsFalse();
        using var snapshot = await store.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("$short").Count()).IsEqualTo(0);
        await Assert.That(snapshot.Find("$capabilities")).IsNull();
    }

    [Test]
    public async Task ShortAliasesDoNotBypassCanonicalPathAuthorization()
    {
        var engine = MutableEngine(authorization: new DenyCanonicalRead());
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"shortself":true}""");
        var created = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        var shortUrl = created.Metadata!.RootElement.GetProperty("shortself").GetString()!;
        var error = await Assert.That(async () => await engine.ResolvePathAsync(RegistryAction.Read,
            new Uri(shortUrl).AbsolutePath["/catalog".Length..], Writer())).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("forbidden");
    }

    [Test]
    public async Task ReadonlyBackendRejectsShortWritesBeforeLookingUpAnAlias()
    {
        var engine = MutableEngine(new ReadonlyStore());
        var error = await Assert.That(async () => await engine.ResolvePathAsync(RegistryAction.Replace,
            "/~/AAAAAAAAAAAAAAAA", Writer())).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("readonly");
    }

    private sealed class DenyCanonicalRead : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(access != RegistryAccess.Read || path.ToString() != "/teams/g/notes/n");
    }

    private sealed class ReadonlyStore : IRegistryPersistence
    {
        public bool IsReadOnly => true;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A readonly short write must not acquire a snapshot.");
        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException("A readonly store must not prepare.");
    }
}
