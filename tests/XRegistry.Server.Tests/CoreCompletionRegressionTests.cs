// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class CoreCompletionRegressionTests
{
    [Test]
    [Arguments("uri", false)]
    [Arguments("uri", true)]
    [Arguments("url", false)]
    [Arguments("url", true)]
    public async Task AbsoluteTargetWritesNeverRequireOrInvokeATargetValidator(string type, bool configured)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,
              "attributes":{"reference":{"type":"$TYPE","target":"/gs/rs/versions"}}}}}}}
            """.Replace("$TYPE", type, StringComparison.Ordinal)));
        var validator = new NoAbsoluteTargetValidation();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "targets",
            PublicRoot = new("https://registry.example/catalog"),
            Model = model,
            ObligationValidator = configured ? validator : null
        }, new InMemoryRegistryPersistence(), new PermitPolicy());

        var result = await Send(engine, RegistryAction.Replace, "/gs/g/rs/item",
            """{"reference":"https://outside.invalid/unrelated/path"}""");

        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(result.Metadata!.RootElement.GetProperty("reference").GetString())
            .IsEqualTo("https://outside.invalid/unrelated/path");
        await Assert.That(validator.Calls).IsEqualTo(0);
    }

    [Test]
    [Arguments(RegistryAction.Replace, "/teams/g/notes/alias/meta", "{}")]
    [Arguments(RegistryAction.Replace, "/teams/g/notes/alias", """{"meta":{}}""")]
    [Arguments(RegistryAction.Replace, "/teams/g/notes/alias", """{"meta":{"noteid":"alias"}}""")]
    [Arguments(RegistryAction.Post, "/teams/g/notes", """{"alias":{"meta":{}}}""")]
    [Arguments(RegistryAction.Replace, "/teams/g", """{"notes":{"alias":{"meta":{}}}}""")]
    [Arguments(RegistryAction.Replace, "/", """{"teams":{"g":{"notes":{"alias":{"meta":{}}}}}}""")]
    public async Task ExplicitMetaReplacementConvertsAnAliasAtEveryContainingRoute(RegistryAction action, string path, string body)
    {
        var engine = Create();
        await SeedAlias(engine);
        var target = (await Send(engine, RegistryAction.Read, "/teams/g/notes/target")).Metadata!.RootElement.GetRawText();
        await Send(engine, action, path, body);
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/alias/meta")).Metadata!.RootElement;
        var resource = (await Send(engine, RegistryAction.Read, "/teams/g/notes/alias")).Metadata!.RootElement;

        await Assert.That(meta.TryGetProperty("xref", out _)).IsFalse();
        await Assert.That(resource.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That(resource.TryGetProperty("name", out _)).IsFalse();
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/target")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(target);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AliasConversionPreservesIncomingVersionAttributesWithoutRevivingOldOnes(bool supplyAttribute)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
              "attributes":{"tone":{"type":"string","required":true,"default":"fresh"}}}}}}}
            """;
        const string alias = "/teams/g/notes/alias";
        const string target = "/teams/g/notes/target";
        var engine = Create(model);
        await Send(engine, RegistryAction.Replace, target, """{"tone":"target"}""");
        await Send(engine, RegistryAction.Replace, alias, """{"tone":"old source"}""");
        await Send(engine, RegistryAction.Replace, alias, $$$"""{"meta":{"xref":"{{{target}}}"}}""");

        var result = await Send(engine, RegistryAction.Replace, alias,
            supplyAttribute ? """{"meta":{},"tone":"new local version"}""" : """{"meta":{}}""");
        var expected = supplyAttribute ? "new local version" : "fresh";
        await Assert.That(result.Metadata!.RootElement.GetProperty("tone").GetString()).IsEqualTo(expected);
        await Assert.That(result.Metadata.RootElement.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        var meta = (await Send(engine, RegistryAction.Read, alias + "/meta")).Metadata!.RootElement;
        var defaultId = meta.GetProperty("defaultversionid").GetString()!;
        await Assert.That(meta.TryGetProperty("tone", out _)).IsFalse();
        var version = (await Send(engine, RegistryAction.Read, alias + "/versions/" + Uri.EscapeDataString(defaultId)))
            .Metadata!.RootElement;
        await Assert.That(version.GetProperty("tone").GetString()).IsEqualTo(expected);
    }

    [Test]
    public async Task FailedContainingMutationRollsBackAliasConversionAndItsNewVersion()
    {
        var engine = Create();
        await SeedAlias(engine);
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/notes/alias/meta")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Post, "/teams/g/notes",
            """{"alias":{"meta":{}},"bad":{"undeclared":true}}"""), "unknown_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/alias/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("""{"meta":{"xref":"/teams/g/notes/target"},"versions":{"new":{}}}""")]
    [Arguments("""{"meta":{"xref":"/teams/g/notes/target"},"name":"local"}""")]
    [Arguments("""{"meta":{"xref":"/teams/g/notes/target","labels":{"source":"local"}}}""")]
    public async Task ExtraCrossReferenceAttributesRejectBeforeDeletingLocalVersions(string body)
    {
        const string source = "/teams/g/notes/source";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", "{}");
        await Send(engine, RegistryAction.Replace, source, """{"name":"retained"}""");
        var original = (await Send(engine, RegistryAction.Read, source)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Replace, source, body), "extra_xref_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, source)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(original);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("""{"noteid":"alias","meta":{"xref":"/teams/g/notes/target"}}""")]
    [Arguments("""{"meta":{"noteid":"alias","xref":"/teams/g/notes/target"}}""")]
    [Arguments("""{"noteid":"alias","meta":{"noteid":"alias","xref":"/teams/g/notes/target"}}""")]
    public async Task CrossReferenceWritesAcceptSourceIdentifiersAtEitherLevel(string body)
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", "{}");
        var alias = await Send(engine, RegistryAction.Replace, "/teams/g/notes/alias", body);
        await Assert.That(alias.Metadata!.RootElement.GetProperty("noteid").GetString()).IsEqualTo("alias");
        var meta = (await Send(engine, RegistryAction.Read, "/teams/g/notes/alias/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("noteid").GetString()).IsEqualTo("alias");
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo("/teams/g/notes/target");
    }

    [Test]
    public async Task CrossReferenceMetaEpochOnlyGuardsAnExistingNormalResource()
    {
        const string alias = "/teams/g/notes/alias";
        const string xref = "/teams/g/notes/target";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, xref, "{}");
        await Send(engine, RegistryAction.Replace, alias, """{"name":"old source"}""");
        var before = (await Send(engine, RegistryAction.Read, alias + "/meta")).Metadata!.RootElement;
        var epoch = before.GetProperty("epoch").GetInt32();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g/notes/new", Body(epoch)),
            "extra_xref_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, Body(epoch + 1)), "mismatched_epoch");
        await Assert.That((await Send(engine, RegistryAction.Read, alias + "/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before.GetRawText());

        await Send(engine, RegistryAction.Replace, alias, Body(epoch));
        var converted = (await Send(engine, RegistryAction.Read, alias + "/meta")).Metadata!.RootElement;
        await Assert.That(converted.GetProperty("xref").GetString()).IsEqualTo(xref);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, Body(converted.GetProperty("epoch").GetInt32())),
            "extra_xref_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, alias + "/meta")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(converted.GetRawText());

        static string Body(int value) => $$$"""{"meta":{"xref":"{{{xref}}}","epoch":{{{value}}}}}""";
    }

    [Test]
    public async Task ResourceWritesWithoutExplicitMetaCannotImplicitlyUnlinkAnAlias()
    {
        var engine = Create();
        await SeedAlias(engine);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g/notes/alias", """{"name":"not local"}"""),
            "extra_xref_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/alias/meta")).Metadata!.RootElement
            .GetProperty("xref").GetString()).IsEqualTo("/teams/g/notes/target");
    }

    private static async Task SeedAlias(RegistryEngine engine)
    {
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", """{"name":"target"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/alias", """{"name":"must not return"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/alias", """{"meta":{"xref":"/teams/g/notes/target"}}""");
    }

    private sealed class NoAbsoluteTargetValidation : IRegistryMetadataObligationValidator
    {
        internal int Calls { get; private set; }
        public ValueTask ValidateAsync(RegistryMetadataObligationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("An absolute URI has no Core target obligation or acquisition authority.");
        }
    }
}
