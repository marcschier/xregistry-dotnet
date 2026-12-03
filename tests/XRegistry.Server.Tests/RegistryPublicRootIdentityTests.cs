// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;

namespace XRegistry.Server.Tests;

public class RegistryPublicRootIdentityTests
{
    [Test]
    [Arguments("https://[fe80::1%253]/catalog")]
    [Arguments("https://[fe80::1%254]/catalog")]
    [Arguments("https://[fd00::beef%25ZoneA]:8443/catalog/")]
    public async Task ScopedIpv6RootIsRejectedBeforeStateIsExposed(string root)
    {
        var uri = new Uri(root);
        var persistence = new InMemoryRegistryPersistence();
        var failure = await Assert.That(() => Create(uri, persistence)).Throws<ArgumentException>()
            ?? throw new InvalidOperationException("Expected an unsupported Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("options");
        await Assert.That(failure.Message).Contains("Scoped IPv6");
        await AssertPristinePersistenceAsync(persistence);
    }

    [Test]
    [Arguments("https://127.1/catalog/")]
    [Arguments("https://2130706433/catalog/")]
    [Arguments("https://0x7f000001/catalog/")]
    [Arguments("https://0177.0.0.1/catalog/")]
    public async Task ReinterpretedRegisteredNameRootIsRejectedBeforeStateIsExposed(string root)
    {
        var uri = new Uri(root);
        var persistence = new InMemoryRegistryPersistence();
        var failure = await Assert.That(() => Create(uri, persistence)).Throws<ArgumentException>()
            ?? throw new InvalidOperationException("Expected an unsupported Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("options");
        await Assert.That(failure.Message).Contains("reinterpreted");
        await AssertPristinePersistenceAsync(persistence);
    }

    [Test]
    [Arguments("https://registry.example/catalog")]
    [Arguments("https://registry.example/catalog#hidden")]
    public async Task RootWithDisabledUriValidationIsRejectedBeforeStateIsExposed(string root)
    {
        var uri = new Uri(root, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        var persistence = new InMemoryRegistryPersistence();
        var failure = await Assert.That(() => Create(uri, persistence)).Throws<ArgumentException>()
            ?? throw new InvalidOperationException("Expected an unsupported Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("options");
        await Assert.That(failure.Message).Contains("standard URI");
        await AssertPristinePersistenceAsync(persistence);
    }

    [Test]
    [Arguments("https://@registry.example/catalog")]
    [Arguments("https://registry.example/catalog?")]
    [Arguments("https://registry.example/catalog#")]
    [Arguments("https://registry.example/catalog\\outside")]
    [Arguments("https://registry.example/invalid path")]
    [Arguments(" https://registry.example/catalog")]
    [Arguments("https://registry.example/catalog ")]
    [Arguments("https://registry.example/catalog\t")]
    [Arguments("https://\u30AF.com/catalog")]
    [Arguments("https://registry.example/catalog[]")]
    public async Task MalformedOrCredentialedRootIsRejectedBeforeStateIsExposed(string root)
    {
        var persistence = new InMemoryRegistryPersistence();
        var failure = await Assert.That(() => Create(new Uri(root), persistence)).Throws<ArgumentException>()
            ?? throw new InvalidOperationException("Expected an unsupported Registry root.");

        await Assert.That(failure.ParamName).IsEqualTo("options");
        await AssertPristinePersistenceAsync(persistence);
    }

    [Test]
    [Arguments("https://registry.example/catalog/", "https://registry.example/catalog")]
    [Arguments("https://registry.example:443/catalog/", "https://registry.example/catalog")]
    [Arguments("https://127.0.0.1:8080/catalog/", "https://127.0.0.1:8080/catalog")]
    [Arguments("https://127.1.example/catalog/", "https://127.1.example/catalog")]
    [Arguments("https://registry.example/catalog%20root/", "https://registry.example/catalog%20root")]
    [Arguments("https://registry.example/catalog@v1/", "https://registry.example/catalog@v1")]
    [Arguments("https://xn--pck.com/catalog/", "https://xn--pck.com/catalog")]
    [Arguments("https://registry.example/catalog%5Bv1%5D/", "https://registry.example/catalog%5Bv1%5D")]
    [Arguments("http://[::1]:8080/catalog/", "http://[::1]:8080/catalog")]
    public async Task RepresentableRootsRetainIdentityAcrossMetadataAndEvents(string root, string expected)
    {
        var engine = Create(new Uri(root), new InMemoryRegistryPersistence());
        var registry = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(registry.GetProperty("self").GetString()).IsEqualTo(expected);
        await Assert.That(registry.GetProperty("teamsurl").GetString()).IsEqualTo(expected + "/teams");

        var group = (await Send(engine, RegistryAction.Replace, "/teams/g", "{}")).Metadata!.RootElement;
        await Assert.That(group.GetProperty("self").GetString()).IsEqualTo(expected + "/teams/g");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Single().Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Length).IsGreaterThan(0);
        foreach (var item in events)
        {
            await Assert.That(item.GetProperty("source").GetString()).IsEqualTo(expected);
        }
    }

    private static RegistryEngine Create(Uri root, IRegistryPersistence persistence) => new(new()
    {
        RegistryId = "root-identity",
        PublicRoot = root,
        Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
        AllowAnonymousReads = true
    }, persistence, new PermitPolicy());

    private static async Task AssertPristinePersistenceAsync(IRegistryPersistence persistence)
    {
        var engine = Create(new Uri("https://registry.example/catalog"), persistence);
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That(root.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }
}
