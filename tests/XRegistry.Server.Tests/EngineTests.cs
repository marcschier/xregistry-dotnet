// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Server.Tests;

public class EngineTests
{
    internal const string Model = """
        {"groups":{"teams":{"singular":"team","resources":{
          "notes":{"singular":"note","hasdocument":false},
          "files":{"singular":"file","maxversions":2}}}}}
        """;

    [Test]
    public async Task DiscoveryPeersKeepAuthoredUrlsAndDoNotTrackConfigurationMutations()
    {
        const string peer = "https://other.example/%7Ecatalog/";
        var peers = new List<Uri> { new(peer), new(peer) };
        var engine = WithDiscoveryPeers(peers);
        peers.Clear();
        var result = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/.xregistry")), Reader());
        var advertised = result.Metadata!.RootElement.EnumerateObject().Single();
        await Assert.That(advertised.Name).IsEqualTo("registries");
        await Assert.That(advertised.Value.EnumerateArray().Select(static entry => entry.GetString())
            .SequenceEqual([peer, peer])).IsTrue();
    }

    [Test]
    [Arguments("relative/path")]
    [Arguments("https://fixture-user@example.test/registry")]
    [Arguments("https://@example.test/registry")]
    public async Task DiscoveryPeersRejectInvalidPublicAddresses(string peer)
    {
        await Assert.That(() => WithDiscoveryPeers([new(peer, UriKind.RelativeOrAbsolute)]))
            .Throws<ArgumentException>();
    }

    private static RegistryEngine WithDiscoveryPeers(IReadOnlyList<Uri> peers) => new(new()
    {
        RegistryId = "test",
        PublicRoot = new Uri("https://registry.example/catalog"),
        Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
        AllowAnonymousReads = true,
        DiscoveryRegistries = peers
    }, new InMemoryRegistryPersistence(), new PermitPolicy());

    [Test]
    public async Task RootCapabilitiesAndDiscoveryUseConfiguredPublicRoot()
    {
        var engine = Create();
        var root = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/")), Reader());
        await Assert.That(root.Metadata!.RootElement.GetProperty("registryid").GetString()).IsEqualTo("test");
        await Assert.That(root.Metadata.RootElement.GetProperty("self").GetString()).IsEqualTo("https://registry.example/catalog");
        await Assert.That(root.Metadata.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        var capabilities = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/capabilities")), Reader());
        await Assert.That(capabilities.Metadata!.RootElement.GetProperty("available").GetProperty("model")
            .GetProperty("mutable").GetBoolean()).IsFalse();
        var discovery = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/.xregistry")), Reader());
        await Assert.That(discovery.Metadata!.RootElement.GetProperty("registries")[0].GetString())
            .IsEqualTo("https://registry.example/catalog");
    }

    [Test]
    public async Task SelfUrlsAreUniquePublicHierarchyLocationsForEveryEntityPlane()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"note"}""");
        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/"] = "https://registry.example/catalog",
            ["/teams/g"] = "https://registry.example/catalog/teams/g",
            ["/teams/g/notes/n"] = "https://registry.example/catalog/teams/g/notes/n",
            ["/teams/g/notes/n/meta"] = "https://registry.example/catalog/teams/g/notes/n/meta",
            ["/teams/g/notes/n/versions/1"] = "https://registry.example/catalog/teams/g/notes/n/versions/1"
        };
        var selfUrls = new List<string>();
        var xids = new List<string>();
        foreach (var (path, expectedUrl) in expected)
        {
            var result = await Send(engine, RegistryAction.Read, path);
            var self = result.Metadata!.RootElement.GetProperty("self").GetString()!;
            var xid = result.Metadata.RootElement.GetProperty("xid").GetString()!;
            await Assert.That(self).IsEqualTo(expectedUrl);
            await Assert.That(xid).IsEqualTo(path);
            var pathFromSelf = new Uri(self).AbsolutePath["/catalog".Length..];
            await Assert.That(xid).IsEqualTo(pathFromSelf.Length == 0 ? "/" : pathFromSelf);
            selfUrls.Add(self);
            xids.Add(xid);
        }

        await Assert.That(selfUrls.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(expected.Count);
        await Assert.That(xids.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(expected.Count);
    }

    [Test]
    public async Task XidValuesAreGeneratedAndCannotBeOverriddenOnAnyEntityPlane()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/", """
            {"xid":"/forged-root","teams":{"g":{"xid":"/forged-group","notes":{"n":{
              "xid":"/forged-resource","meta":{"xid":"/forged-meta"},
              "versions":{"1":{"xid":"/forged-version"}}
            }}}}}
            """);

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/"] = "/",
            ["/teams/g"] = "/teams/g",
            ["/teams/g/notes/n"] = "/teams/g/notes/n",
            ["/teams/g/notes/n/meta"] = "/teams/g/notes/n/meta",
            ["/teams/g/notes/n/versions/1"] = "/teams/g/notes/n/versions/1"
        };
        foreach (var (path, xid) in expected)
        {
            var result = await Send(engine, RegistryAction.Read, path);
            await Assert.That(result.Metadata!.RootElement.GetProperty("xid").GetString()).IsEqualTo(xid);
        }
    }

    [Test]
    public async Task NestedFailureRollsBackEveryEntity()
    {
        var engine = Create();
        await Assert.That(async () => await Send(engine, RegistryAction.Replace, "/", """
            {"teams":{"good":{"name":"valid","notes":{"n":{"name":"valid"}}},"bad":{"undeclared":1}}}
            """)).Throws<RegistryException>();
        var unchanged = await Send(engine, RegistryAction.Read, "/");
        await Assert.That(unchanged.Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        await Assert.That(unchanged.Metadata.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        var created = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"first"}""");
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(created.Metadata!.RootElement.GetProperty("versionid").GetString()).IsEqualTo("1");
        var parent = await Send(engine, RegistryAction.Read, "/teams/g");
        await Assert.That(parent.Metadata!.RootElement.GetProperty("notescount").GetInt32()).IsEqualTo(1);
        var root = await Send(engine, RegistryAction.Read, "/");
        await Assert.That(root.Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(1);
    }

    internal static ValueTask<RegistryResult> Send(RegistryEngine engine, RegistryAction action, string path,
        string? metadata = null, params KeyValuePair<string, string?>[] parameters) =>
        engine.ExecuteAsync(new(action, RegistryPath.Parse(path))
        {
            Metadata = metadata is null ? null : RegistryJson.Parse(metadata),
            Parameters = parameters
        }, Writer());

    internal static RegistryEngine Create(string model = Model, IRegistryPersistence? persistence = null,
        IRegistryAuthorizationPolicy? policy = null, RegistryLimits? limits = null) =>
        new(new RegistryEngineOptions
        {
            RegistryId = "test",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model)),
            AllowAnonymousReads = true,
            Limits = limits ?? new()
        }, persistence ?? new InMemoryRegistryPersistence(), policy ?? new PermitPolicy());

    internal static RegistryOperationContext Reader() => new(new ClaimsPrincipal(new ClaimsIdentity()));
    internal static RegistryOperationContext Writer() => new(new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test")));

    internal sealed class PermitPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }
}
