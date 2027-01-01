// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class DescriptorRequiredLinkTests
{
    private const string Root = "https://example.org/descriptor";
    private const string Metadata = """
        {"entityid":"urn:pump","opcua":{"opcuadatasetwriterid":17},
         "thingdescription":{"pump":{"url":"https://example.org/td%2F1","class":"other",
           "affordanceselector":"/events/reading","planurl":"https://example.org/optional"}},
         "usdasset":{"root":{"url":"https://example.org/asset","primpath":"/Pump"}}}
        """;

    [Test]
    [Arguments("unavailable", "descriptor")]
    [Arguments("media", "descriptor")]
    [Arguments("profile", "descriptor,profile")]
    [Arguments("missing", "descriptor,profile")]
    [Arguments("selector", "descriptor,profile,td%2F1")]
    [Arguments("absent", "descriptor,profile,td%2F1,thingdescription,asset")]
    [Arguments("invalid", "descriptor,profile,td%2F1,thingdescription,asset,usdasset")]
    [Arguments("success", "descriptor,profile,td%2F1,thingdescription,asset,usdasset,use")]
    public async Task AllRequiredRepresentationsMustPassInOrderBeforeUse(string fault, string expected)
    {
        var trace = new List<string>();
        var budget = new FederationReadBudget();
        ValueTask<FederationDocument?> Read(Uri url, CancellationToken token)
        {
            trace.Add(url.AbsolutePath[1..]);
            return ValueTask.FromResult<FederationDocument?>(url.OriginalString switch
            {
                Root => fault == "unavailable" ? null : new(Encoding.UTF8.GetBytes(Metadata),
                    fault == "media" ? "text/plain" : "application/json"),
                "https://example.org/td%2F1" => new(fault == "selector" ? "{}"u8 : """{"events":{"reading":{}}}"""u8),
                "https://example.org/asset" => fault == "absent" ? null : new([42]),
                _ => throw new InvalidOperationException("Optional provenance must not be requested.")
            });
        }

        async Task Acquire()
        {
            var result = await DescriptorBundleAcquirer.AcquireForUseAsync(Root, metadata =>
            {
                trace.Add("profile");
                return fault == "profile" || metadata.RootElement.GetProperty("opcua").GetProperty("opcuadatasetwriterid").GetInt32() != 17
                    ? null : [new("thingdescription", "pump"), new("usdasset", fault == "missing" ? "unknown" : "root")];
            }, Read, (representation, _) =>
            {
                trace.Add(representation.Link.Property);
                return ValueTask.FromResult(representation.Link.Property != "usdasset" || fault != "invalid");
            }, budget);
            trace.Add("use");
            await Assert.That(result.Representations.Count).IsEqualTo(2);
            await Assert.That(result.Representations[0].Document.Base).IsEqualTo("https://example.org/td%2F1");
            using var asset = result.Representations[1].Document.OpenRead();
            await Assert.That(asset.ReadByte()).IsEqualTo(42);
            await Assert.That(budget.Requests).IsEqualTo(3L);
        }

        if (fault == "success") { await Acquire(); }
        else if (fault == "selector") { await Assert.That(Acquire).Throws<RegistryException>(); }
        else
        {
            var failure = await Assert.That(Acquire).Throws<FederationException>();
            await Assert.That(failure!.Code).IsEqualTo(fault is "unavailable" or "absent"
                ? FederationErrorCode.Unavailable : FederationErrorCode.InvalidPackage);
        }
        await Assert.That(string.Join(',', trace)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"thingdescription":{}}""", "/thingdescription")]
    [Arguments("""{"thingdescription":null}""", "/thingdescription")]
    [Arguments("""{"thingmodel":null}""", "/thingmodel")]
    [Arguments("""{"opcua":null}""", "/opcua")]
    [Arguments("""{"usdasset":null}""", "/usdasset")]
    [Arguments("""{"usdasset":{"a":{"url":"https://example.org/a","primpath":"/A\uFEFFB"}}}""", "/usdasset/a/primpath")]
    public async Task RejectsMalformedExtensionsBeforeAnyProfileOrLinkedRead(string json, string path)
    {
        var failure = await Assert.That(async () => await DescriptorBundleAcquirer.VerifyRequiredLinksAsync(
            RegistryJson.Parse(json), _ => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException()))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task PublicationWaitsForTheLastRequiredRepresentationBeforeCommit()
    {
        var store = new InMemoryRegistryPersistence();
        var version = RegistryPath.Parse("/descriptorgroups/assets/descriptors/pump/versions/1");
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        var ready = false;
        var reads = new List<string>();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "publisher",
            PublicRoot = new("https://registry.example"),
            Model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor),
            ProtectPublishedDescriptors = true,
            DescriptorPublicationValidator = async (candidate, token) =>
            {
                try
                {
                    await DescriptorBundleAcquirer.VerifyRequiredLinksAsync(candidate.Metadata,
                        metadata => metadata.RootElement.GetProperty("entityid").ValueEquals("urn:pump") &&
                            metadata.RootElement.GetProperty("opcua").GetProperty("opcuadatasetwriterid").GetInt32() == 17
                            ? [new("thingdescription", "pump"), new("usdasset", "root")] : null,
                        async (url, ct) =>
                        {
                            using var snapshot = await store.ReadSnapshotAsync(ct);
                            await Assert.That(snapshot.Find(version.ToXid())).IsNull();
                            reads.Add(url.AbsolutePath);
                            return url.AbsolutePath == "/asset"
                                ? new([ready ? (byte)42 : (byte)0]) : new("""{"events":{"reading":{}}}"""u8);
                        },
                        (representation, _) =>
                        {
                            using var stream = representation.Document.OpenRead();
                            return ValueTask.FromResult(representation.Link.Property != "usdasset" || stream.ReadByte() == 42);
                        }, cancellationToken: token);
                    return true;
                }
                catch (FederationException error) when (error.Code == FederationErrorCode.InvalidPackage)
                {
                    return false;
                }
            }
        }, store, new PermitPolicy());
        using var before = await store.ReadSnapshotAsync();
        var write = new RegistryOperation(RegistryAction.Replace, version) { Metadata = RegistryJson.Parse(Metadata) };
        var failure = await Assert.That(async () => await engine.ExecuteAsync(write, context)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        using var rejected = await store.ReadSnapshotAsync();
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        await Assert.That(rejected.Find(version.ToXid())).IsNull();
        ready = true;
        await Assert.That((await engine.ExecuteAsync(write, context)).Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(string.Join(',', reads)).IsEqualTo("/td%2F1,/asset,/td%2F1,/asset");
    }

    private sealed class PermitPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }
}
