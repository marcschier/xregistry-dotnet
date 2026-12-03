// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class RegistryDocumentHeaderContractTests
{
    private static readonly IReadOnlyList<KeyValuePair<string, IReadOnlyList<string?>>> s_headers =
        [new("xRegistry-name", new string?[] { "submitted" })];

    [Test]
    [Arguments(RegistryAction.Read, "/")]
    [Arguments(RegistryAction.Head, "/")]
    [Arguments(RegistryAction.Options, "/")]
    [Arguments(RegistryAction.Delete, "/teams/g")]
    [Arguments(RegistryAction.Patch, "/teams/g/files/f")]
    [Arguments(RegistryAction.Post, "/teams/g")]
    [Arguments(RegistryAction.Replace, "/teams/g/files/f$details")]
    public async Task MetadataHeadersRequireDocumentResourceOrVersionWrite(RegistryAction action, string path)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        await ExpectCode(() => engine.ExecuteAsync(new(action, RegistryPath.Parse(path))
        {
            MetadataHeaders = s_headers
        }, Writer()), "bad_request");

        var group = await Send(engine, RegistryAction.Read, "/teams/g");
        await Assert.That(group.Metadata!.RootElement.GetProperty("teamid").GetString()).IsEqualTo("g");
    }

    [Test]
    public async Task MetadataHeadersAndMetadataBodyAreMutuallyExclusive()
    {
        var engine = Create();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes("document"));
        await ExpectCode(() => engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            Metadata = RegistryJson.Parse("""{"name":"body"}"""),
            MetadataHeaders = s_headers,
            Document = document
        }, Writer()), "bad_request");
        await Assert.That(document.Position).IsEqualTo(0);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/files/f$details"), "not_found");
    }

    [Test]
    public async Task DocumentWriteAcceptsMetadataHeadersWithoutAMetadataBody()
    {
        var engine = Create();
        using var document = new MemoryStream(Encoding.UTF8.GetBytes("document"));
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g/files/f"))
        {
            MetadataHeaders = s_headers,
            Document = document,
            ContentType = "text/plain"
        }, Writer());

        var result = await Send(engine, RegistryAction.Read, "/teams/g/files/f$details");
        await Assert.That(result.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("submitted");
    }
}
