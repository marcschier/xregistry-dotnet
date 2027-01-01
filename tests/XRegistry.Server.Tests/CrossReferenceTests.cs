// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class CrossReferenceTests
{
    [Test]
    public async Task ImportedTypeIdentitySurvivesPersistenceButIndependentCopiesAreRejected()
    {
        const string model = """
            {"groups":{
              "first":{"singular":"one","resources":{"notes":{"singular":"note","hasdocument":false}}},
              "second":{"singular":"two","ximportresources":["/first/notes"]},
              "third":{"singular":"three","resources":{"notes":{"singular":"note","hasdocument":false}}}
            }}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, store);
        await Send(engine, RegistryAction.Replace, "/first/g/notes/n", """{"name":"shared"}""");
        await Send(engine, RegistryAction.Replace, "/second/g/notes/alias", """{"meta":{"xref":"/first/g/notes/n"}}""");
        using var snapshot = await store.ReadSnapshotAsync();
        var frozen = snapshot.Find("$modelsource")!.Metadata.RootElement.GetProperty("compiledsource");
        await Assert.That(frozen.GetProperty("groups").GetProperty("second").GetProperty("attributes")
            .GetProperty("notesurl").GetProperty("immutable").GetBoolean()).IsTrue();
        var restarted = Create(model, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/second/g/notes/alias")).Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("shared");
        await ExpectCode(() => Send(restarted, RegistryAction.Replace, "/third/g/notes/copy",
            """{"meta":{"xref":"/first/g/notes/n"}}"""), "malformed_xref");
        await ExpectCode(() => Send(restarted, RegistryAction.Read, "/second/g/notes/alias/versions/1", null,
            new KeyValuePair<string, string?>("doc", null)), "cannot_doc_xref");
        await ExpectCode(() => Send(restarted, RegistryAction.Read, "/second/g/notes/alias/versions", null,
            new KeyValuePair<string, string?>("doc", null)), "cannot_doc_xref");
    }

    [Test]
    public async Task CrossReferencesFollowOneHopOfTheSameActualType()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/target/notes/original", """{"name":"target name"}""");
        await Send(engine, RegistryAction.Replace, "/teams/source/notes/alias", """{"meta":{"xref":"/teams/target/notes/original"}}""");
        var alias = await Send(engine, RegistryAction.Read, "/teams/source/notes/alias", null, new KeyValuePair<string, string?>("inline", "meta,versions"));
        await Assert.That(alias.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("target name");
        await Assert.That(alias.Metadata.RootElement.GetProperty("noteid").GetString()).IsEqualTo("alias");
        await Assert.That(alias.Metadata.RootElement.GetProperty("self").GetString()).IsEqualTo("https://registry.example/catalog/teams/source/notes/alias");
        const string aliasPath = "/teams/source/notes/alias";
        const string aliasUrl = "https://registry.example/catalog" + aliasPath;
        var projection = alias.Metadata.RootElement;
        await Assert.That(projection.GetProperty("xid").GetString()).IsEqualTo(aliasPath);
        await Assert.That(projection.GetProperty("metaurl").GetString()).IsEqualTo(aliasUrl + "/meta");
        await Assert.That(projection.GetProperty("versionsurl").GetString()).IsEqualTo(aliasUrl + "/versions");
        var meta = projection.GetProperty("meta");
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo("/teams/target/notes/original");
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo(aliasUrl + "/meta");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo(aliasUrl + "/versions/1");
        var version = projection.GetProperty("versions").GetProperty("1");
        await Assert.That(version.GetProperty("noteid").GetString()).IsEqualTo("alias");
        await Assert.That(version.GetProperty("self").GetString()).IsEqualTo(aliasUrl + "/versions/1");
        await Assert.That(version.GetProperty("xid").GetString()).IsEqualTo(aliasPath + "/versions/1");
        await Send(engine, RegistryAction.Replace, "/teams/source/notes/chain", """{"meta":{"xref":"/teams/source/notes/alias"}}""");
        var chain = await Send(engine, RegistryAction.Read, "/teams/source/notes/chain");
        await Assert.That(chain.Metadata!.RootElement.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(chain.Metadata.RootElement.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo("/teams/source/notes/alias");
        var filtered = await Send(engine, RegistryAction.Read, "/teams/source/notes", null,
            new("filter", "name=target name"), new("inline", "meta"));
        var matched = filtered.Metadata!.RootElement.EnumerateObject().Single();
        await Assert.That(matched.Name).IsEqualTo("alias");
        await Assert.That(matched.Value.GetProperty("meta").GetProperty("xref").GetString())
            .IsEqualTo("/teams/target/notes/original");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/source/notes/wrong", """{"meta":{"xref":"/teams/target/files/original"}}"""), "malformed_xref");
    }

    [Test]
    [Arguments("/teams/g/notes/target/versions/1")]
    [Arguments("/teams/g/notes/target/meta")]
    [Arguments("/teams/g/notes/target$details")]
    [Arguments("/teams/g/notes")]
    [Arguments("/unmodeled/g/notes/target")]
    [Arguments("/teams/g/unmodeled/target")]
    [Arguments("https://registry.example/catalog/teams/g/notes/target")]
    public async Task CrossReferenceWritesRequireALocalModeledResourceXid(string target)
    {
        const string alias = "/teams/g/notes/alias";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", "{}");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var body = $$$"""{"meta":{"xref":"{{{target}}}"}}""";

        await ExpectCode(() => Send(engine, RegistryAction.Replace, alias, body), "malformed_xref");
        await ExpectCode(() => Send(engine, RegistryAction.Read, alias), "not_found");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task CrossReferenceMetaUsesTheExactXidOfTheSelectedTarget()
    {
        const string alias = "/teams/g/notes/alias";
        const string target = "/teams/target/notes/v~%3A%40";
        var engine = Create();
        var created = await Send(engine, RegistryAction.Replace, target, """{"name":"target value"}""");
        var xid = created.Metadata!.RootElement.GetProperty("xid").GetString();
        await Assert.That(xid).IsEqualTo(target);

        await Send(engine, RegistryAction.Replace, alias, $$$"""{"meta":{"xref":"{{{target}}}"}}""");
        var projection = (await Send(engine, RegistryAction.Read, alias, null,
            new KeyValuePair<string, string?>("inline", "meta"))).Metadata!.RootElement;
        await Assert.That(projection.GetProperty("name").GetString()).IsEqualTo("target value");
        var meta = (await Send(engine, RegistryAction.Read, alias + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo(xid);
        await Assert.That(projection.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(xid);

        const string differentCase = "/teams/target/notes/V~%3A%40";
        const string unresolvedAlias = "/teams/g/notes/unresolved";
        await Send(engine, RegistryAction.Replace, unresolvedAlias, $$$"""{"meta":{"xref":"{{{differentCase}}}"}}""");
        var unresolved = (await Send(engine, RegistryAction.Read, unresolvedAlias, null,
            new KeyValuePair<string, string?>("inline", "meta"))).Metadata!.RootElement;
        await Assert.That(unresolved.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(differentCase);
        await Assert.That(unresolved.TryGetProperty("name", out _)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DanglingCrossReferenceKeepsXrefInDirectAndInlinedMeta(bool documentView)
    {
        const string alias = "/teams/g/notes/alias";
        const string missing = "/teams/g/notes/missing";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, alias, $$$"""{"meta":{"xref":"{{{missing}}}"}}""");
        KeyValuePair<string, string?>[] view = documentView ? [new("doc", null)] : [];
        KeyValuePair<string, string?>[] inline = [.. view, new("inline", "meta")];

        var direct = (await Send(engine, RegistryAction.Read, alias + "/meta", null, view)).Metadata!.RootElement;
        var resource = (await Send(engine, RegistryAction.Read, alias, null, inline)).Metadata!.RootElement;
        var nested = resource.GetProperty("meta");
        await Assert.That(resource.TryGetProperty("epoch", out _)).IsFalse();
        await Assert.That(nested.TryGetProperty("epoch", out _)).IsFalse();
        await Assert.That(direct.TryGetProperty("epoch", out _)).IsFalse();
        await Assert.That(resource.TryGetProperty("versionscount", out _)).IsFalse();
        await Assert.That(direct.GetProperty("xref").GetString()).IsEqualTo(missing);
        await Assert.That(nested.GetProperty("xref").GetString()).IsEqualTo(missing);
        await Assert.That(nested.GetProperty("xid").GetString()).IsEqualTo(alias + "/meta");
        await Assert.That(nested.TryGetProperty("defaultversionid", out _)).IsFalse();
    }

    [Test]
    public async Task ExplicitRetargetChangesOnlyTheSourceCrossReference()
    {
        const string alias = "/teams/g/notes/alias";
        const string firstPath = "/teams/g/notes/first";
        const string secondPath = "/teams/g/notes/second";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, firstPath, """{"name":"first"}""");
        await Send(engine, RegistryAction.Replace, secondPath, """{"name":"second"}""");
        await Send(engine, RegistryAction.Replace, alias, $$$"""{"meta":{"xref":"{{{firstPath}}}"}}""");
        var first = await Read(firstPath);
        var second = await Read(secondPath);
        await Assert.That((await Read(alias)).GetProperty("name").GetString()).IsEqualTo("first");

        await Send(engine, RegistryAction.Patch, alias + "/meta", $$"""{"xref":"{{secondPath}}"}""");

        await Assert.That((await Read(alias + "/meta")).GetProperty("xref").GetString()).IsEqualTo(secondPath);
        await Assert.That((await Read(alias)).GetProperty("name").GetString()).IsEqualTo("second");
        await Assert.That((await Read(firstPath)).GetRawText()).IsEqualTo(first.GetRawText());
        await Assert.That((await Read(secondPath)).GetRawText()).IsEqualTo(second.GetRawText());

        async Task<System.Text.Json.JsonElement> Read(string path) =>
            (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
    }

    [Test]
    public async Task TargetVersionWritesMustUseTheTargetInsteadOfTheCrossReference()
    {
        const string alias = "/teams/g/notes/alias";
        const string target = "/teams/g/notes/target";
        var engine = Create();
        await Send(engine, RegistryAction.Replace, target, """{"name":"before"}""");
        await Send(engine, RegistryAction.Replace, alias, $$$"""{"meta":{"xref":"{{{target}}}"}}""");
        var original = (await Send(engine, RegistryAction.Read, target + "/versions/1")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;

        await ExpectCode(() => Send(engine, RegistryAction.Patch, alias + "/versions/1", """{"name":"rejected"}"""),
            "extra_xref_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, target + "/versions/1")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(original);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);

        await Send(engine, RegistryAction.Patch, target + "/versions/1", """{"name":"updated"}""");
        var aliasVersion = (await Send(engine, RegistryAction.Read, alias + "/versions/1")).Metadata!.RootElement;
        await Assert.That(aliasVersion.GetProperty("name").GetString()).IsEqualTo("updated");
    }

    [Test]
    [Arguments("")]
    [Arguments("/versions/1")]
    public async Task DocumentResultIdentifiesTheVersionBehindAnAlias(string suffix)
    {
        var engine = Create();
        await using var document = new MemoryStream("document"u8.ToArray());
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/target/files/original"))
        {
            Document = document,
            ContentType = "application/octet-stream"
        }, Writer());
        await Send(engine, RegistryAction.Replace, "/teams/source/files/alias$details",
            """{"meta":{"xref":"/teams/target/files/original"}}""");

        var result = await Send(engine, RegistryAction.Read, "/teams/source/files/alias" + suffix);

        await Assert.That(result.IsDocument).IsTrue();
        await Assert.That(result.Path.ToXid()).IsEqualTo("/teams/source/files/alias" + suffix);
        await Assert.That(result.DocumentVersion!.ToXid()).IsEqualTo("/teams/target/files/original/versions/1");
    }

    [Test]
    public async Task DocumentViewMetaInlineKeepsResourceShapeWithoutDuplicatingTargetMetadataForAliases()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/target/notes/original", """{"name":"target name"}""");
        await Send(engine, RegistryAction.Patch, "/teams/target/notes/original/meta", """
            {"labels":{"source":"local"},"compatibility":"backward",
             "deprecated":{"effective":"2030-01-02T00:00:00Z","reason":"retired"}}
            """);
        await Send(engine, RegistryAction.Replace, "/teams/source/notes/alias",
            """{"meta":{"xref":"/teams/target/notes/original"}}""");

        var shallow = (await Send(engine, RegistryAction.Read, "/teams/source/notes/alias$doc")).Metadata!.RootElement;
        await Assert.That(shallow.TryGetProperty("meta", out _)).IsFalse();
        await Assert.That(shallow.GetProperty("metaurl").GetString())
            .IsEqualTo("https://registry.example/catalog/teams/source/notes/alias/meta");

        var target = (await Send(engine, RegistryAction.Read, "/teams/target/notes/original", null,
            new KeyValuePair<string, string?>("doc", null), new("inline", "meta"))).Metadata!.RootElement;
        var targetMeta = target.GetProperty("meta");
        await Assert.That(target.GetProperty("noteid").GetString()).IsEqualTo("original");
        await Assert.That(target.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(target.GetProperty("xid").GetString()).IsEqualTo("/teams/target/notes/original");
        await Assert.That(target.GetProperty("metaurl").GetString()).IsEqualTo("#/meta");
        await Assert.That(target.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(targetMeta.GetProperty("noteid").GetString()).IsEqualTo("original");
        await Assert.That(targetMeta.GetProperty("self").GetString()).IsEqualTo("#/meta");
        await Assert.That(targetMeta.GetProperty("xid").GetString()).IsEqualTo("/teams/target/notes/original/meta");
        await Assert.That(targetMeta.TryGetProperty("xref", out _)).IsFalse();
        await Assert.That(targetMeta.GetProperty("defaultversionid").GetString()).IsEqualTo("1");
        await Assert.That(targetMeta.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        await Assert.That(targetMeta.GetProperty("defaultversionurl").GetString())
            .IsEqualTo("https://registry.example/catalog/teams/target/notes/original/versions/1");
        await Assert.That(targetMeta.GetProperty("epoch").GetInt32()).IsGreaterThan(0);
        await Assert.That(targetMeta.GetProperty("labels").GetProperty("source").GetString()).IsEqualTo("local");
        await Assert.That(targetMeta.GetProperty("createdat").GetString()).IsNotNullOrEmpty();
        await Assert.That(targetMeta.GetProperty("modifiedat").GetString()).IsNotNullOrEmpty();
        await Assert.That(targetMeta.GetProperty("readonly").GetBoolean()).IsFalse();
        await Assert.That(targetMeta.GetProperty("compatibility").GetString()).IsEqualTo("backward");
        await Assert.That(targetMeta.GetProperty("deprecated").GetProperty("effective").GetString())
            .IsEqualTo("2030-01-02T00:00:00Z");
        await Assert.That(targetMeta.GetProperty("deprecated").GetProperty("reason").GetString()).IsEqualTo("retired");
        await Assert.That(targetMeta.TryGetProperty("name", out _)).IsFalse();

        var alias = (await Send(engine, RegistryAction.Read, "/teams/source/notes/alias", null,
            new KeyValuePair<string, string?>("doc", null), new("inline", "meta"))).Metadata!.RootElement;
        var aliasMeta = alias.GetProperty("meta");
        await Assert.That(alias.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(aliasMeta.GetProperty("noteid").GetString()).IsEqualTo("alias");
        await Assert.That(aliasMeta.GetProperty("self").GetString()).IsEqualTo("#/meta");
        await Assert.That(aliasMeta.GetProperty("xid").GetString()).IsEqualTo("/teams/source/notes/alias/meta");
        await Assert.That(aliasMeta.GetProperty("xref").GetString()).IsEqualTo("/teams/target/notes/original");
        foreach (var attribute in new[]
        {
            "epoch", "labels", "createdat", "modifiedat", "readonly", "compatibility", "deprecated",
            "defaultversionid", "defaultversionurl", "defaultversionsticky"
        })
        {
            await Assert.That(aliasMeta.TryGetProperty(attribute, out _)).IsFalse();
        }
    }

    [Test]
    [Arguments("/teams/g/notes/source", """{"meta":{"xref":null}}""")]
    [Arguments("/teams/g", """{"notes":{"source":{"meta":{"xref":null}}}}""")]
    [Arguments("/teams/g/notes", """{"source":{"meta":{"xref":null}}}""")]
    public async Task UnlinkPatchCreatesOneLocalDefaultWithoutCopyingTarget(string path, string patch)
    {
        const string model = """
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
              "attributes":{"color":{"type":"string","required":true,"default":"blue"}}}}}}}
            """;
        const string source = "/teams/g/notes/source";
        const string target = "/teams/g/notes/target";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, store);
        await Send(engine, RegistryAction.Replace, target, """{"color":"red"}""");
        await Send(engine, RegistryAction.Replace, source, $$$"""{"meta":{"xref":"{{{target}}}"}}""");
        var before = (await Send(engine, RegistryAction.Read, target)).Metadata!.RootElement.GetRawText();
        await Send(engine, RegistryAction.Patch, path, patch);

        var reopened = Create(model, store);
        var meta = (await Send(reopened, RegistryAction.Read, source + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.TryGetProperty("xref", out _)).IsFalse();
        var versions = (await Send(reopened, RegistryAction.Read, source + "/versions")).Metadata!.RootElement;
        var version = versions.EnumerateObject().Single();
        await Assert.That(version.Name).IsEqualTo(meta.GetProperty("defaultversionid").GetString());
        await Assert.That(version.Value.GetProperty("color").GetString()).IsEqualTo("blue");
        await Assert.That((await Send(reopened, RegistryAction.Read, target)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnlinkRestoresOriginalCreationTimeAndUsesCurrentModificationTime(bool deleteTarget)
    {
        const string source = "/teams/g/notes/source";
        const string target = "/teams/g/notes/target";
        var clock = new AliasClock(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var originalCreation = clock.Now;
        var engine = new RegistryEngine(new()
        {
            RegistryId = "alias-time",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            TimeProvider = clock
        }, new InMemoryRegistryPersistence(), new PermitPolicy());

        await Send(engine, RegistryAction.Replace, source, "{}");
        clock.Now = originalCreation.AddDays(1);
        await Send(engine, RegistryAction.Replace, target, "{}");
        clock.Now = originalCreation.AddDays(2);
        await Send(engine, RegistryAction.Patch, source + "/meta", $$"""{"xref":"{{target}}"}""");
        if (deleteTarget)
        {
            await Send(engine, RegistryAction.Delete, target);
        }

        clock.Now = originalCreation.AddDays(3);
        await Send(engine, RegistryAction.Patch, source + "/meta", """{"xref":null}""");
        var meta = (await Send(engine, RegistryAction.Read, source + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(originalCreation);
        await Assert.That(meta.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Now);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task UnlinkEpochUsesTheGreaterRetainedEpochAndTreatsADeletedTargetAsZero(
        bool raiseTarget, bool deleteTarget)
    {
        const string source = "/teams/g/notes/source";
        const string target = "/teams/g/notes/target";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, source, "{}");
        await Send(engine, RegistryAction.Replace, target, "{}");
        var raised = raiseTarget ? target : source;
        foreach (var label in new[] { "one", "two", "three" })
        {
            await Send(engine, RegistryAction.Patch, raised + "/meta", $$$"""{"labels":{"step":"{{{label}}}"}}""");
        }

        await Send(engine, RegistryAction.Patch, source + "/meta", $$"""{"xref":"{{target}}"}""");
        using var snapshot = await store.ReadSnapshotAsync();
        var sourceEpoch = ReadStoredEpoch(source);
        var targetEpoch = ReadStoredEpoch(target);
        await Assert.That(targetEpoch > sourceEpoch).IsEqualTo(raiseTarget);

        if (deleteTarget)
        {
            await Send(engine, RegistryAction.Delete, target);
        }

        await Send(engine, RegistryAction.Patch, source + "/meta", """{"xref":null}""");
        var meta = (await Send(engine, RegistryAction.Read, source + "/meta")).Metadata!.RootElement;
        await Assert.That(meta.GetProperty("epoch").GetInt32())
            .IsEqualTo(Math.Max(sourceEpoch, deleteTarget ? 0 : targetEpoch) + 1);

        int ReadStoredEpoch(string path) => snapshot.Find(path)!.Metadata.RootElement
            .GetProperty("attributes").GetProperty("epoch").GetInt32();
    }

    [Test]
    public async Task ClearingCrossReferenceCreatesFreshVersionWithoutResurrectingOldMetadata()
    {
        const string sourcePath = "/teams/g/notes/source";
        const string sourceVersions = sourcePath + "/versions";
        const string targetVersion = "/teams/g/notes/target/versions/1";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", """{"name":"target"}""");
        await Send(engine, RegistryAction.Replace, sourcePath, """{"versionid":"old-one","name":"must not reappear"}""");
        await Send(engine, RegistryAction.Post, sourcePath, """{"versionid":"old-two","name":"must not reappear either"}""");
        await Send(engine, RegistryAction.Patch, sourcePath + "/meta",
            """{"labels":{"previous":"source"},"defaultversionid":"old-one","defaultversionsticky":true}""");
        using var before = await store.ReadSnapshotAsync();
        await Assert.That(before.GetChildren(sourceVersions).Count()).IsEqualTo(2);
        var target = before.Find(targetVersion)!.Metadata.RootElement.GetRawText();

        await Send(engine, RegistryAction.Patch, sourcePath + "/meta", """{"xref":"/teams/g/notes/target"}""");
        using var converted = await store.ReadSnapshotAsync();
        await Assert.That(converted.GetChildren(sourceVersions)).IsEmpty();
        await Assert.That(converted.Find(targetVersion)!.Metadata.RootElement.GetRawText()).IsEqualTo(target);

        engine = Create(persistence: store);
        await Send(engine, RegistryAction.Patch, sourcePath + "/meta", """{"xref":null}""");
        var source = await Send(engine, RegistryAction.Read, sourcePath);
        await Assert.That(source.Metadata!.RootElement.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(source.Metadata.RootElement.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        var meta = await Send(engine, RegistryAction.Read, sourcePath + "/meta");
        await Assert.That(meta.Metadata!.RootElement.TryGetProperty("xref", out _)).IsFalse();
        await Assert.That(meta.Metadata.RootElement.TryGetProperty("labels", out _)).IsFalse();
        await Assert.That(meta.Metadata.RootElement.GetProperty("defaultversionsticky").GetBoolean()).IsFalse();
        await Assert.That(meta.Metadata.RootElement.GetProperty("epoch").GetInt32()).IsGreaterThan(0);
        var defaultId = meta.Metadata.RootElement.GetProperty("defaultversionid").GetString();
        var versions = (await Send(engine, RegistryAction.Read, sourceVersions)).Metadata!.RootElement;
        var onlyVersion = versions.EnumerateObject().Single();
        await Assert.That(onlyVersion.Name).IsEqualTo(defaultId);
        await Assert.That(onlyVersion.Value.GetProperty("isdefault").GetBoolean()).IsTrue();

        var targetUpdate = await Send(engine, RegistryAction.Patch, targetVersion, """{"name":"new target value"}""");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == targetUpdate.CorrelationId);
        var subjects = batch.Events.RootElement.EnumerateArray().Select(static item => item.GetProperty("subject").GetString()!).ToArray();
        await Assert.That(subjects).Contains(targetVersion, StringComparer.Ordinal);
        await Assert.That(subjects.Any(subject => subject == sourcePath || subject.StartsWith(sourcePath + "/", StringComparison.Ordinal)))
            .IsFalse();
        var afterTargetUpdate = (await Send(engine, RegistryAction.Read, sourcePath)).Metadata!.RootElement;
        await Assert.That(afterTargetUpdate.GetRawText()).IsEqualTo(source.Metadata.RootElement.GetRawText());
    }

    private sealed class AliasClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
