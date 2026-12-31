// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;
using XRegistry.Publication.Server;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Federation.Tests;

public sealed class HttpsDeploymentReceiverTests
{
    private static readonly DeploymentDescriptor EmptyDocument = new(0,
        "sha256:e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", null);

    [Test]
    [Arguments("channels", "channel", false)]
    [Arguments("snapshots", "snapshot", true)]
    [Arguments("objects", "object", true)]
    public async Task ImportedPublicationControlsRejectNewGrantsAndPreviouslyStagedWrites(
        string plural, string singular, bool document)
    {
        var definition = $$$"""{"singular":"{{{singular}}}","hasdocument":{{{(document ? "true" : "false")}}}}""";
        var ordinary = $$$"""{"singular":"team","resources":{"{{{plural}}}":{{{definition}}}}}""";
        var imported = $$$"""{"singular":"team","ximportresources":["/publications/{{{plural}}}"]}""";
        RegistryJson Model(string target) => RegistryJson.Parse($$$$"""
            {"groups":{"publications":{"singular":"publication","resources":{"{{{{plural}}}}":{{{{definition}}}}}},
              "teams":{{{{target}}}}}}
            """);
        var group = RegistryPath.Parse("/teams/team");
        var target = RegistryPath.Parse(group.ToXid() + "/" + plural + "/item/versions/v");
        var directory = Directory.CreateTempSubdirectory("xregistry-import-control-");
        try
        {
            var store = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(new()
            {
                RegistryId = "registry", PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(Model(ordinary))
            }, store, new AllowPolicy());
            var writer = new RegistryOperationContext(Caller("alice"));
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, writer);
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry", Binding = "https-deploy/1:team", StagingDirectory = directory.FullName
            });
            await receiver.ProvisionGrantAsync(new("alice", group, plural, ["item"], ["name"]));
            var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
            var original = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
            var begin = new DeploymentRequest.Begin(target, DeploymentMode.Create, document ? EmptyDocument : null);
            var stage = (HttpsDeploymentReply.Stage)await Send(receiver, begin);
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/modelsource"))
            {
                Metadata = Model(imported)
            }, writer);
            using var before = await store.ReadSnapshotAsync();
            var rejected = await Assert.That(async () =>
                await receiver.ProvisionGrantAsync(new("alice", group, plural, ["other"], ["name"])))
                .Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("invalid_request");
            await Assert.That((await Send(receiver, inspect) as HttpsDeploymentReply.Error)?.Code).IsEqualTo("policy_denied");
            await Assert.That((await Send(receiver, begin) as HttpsDeploymentReply.Error)?.Code).IsEqualTo("policy_denied");
            var append = new DeploymentRequest.Append(stage.Id, 0, new byte[] { 1 });
            await Assert.That((await Send(receiver, append) as HttpsDeploymentReply.Error)?.Code).IsEqualTo("policy_denied");
            var commit = new DeploymentRequest.Commit(stage.Id, original.Token!, RegistryJson.Parse("{}").RootElement);
            await Assert.That((await Send(receiver, commit, stage: stage) as HttpsDeploymentReply.Error)?.Code)
                .IsEqualTo("policy_denied");
            using var after = await store.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That(after.Find(target.ToXid())).IsNull();
            await Assert.That(await Send(receiver, new DeploymentRequest.Abort(target, stage.Id)))
                .IsEqualTo(new HttpsDeploymentReply.Aborted(true));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EmptyAndMetadataOnlyStagesCommitWithoutAnAppend(bool document)
    {
        using var fixture = new ReceiverFixture(document);
        var receiver = await fixture.StartAsync();
        var target = ReceiverFixture.Target;
        var inspect = new DeploymentRequest.InspectTarget(target, ["name", "contenttype"]);
        var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        var begin = new DeploymentRequest.Begin(target, DeploymentMode.Create, document ? EmptyDocument : null);
        var mismatch = await Send(receiver, begin with { Descriptor = document ? null : EmptyDocument });
        await Assert.That((mismatch as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error");
        var stage = (HttpsDeploymentReply.Stage)await Send(receiver, begin);
        await Assert.That(stage.NextOffset).IsEqualTo(0UL);
        var committed = (HttpsDeploymentReply.Committed)await Send(receiver,
            new DeploymentRequest.Commit(stage.Id, absent.Token!, RegistryJson.Parse("{}").RootElement), stage: stage);
        await Assert.That(committed.Created).IsTrue();
        await Assert.That(committed.Descriptor).IsEqualTo(begin.Descriptor);
        var retained = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        await Assert.That(retained.Descriptor).IsEqualTo(begin.Descriptor);
        await Assert.That(retained.Fields!["contenttype"].GetProperty("present").GetBoolean()).IsFalse();
        using var snapshot = await fixture.Store.ReadSnapshotAsync();
        await Assert.That(snapshot.Find(target.ToXid())!.HasDocument).IsEqualTo(document);
        await Assert.That((await Send(receiver, new DeploymentRequest.InspectStage(target, stage.Id))
            as HttpsDeploymentReply.Error)?.Code).IsEqualTo("stage_unavailable");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelChangeInvalidatesTheTokenBeforeRecheckingTheDescriptor(bool document)
    {
        using var fixture = new ReceiverFixture(document);
        var receiver = await fixture.StartAsync();
        var target = ReceiverFixture.Target;
        var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
        var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        var stage = (HttpsDeploymentReply.Stage)await Send(receiver,
            new DeploymentRequest.Begin(target, DeploymentMode.Create, document ? EmptyDocument : null));
        await fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/modelsource"))
        {
            Metadata = ReceiverFixture.Model(!document)
        }, fixture.Context);
        var current = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        await Assert.That(current.State).IsEqualTo(absent.State);
        await Assert.That(current.StateMarker).IsNotEqualTo(absent.StateMarker);
        using var before = await fixture.Store.ReadSnapshotAsync();
        var repeated = await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Create, stage.Descriptor));
        await Assert.That((repeated as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error");
        var commit = new DeploymentRequest.Commit(stage.Id, absent.Token!, RegistryJson.Parse("{}").RootElement);
        await Assert.That((await Send(receiver, commit, stage: stage) as HttpsDeploymentReply.Error)?.Code)
            .IsEqualTo("stale_precondition");
        await Assert.That(await Send(receiver, new DeploymentRequest.InspectStage(target, stage.Id))).IsEqualTo(stage);
        await Assert.That((await Send(receiver, commit with { Token = current.Token! }, stage: stage)
            as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error");
        using var after = await fixture.Store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(after.Find(target.ToXid())).IsNull();
        await Assert.That(await Send(receiver, new DeploymentRequest.InspectStage(target, stage.Id))).IsEqualTo(stage);
    }

    [Test]
    [Arguments(false, "unsupported_operation")]
    [Arguments(true, "limit_exceeded")]
    public async Task AppendChecksOffsetBeforeDescriptorAndRemainingCapacity(bool document, string expected)
    {
        using var fixture = new ReceiverFixture(document);
        var receiver = await fixture.StartAsync();
        var stage = (HttpsDeploymentReply.Stage)await Send(receiver,
            new DeploymentRequest.Begin(ReceiverFixture.Target, DeploymentMode.Create, document ? EmptyDocument : null));
        var append = new DeploymentRequest.Append(stage.Id, 1, new byte[] { 1 });
        await Assert.That(await Send(receiver, append)).IsEqualTo(new HttpsDeploymentReply.Error("offset_mismatch", null, null, 0));
        await Assert.That((await Send(receiver, append with { Offset = 0 }) as HttpsDeploymentReply.Error)?.Code)
            .IsEqualTo(expected);
        await Assert.That(await Send(receiver, new DeploymentRequest.InspectStage(stage.Target, stage.Id))).IsEqualTo(stage);
    }

    [Test]
    public async Task ConcurrentSameOffsetAppendsPublishOnlyTheFirstChunk()
    {
        using var fixture = new ReceiverFixture(true);
        var receiver = await fixture.StartAsync();
        var target = ReceiverFixture.Target;
        var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
        var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        byte[] bytes = [0xff, 0, 1];
        var descriptor = new DeploymentDescriptor(3, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), null);
        var stage = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Create, descriptor));
        fixture.Store.PauseNextPrepare();
        var first = Send(receiver, new DeploymentRequest.Append(stage.Id, 0, bytes)).AsTask();
        Task<HttpsDeploymentReply> second;
        try
        {
            await fixture.Store.Prepared.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = Send(receiver, new DeploymentRequest.Append(stage.Id, 0, new byte[] { 0, 1, 2 })).AsTask();
            await Assert.That(second.IsCompleted).IsFalse();
        }
        finally { fixture.Store.Release.TrySetResult(); }
        await Assert.That(await first).IsEqualTo(new HttpsDeploymentReply.Progress(3));
        await Assert.That(await second).IsEqualTo(new HttpsDeploymentReply.Error("offset_mismatch", null, null, 3));
        var committed = (HttpsDeploymentReply.Committed)await Send(receiver, new DeploymentRequest.Commit(stage.Id,
            absent.Token!, RegistryJson.Parse("{}").RootElement), stage: stage with { NextOffset = 3 });
        await Assert.That(committed.Descriptor).IsEqualTo(descriptor);
        await Assert.That(((HttpsDeploymentReply.Inspection)await Send(receiver, inspect)).Descriptor).IsEqualTo(descriptor);
    }

    [Test]
    [Arguments("alias")]
    [Arguments("readonly")]
    [Arguments("external")]
    public async Task DeploymentCannotWriteThroughAliasesOrReplaceReadOnlyOrExternalVersions(string scenario)
    {
        using var fixture = new ReceiverFixture(true);
        var receiver = await fixture.StartAsync(["name", "r", "rurl", "rbase64", "contenttype"]);
        var target = ReceiverFixture.Target;
        const string resource = "/gs/g/rs/r";
        const string local = "/gs/g/rs/local";
        var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
        if (scenario == "alias")
        {
            await fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(local + "/versions/v$details"))
            {
                Metadata = RegistryJson.Parse("""{"name":"original","r":"source"}""")
            }, fixture.Context);
            await fixture.Engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(resource + "$details"))
            {
                Metadata = RegistryJson.Parse("""{"meta":{"xref":"/gs/g/rs/local"}}""")
            }, fixture.Context);
        }
        else
        {
            var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
            var stage = (HttpsDeploymentReply.Stage)await Send(receiver,
                new DeploymentRequest.Begin(target, DeploymentMode.Create, EmptyDocument));
            await Assert.That(await Send(receiver, new DeploymentRequest.Commit(stage.Id, absent.Token!,
                RegistryJson.Parse("""{"name":"original"}""").RootElement), stage: stage)).IsTypeOf<HttpsDeploymentReply.Committed>();
            if (scenario == "external")
            {
                await fixture.Engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(target.ToXid() + "$details"))
                {
                    Metadata = RegistryJson.Parse("""{"rurl":"https://proxy.example/read-only"}""")
                }, fixture.Context);
            }
            else
            {
                using var snapshot = await fixture.Store.ReadSnapshotAsync();
                var record = snapshot.Find(resource)!;
                var envelope = JsonNode.Parse(record.Metadata.RootElement.GetRawText())!;
                envelope["attributes"]!["readonly"] = true;
                using var prepared = await fixture.Store.PrepareAsync(snapshot.Generation,
                    [RegistryMutation.Put(resource, RegistryJson.Parse(envelope.ToJsonString()))]);
                await prepared.CommitAsync();
            }
        }
        using var before = await fixture.Store.ReadSnapshotAsync();
        var events = (await fixture.Engine.ReadEventBatchesAsync(fixture.Context)).Count;
        var observed = await Send(receiver, inspect);
        if (scenario == "alias")
        {
            await Assert.That((observed as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error");
        }
        else
        {
            var locked = (HttpsDeploymentReply.Inspection)observed;
            await Assert.That(locked.Mode).IsNull();
            await Assert.That(locked.Token).IsNull();
            await Assert.That(locked.ComparisonUnavailable).IsEqualTo(scenario == "external");
        }
        var rejected = await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Replace, EmptyDocument));
        await Assert.That((rejected as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error");
        using var after = await fixture.Store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await fixture.Engine.ReadEventBatchesAsync(fixture.Context)).Count).IsEqualTo(events);
        var retained = after.Find(scenario == "alias" ? local + "/versions/v" : target.ToXid());
        await Assert.That(retained!.Metadata.RootElement.GetProperty("attributes").GetProperty("name").GetString()).IsEqualTo("original");
    }

    [Test]
    public async Task ServerAssignedIdsRejectExactDeploymentWithoutAllocatingAStage()
    {
        using var fixture = new ReceiverFixture(false, setVersionId: false);
        var receiver = await fixture.StartAsync();
        var target = ReceiverFixture.Target;
        using var before = await fixture.Store.ReadSnapshotAsync();
        var result = await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
        await Assert.That(result).IsEqualTo(new HttpsDeploymentReply.Error("validation_error", null, "versionid_not_allowed", null));
        using var after = await fixture.Store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(after.Find(target.ToXid())).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BinaryReplacementPreservesOmissionsAndNewVersionsRespectStickyDefaults(bool sticky)
    {
        using var fixture = new ReceiverFixture(true);
        var receiver = await fixture.StartAsync();
        var target = ReceiverFixture.Target;
        var next = RegistryPath.Parse("/gs/g/rs/r/versions/next");
        var resource = RegistryPath.Parse("/gs/g/rs/r");
        var meta = RegistryPath.Parse(resource.ToXid() + "/meta");
        const string channel = "/publications/team/channels/stable";
        var access = new PublicationRegistryAccess("http", "https://registry.example.test", new Dictionary<string, string>());
        var publications = new PublicationChannelStore(fixture.Store, access);
        var registryBytes = "{}"u8.ToArray();
        var registry = new PublicationByteDescriptor(new(access, "/publications/team/objects/registry/versions/content"),
            "sha256:" + Convert.ToHexString(SHA256.HashData(registryBytes)).ToLowerInvariant(), registryBytes.Length);
        var manifest = PublicationManifest.Create("urn:example:team", "assembled", "linked", registry, []);
        var original = await publications.PublishAsync(channel, manifest.GetExactBytes(),
            [new PublicationStoredObject(registry, registryBytes)], 0);

        async Task Publish(RegistryPath path, DeploymentMode mode, byte value, string metadata)
        {
            var current = (HttpsDeploymentReply.Inspection)await Send(receiver, new DeploymentRequest.InspectTarget(path, ["name"]));
            byte[] bytes = [value, 0, 255];
            var descriptor = new DeploymentDescriptor(3, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                mode == DeploymentMode.Create ? "application/octet-stream" : null);
            var stage = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(path, mode, descriptor));
            var progress = (HttpsDeploymentReply.Progress)await Send(receiver, new DeploymentRequest.Append(stage.Id, 0, bytes));
            var committed = (HttpsDeploymentReply.Committed)await Send(receiver,
                new DeploymentRequest.Commit(stage.Id, current.Token!, RegistryJson.Parse(metadata).RootElement),
                stage: stage with { NextOffset = progress.NextOffset });
            await Assert.That(committed.Target.ToXid()).IsEqualTo(path.ToXid());
            await Assert.That(committed.Descriptor).IsEqualTo(descriptor);
        }
        await Publish(target, DeploymentMode.Create, 1, """{"name":"retained"}""");
        await Publish(target, DeploymentMode.Replace, 2, "{}");
        var details = (await fixture.Engine.ExecuteAsync(new(RegistryAction.Read,
            RegistryPath.Parse(target.ToXid() + "$details")), fixture.Context)).Metadata!.RootElement;
        await Assert.That(details.GetProperty("name").GetString()).IsEqualTo("retained");
        await Assert.That(details.GetProperty("tier").GetString()).IsEqualTo("destination");
        await Assert.That(details.TryGetProperty("contenttype", out _)).IsFalse();
        if (sticky)
        {
            await fixture.Engine.ExecuteAsync(new(RegistryAction.Patch, meta)
            {
                Metadata = RegistryJson.Parse("""{"defaultversionid":"v"}""")
            }, fixture.Context);
        }
        await Publish(next, DeploymentMode.Create, 3, """{"name":"new"}""");
        var selected = (await fixture.Engine.ExecuteAsync(new(RegistryAction.Read, meta), fixture.Context)).Metadata!.RootElement;
        await Assert.That(selected.GetProperty("defaultversionsticky").GetBoolean()).IsEqualTo(sticky);
        await Assert.That(selected.GetProperty("defaultversionid").GetString()).IsEqualTo(sticky ? "v" : "next");
        var read = await fixture.Engine.ExecuteAsync(new(RegistryAction.Read, resource), fixture.Context);
        using var stream = read.Document!.OpenRead();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        await Assert.That(Convert.ToHexString(buffer.ToArray())).IsEqualTo(sticky ? "0200FF" : "0300FF");
        var reopened = await publications.OpenChannelAsync(channel);
        await Assert.That(reopened.GetExactBytes().SequenceEqual(original.GetExactBytes())).IsTrue();
    }

    [Test]
    public async Task GrantedDocumentFieldsCannotOverrideAStagedReplacement()
    {
        using var fixture = new ReceiverFixture(true);
        string[] fields = ["r", "rbase64", "rurl", "contenttype", "documenturl", "self", "versionid"];
        var receiver = await fixture.StartAsync(["name", .. fields]);
        var target = ReceiverFixture.Target;
        var inspect = new DeploymentRequest.InspectTarget(target, ["name", .. fields]);
        var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        var create = (HttpsDeploymentReply.Stage)await Send(receiver,
            new DeploymentRequest.Begin(target, DeploymentMode.Create, EmptyDocument));
        await Assert.That(await Send(receiver, new DeploymentRequest.Commit(create.Id, absent.Token!,
            RegistryJson.Parse("""{"name":"retained"}""").RootElement), stage: create)).IsTypeOf<HttpsDeploymentReply.Committed>();
        var current = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        await Assert.That(current.WritableFields.Single()).IsEqualTo("name");
        var replace = (HttpsDeploymentReply.Stage)await Send(receiver,
            new DeploymentRequest.Begin(target, DeploymentMode.Replace, EmptyDocument));
        using var before = await fixture.Store.ReadSnapshotAsync();
        foreach (var field in fields)
        {
            var input = RegistryJson.Parse(new JsonObject { ["name"] = "changed", [field] = field switch
            {
                "rbase64" => "AQ==",
                "contenttype" => "text/plain",
                "versionid" => "v",
                _ => "https://proxy.example/read-only"
            } }.ToJsonString());
            var result = await Send(receiver, new DeploymentRequest.Commit(replace.Id, current.Token!, input.RootElement),
                stage: replace);
            await Assert.That((result as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error").Because(field);
        }
        using var after = await fixture.Store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        await Assert.That(retained.Descriptor).IsEqualTo(EmptyDocument);
        await Assert.That(retained.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("retained");
    }

    [Test]
    public async Task MetadataOnlyResourceUrlIsWritableButSystemAndPublicationFieldsAreNot()
    {
        using var fixture = new ReceiverFixture(false);
        string[] prohibited = ["versionid", "rid", "self", "xid", "epoch", "isdefault", "createdat", "modifiedat",
            "ancestorid", "contenttype", "xref", "proxyurl", "channelid", "publication", "publicationid", "publicationurl"];
        var receiver = await fixture.StartAsync(["rurl", .. prohibited]);
        var target = ReceiverFixture.Target;
        var inspect = new DeploymentRequest.InspectTarget(target, ["rurl", .. prohibited]);
        var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        await Assert.That(absent.WritableFields.Single()).IsEqualTo("rurl");
        var stage = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
        var metadata = RegistryJson.Parse("""{"rurl":"https://remote.example/ordinary-metadata"}""").RootElement;
        await Assert.That(await Send(receiver, new DeploymentRequest.Commit(stage.Id, absent.Token!, metadata), stage: stage))
            .IsTypeOf<HttpsDeploymentReply.Committed>();
        var present = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
        await Assert.That(present.Fields!["rurl"].GetProperty("value").GetString()).IsEqualTo("https://remote.example/ordinary-metadata");
        await Assert.That(present.Mode).IsEqualTo(DeploymentMode.Replace);
        var replacement = (HttpsDeploymentReply.Stage)await Send(receiver,
            new DeploymentRequest.Begin(target, DeploymentMode.Replace, null));
        using var before = await fixture.Store.ReadSnapshotAsync();
        foreach (var field in prohibited)
        {
            var input = RegistryJson.Parse(new JsonObject { [field] = "untrusted" }.ToJsonString());
            var failure = await Send(receiver, new DeploymentRequest.Commit(replacement.Id, present.Token!, input.RootElement),
                stage: replacement);
            await Assert.That((failure as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error").Because(field);
        }
        using var after = await fixture.Store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That(await Send(receiver, new DeploymentRequest.InspectStage(target, replacement.Id))).IsEqualTo(replacement);
    }

    [Test]
    public async Task BeginCannotAllocateAStageThatWouldEvictALiveVersion()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-retention-");
        try
        {
            var store = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse("""
                    {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,"maxversions":1}}}}}
                    """))
            }, store, new AllowPolicy());
            var group = RegistryPath.Parse("/gs/g");
            var first = RegistryPath.Parse("/gs/g/rs/r/versions/v1");
            var next = RegistryPath.Parse("/gs/g/rs/r/versions/v2");
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(Caller("alice")));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry", Binding = "https-deploy/1:retention", StagingDirectory = directory.FullName
            });
            await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]));
            var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, new DeploymentRequest.InspectTarget(first, ["name"]));
            var stage = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(first, DeploymentMode.Create, null));
            await Assert.That(await Send(receiver, new DeploymentRequest.Commit(stage.Id, absent.Token!,
                RegistryJson.Parse("""{"name":"live"}""").RootElement), stage: stage)).IsTypeOf<HttpsDeploymentReply.Committed>();
            using var before = await store.ReadSnapshotAsync();
            var files = directory.GetFiles().Select(file => file.Name).ToArray();
            var rejected = await Send(receiver, new DeploymentRequest.Begin(next, DeploymentMode.Create, null));
            await Assert.That((rejected as HttpsDeploymentReply.Error)?.Code).IsEqualTo("validation_error");
            using var after = await store.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That(after.Find(first.ToXid())!.Metadata.RootElement.GetProperty("attributes").GetProperty("name").GetString())
                .IsEqualTo("live");
            await Assert.That(after.Find(next.ToXid())).IsNull();
            await Assert.That(directory.GetFiles().Select(file => file.Name).ToArray()).IsEquivalentTo(files, StringComparer.Ordinal);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InspectionKeepsItsVersionFingerprintAcrossAConcurrentWrite(bool exceedsComparisonLimit)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-inspection-");
        try
        {
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var policy = new AllowPolicy();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""))
            }, new InMemoryRegistryPersistence(), policy);
            var caller = new RegistryOperationContext(Caller("alice"));
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, caller);
            var previous = "old"u8.ToArray();
            var current = exceedsComparisonLimit ? "long"u8.ToArray() : "new"u8.ToArray();
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "https-deploy/1:inspection",
                StagingDirectory = directory.FullName,
                MaxDocumentBytes = 3,
                MaxChunkBytes = 3
            });
            _ = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]) { AllowReplace = true });
            var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
            var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
            var stage = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(target,
                DeploymentMode.Create, Describe(previous, "application/octet-stream")));
            await Assert.That(await Send(receiver, new DeploymentRequest.Append(stage.Id, 0, previous)))
                .IsEqualTo(new HttpsDeploymentReply.Progress(3));
            await Assert.That(await Send(receiver, new DeploymentRequest.Commit(stage.Id, absent.Token!,
                RegistryJson.Parse("""{"name":"previous"}""").RootElement), stage: stage with { NextOffset = 3 }))
                .IsTypeOf<HttpsDeploymentReply.Committed>();
            policy.BeforeAuthorize = async (access, path) =>
            {
                if (access != RegistryAccess.Read || path != target) { return; }
                policy.BeforeAuthorize = null;
                await WriteAsync(current, "current", "text/plain");
            };

            var inspection = await Send(receiver, inspect);
            await Assert.That(inspection is HttpsDeploymentReply.Inspection).IsTrue()
                .Because((inspection as HttpsDeploymentReply.Error)?.Code ?? "An inspection is required");
            var pinned = (HttpsDeploymentReply.Inspection)inspection;
            await Assert.That(pinned.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("previous");
            await Assert.That(pinned.ComparisonUnavailable).IsFalse();
            await Assert.That(pinned.Descriptor).IsEqualTo(Describe(previous, "application/octet-stream"));
            var fresh = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
            await Assert.That(fresh.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("current");
            await Assert.That(fresh.ComparisonUnavailable).IsEqualTo(exceedsComparisonLimit);
            await Assert.That(fresh.Descriptor).IsEqualTo(exceedsComparisonLimit ? null : Describe(current, "text/plain"));

            async ValueTask WriteAsync(byte[] bytes, string name, string contentType)
            {
                using var document = new MemoryStream(bytes, writable: false);
                _ = await engine.ExecuteAsync(new(RegistryAction.Replace, target)
                {
                    Metadata = RegistryJson.Parse($$"""{"name":"{{name}}"}"""),
                    Document = document,
                    ContentType = contentType
                }, caller);
            }

            static DeploymentDescriptor Describe(byte[] bytes, string contentType) =>
                new((ulong)bytes.Length, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), contentType);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task CommitAndAbortSerializeForTheSameStage(bool abortFirst, bool separateReceivers)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-abort-race-");
        try
        {
            var persistence = new DeploymentPrepareBarrier(new InMemoryRegistryPersistence());
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var options = new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            };
            var engine = new RegistryEngine(options, persistence, new AllowPolicy());
            var caller = new RegistryOperationContext(Caller("alice"));
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, caller);
            using var receiver = Open(engine, directory.FullName);
            using var peer = separateReceivers ? Open(new RegistryEngine(options, persistence, new AllowPolicy()),
                directory.CreateSubdirectory("peer").FullName) : null;
            _ = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]));
            var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
            var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
            var stage = (HttpsDeploymentReply.Stage)await Send(receiver,
                new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
            var abort = new DeploymentRequest.Abort(target, stage.Id);
            var commit = new DeploymentRequest.Commit(stage.Id, absent.Token!,
                RegistryJson.Parse("""{"name":"published"}""").RootElement);
            var peerCommit = peer is not null && abortFirst
                ? commit with { Token = ((HttpsDeploymentReply.Inspection)await Send(peer, inspect)).Token! }
                : commit;

            Task<HttpsDeploymentReply> Start(HttpsDeploymentReceiver host, bool aborting) => aborting
                ? Send(host, abort).AsTask()
                : Send(host, ReferenceEquals(host, peer) ? peerCommit : commit, stage: stage).AsTask();
            persistence.PauseNextPrepare();
            var first = Start(receiver, abortFirst);
            Task<HttpsDeploymentReply> second;
            bool waitedForFirst;
            try
            {
                await persistence.Prepared.Task.WaitAsync(TimeSpan.FromSeconds(10));
                second = Start(peer ?? receiver, !abortFirst);
                waitedForFirst = !second.IsCompleted;
                if (separateReceivers) { _ = await second.WaitAsync(TimeSpan.FromSeconds(10)); }
            }
            finally
            {
                persistence.Release.TrySetResult();
            }

            var firstReply = await first;
            var secondReply = await second;
            var abortWon = separateReceivers ? !abortFirst : abortFirst;
            var winner = separateReceivers ? secondReply : firstReply;
            var loser = separateReceivers ? firstReply : secondReply;
            if (abortWon)
            {
                await Assert.That(winner).IsEqualTo(new HttpsDeploymentReply.Aborted(true));
            }
            else
            {
                await Assert.That((winner as HttpsDeploymentReply.Committed)?.Target).IsEqualTo(target);
            }
            if (separateReceivers)
            {
                await Assert.That((loser as HttpsDeploymentReply.Error)?.Code).IsEqualTo("conflict");
            }
            else
            {
                await Assert.That(waitedForFirst).IsTrue();
                if (abortWon)
                {
                    await Assert.That((loser as HttpsDeploymentReply.Error)?.Code).IsEqualTo("stage_unavailable");
                }
                else
                {
                    await Assert.That(loser).IsEqualTo(new HttpsDeploymentReply.Aborted(false));
                }
            }
            await Assert.That(await Send(receiver, abort)).IsEqualTo(new HttpsDeploymentReply.Aborted(false));
            var replay = await Send(receiver, commit, stage: stage);
            await Assert.That((replay as HttpsDeploymentReply.Error)?.Code).IsEqualTo("stage_unavailable");
            var final = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
            await Assert.That(final.State).IsEqualTo(abortWon ? "resource_absent" : "version_present");
            if (!abortWon)
            {
                var stored = await engine.ExecuteAsync(new(RegistryAction.Read, target), caller);
                await Assert.That(stored.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("published");
            }

            static HttpsDeploymentReceiver Open(RegistryEngine engine, string directory) => new(engine, new()
            {
                Registry = "registry",
                Binding = "https-deploy/1:abort-race",
                StagingDirectory = directory
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task MqttTopicsKeepTheirExactGrantGenerationAcrossStoreReopenAndCannotBeReused()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-topic-history-");
        try
        {
            var storePath = directory.CreateSubdirectory("store").FullName;
            var staging = directory.CreateSubdirectory("staging").FullName;
            var group = RegistryPath.Parse("/gs/g");
            var settings = new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            };
            const string binding = "xreg-deploy/1:test";
            var clock = new TestClock();
            var first = new HttpsDeploymentGrantOptions("alice", group, "rs", ["a"], ["name"]);
            var second = new HttpsDeploymentGrantOptions("alice", group, "rs", ["b"], ["name"]);
            var topics = new MqttDeploymentTopics("broker-a", "grant/alice/request", "grant/alice/reply");
            HttpsDeploymentGrantHandle grant;

            using (var files = LocalFileStore.Initialize(storePath))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var engine = Open(persistence);
                await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(Caller("alice")));
                using var receiver = Receiver(engine);
                grant = await receiver.ProvisionMqttGrantAsync(first, topics);
                using var before = await persistence.ReadSnapshotAsync();
                var collision = await Assert.That(async () =>
                    await receiver.ProvisionMqttGrantAsync(second, topics with { Request = topics.Reply, Reply = "grant/other/reply" }))
                    .Throws<RegistryException>();
                await Assert.That(collision!.Diagnostic.Code).IsEqualTo("conflict");
                using var after = await persistence.ReadSnapshotAsync();
                await Assert.That(after.Generation).IsEqualTo(before.Generation);
            }

            using var reopened = LocalFileStore.Open(storePath);
            using var restored = new LocalRegistryPersistence(reopened);
            using var current = Receiver(Open(restored));
            using (var snapshot = await restored.ReadSnapshotAsync())
            {
                var resolved = MqttDeploymentTopics.FindActive(snapshot, topics.BrokerIdentity, topics.Request);
                await Assert.That(resolved?.Topics).IsEqualTo(topics);
                await Assert.That(resolved?.Owner).IsEqualTo(new DeploymentStageOwner(
                    "registry", binding, "alice", grant.Id, grant.Generation));
                await Assert.That(MqttDeploymentTopics.FindActive(snapshot, topics.BrokerIdentity, topics.Reply)).IsNull();
                await Assert.That(MqttDeploymentTopics.FindActive(snapshot, "broker-b", topics.Request)).IsNull();
                await Assert.That(MqttDeploymentTopics.FindActive(snapshot, topics.BrokerIdentity, "grant/Alice/request")).IsNull();
            }
            var request = new DeploymentRequest.Limits();
            var payload = MqttDeploymentRequest.Encode(request, current.ControlLimits, current.MaxChunkBytes);
            var (requestFrame, correlation) = MqttPublishPacket.EncodeDeploymentRequest(topics.Request, topics.Reply, 1, 10, payload, 4096);
            var delivery = MqttPublishPacket.Decode(requestFrame, 4096, 0);
            var replies = new List<byte[]>();
            var resolutions = 0;
            bool expire = false;
            bool revoke = false;
            await Assert.That(await Dispatch(delivery with { Properties = delivery.Properties with { ResponseTopic = "foreign/reply" } }))
                .IsFalse();
            await Assert.That(await Dispatch(delivery, TimeSpan.FromSeconds(10))).IsFalse();
            await Assert.That(resolutions).IsEqualTo(0);
            var limitError = new HttpsDeploymentReply.Error("limit_exceeded", null, null, null);
            var minimum = MqttPublishPacket.EncodeDeploymentReply(delivery.Properties, topics.Request, topics.Reply,
                2, 10, HttpsDeploymentResponse.EncodeMqtt(limitError, new()), 4096).Length;
            var overflow = await Assert.That(async () => await Dispatch(delivery, capacity: minimum - 1)).Throws<RegistryException>();
            await Assert.That(overflow!.Diagnostic.Code).IsEqualTo("byte_limit");
            await Assert.That(replies).IsEmpty();
            await Assert.That(await Dispatch(delivery)).IsTrue();
            var reply = MqttPublishPacket.Decode(replies.Single(), 4096, 0);
            await Assert.That(MqttDeploymentReply.Decode(request, reply.Properties, topics.Reply, correlation, 10,
                reply.Payload.Span, new()) is HttpsDeploymentReply.Limits).IsTrue();
            expire = true;
            await Assert.That(await Dispatch(delivery)).IsFalse();
            expire = false;
            revoke = true;
            await Assert.That(await Dispatch(delivery)).IsFalse();
            await Assert.That(await Dispatch(delivery)).IsFalse();
            await Assert.That(resolutions).IsEqualTo(4);
            await Assert.That(replies.Count).IsEqualTo(1);
            using (var revoked = await restored.ReadSnapshotAsync())
            {
                await Assert.That(MqttDeploymentTopics.FindActive(revoked, topics.BrokerIdentity, topics.Request)).IsNull();
            }
            var retired = await Assert.That(async () => await current.ProvisionMqttGrantAsync(second, topics))
                .Throws<RegistryException>();
            await Assert.That(retired!.Diagnostic.Code).IsEqualTo("conflict");
            var replacement = await current.ProvisionMqttGrantAsync(second, topics with { BrokerIdentity = "broker-b" });
            await Assert.That(replacement.Generation).IsNotEqualTo(grant.Generation);

            RegistryEngine Open(IRegistryPersistence persistence) => new(settings, persistence, new AllowPolicy());
            HttpsDeploymentReceiver Receiver(RegistryEngine engine) => new(engine, new()
            {
                Registry = "registry",
                Binding = binding,
                StagingDirectory = staging,
                TimeProvider = clock
            });
            ValueTask<bool> Dispatch(MqttPublishPacket packet, TimeSpan queued = default, int capacity = 4096) => current.DispatchMqttAsync(packet, topics.BrokerIdentity,
                2, capacity, Resolve, (frame, _) =>
                {
                    replies.Add(frame.ToArray());
                    return ValueTask.CompletedTask;
                }, queued, CancellationToken.None);
            async ValueTask<ClaimsPrincipal?> Resolve(DeploymentStageOwner owner, CancellationToken token)
            {
                resolutions++;
                if (owner.GrantGeneration != grant.Generation || owner.Principal != "alice")
                {
                    throw new InvalidOperationException("The dispatcher resolved a grant from untrusted message data.");
                }
                if (expire) { clock.Advance(TimeSpan.FromSeconds(10)); }
                if (revoke) { await Assert.That(await current.RevokeGrantAsync(grant, token)).IsTrue(); }
                return Caller(owner.Principal);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task MqttCommitPreparesABoundedReplyBeforePublishingOrConsumingTheStage()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-deployment-");
        try
        {
            const string requestTopic = "deployment/alice/request";
            const string replyTopic = "deployment/alice/reply";
            var requestProperties = new MqttPublishProperties(requestTopic, 1, false, replyTopic, new byte[16],
                10, "application/json", 1, []);
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var persistence = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            }, persistence, new AllowPolicy());
            var caller = Caller("alice");
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(caller));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "xreg-deploy/1:test",
                StagingDirectory = directory.FullName
            });
            var grant = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]));
            var other = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["other"], ["name"])
            { MaxDocumentBytes = 1 });
            var denied = new HttpsDeploymentReply.Error("policy_denied", null, null, null);
            await Assert.That(await SendMqtt(new DeploymentRequest.InspectTarget(target, ["name"]), asGrant: other))
                .IsEqualTo(denied);
            await Assert.That(((HttpsDeploymentReply.Limits)await SendMqtt(new DeploymentRequest.Limits(), asGrant: other))
                .MaxDocumentBytes).IsEqualTo(1UL);
            var observed = (HttpsDeploymentReply.Inspection)await SendMqtt(new DeploymentRequest.InspectTarget(target, ["name"]));
            var stage = (HttpsDeploymentReply.Stage)await SendMqtt(new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
            await Assert.That(await SendMqtt(new DeploymentRequest.Append(stage.Id, 1, new byte[] { 1 })))
                .IsEqualTo(new HttpsDeploymentReply.Error("offset_mismatch", null, null, 0));
            await Assert.That(await SendMqtt(new DeploymentRequest.Append(stage.Id, 0, new byte[] { 1 })))
                .IsEqualTo(new HttpsDeploymentReply.Error("unsupported_operation", null, null, null));
            var commit = new DeploymentRequest.Commit(stage.Id, observed.Token!,
                RegistryJson.Parse("""{"name":"bounded"}""").RootElement);
            await Assert.That(await SendMqtt(commit with { Metadata = InvalidName() }, attempt: stage))
                .IsEqualTo(InvalidNameReply);
            await Assert.That(await SendMqtt(commit, asGrant: other))
                .IsEqualTo(new HttpsDeploymentReply.Error("stage_unavailable", null, null, null));
            var expectedError = new HttpsDeploymentReply.Error("limit_exceeded", null, null, null);
            var errorSize = MqttPublishPacket.EncodeDeploymentReply(requestProperties, requestTopic, replyTopic,
                1, 10, HttpsDeploymentResponse.EncodeMqtt(expectedError, new()), 4096).Length;
            using var before = await persistence.ReadSnapshotAsync();

            var tooSmall = await Assert.That(async () => await SendMqtt(commit, errorSize - 1)).Throws<RegistryException>();
            await Assert.That(tooSmall!.Diagnostic.Code).IsEqualTo("byte_limit");
            var rejected = await SendMqtt(commit, errorSize);
            await Assert.That(rejected).IsEqualTo(expectedError);
            using var after = await persistence.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That(after.Find(target.ToXid())).IsNull();
            var retained = (HttpsDeploymentReply.Stage)await SendMqtt(new DeploymentRequest.InspectStage(target, stage.Id));
            await Assert.That(retained.Id).IsEqualTo(stage.Id);

            var committed = (HttpsDeploymentReply.Committed)await SendMqtt(commit, attempt: stage);
            await Assert.That(committed.Created).IsTrue();
            using var stored = await persistence.ReadSnapshotAsync();
            await Assert.That(stored.Find(target.ToXid())).IsNotNull();
            var duplicate = await SendMqtt(commit, attempt: stage);
            await Assert.That(duplicate).IsEqualTo(new HttpsDeploymentReply.Error("stage_unavailable", null, null, null));
            await Assert.That(await receiver.RevokeGrantAsync(grant)).IsTrue();
            await Assert.That(await SendMqtt(new DeploymentRequest.Limits())).IsEqualTo(denied);
            await Assert.That(((HttpsDeploymentReply.Limits)await SendMqtt(new DeploymentRequest.Limits(), asGrant: other))
                .MaxDocumentBytes).IsEqualTo(1UL);

            async ValueTask<HttpsDeploymentReply> SendMqtt(DeploymentRequest request, int replyLimit = 4096,
                HttpsDeploymentReply.Stage? attempt = null, HttpsDeploymentGrantHandle? asGrant = null)
            {
                var payload = MqttDeploymentRequest.Encode(request, receiver.ControlLimits, receiver.MaxChunkBytes);
                var decoded = MqttDeploymentRequest.Decode(payload, receiver.ControlLimits, receiver.MaxChunkBytes);
                var reply = await receiver.ExecuteMqttAsync(decoded, caller, "alice", asGrant ?? grant, replyTopic, replyLimit,
                    CancellationToken.None);
                _ = MqttPublishPacket.EncodeDeploymentReply(requestProperties, requestTopic, replyTopic, 1, 10, reply, replyLimit);
                return HttpsDeploymentReply.DecodeMqtt(request, reply, receiver.ControlLimits, attempt);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task OpcUaCommitChecksTheResultStringBudgetBeforePublishing()
    {
        var staging = Directory.CreateTempSubdirectory("xregistry-ua-deployment-");
        try
        {
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var persistence = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            }, persistence, new AllowPolicy());
            var caller = Caller("alice");
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(caller));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "opcua-deploy/1:test",
                StagingDirectory = staging.FullName
            });
            _ = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]));
            var observed = (HttpsDeploymentReply.Inspection)await SendUa(new DeploymentRequest.InspectTarget(target, ["name"]));
            var stage = (HttpsDeploymentReply.Stage)await SendUa(new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
            var commit = new DeploymentRequest.Commit(stage.Id, observed.Token!, RegistryJson.Parse("{}").RootElement);
            await Assert.That(await SendUa(commit with { Metadata = InvalidName() }, attempt: stage))
                .IsEqualTo(InvalidNameReply);
            var expected = new HttpsDeploymentReply.Error("limit_exceeded", null, null, null);
            var expectedBytes = OpcUaDeploymentReply.Encode(expected, new()).Result.Length;
            using var before = await persistence.ReadSnapshotAsync();

            var tooSmall = await Assert.That(async () => await SendUa(commit, expectedBytes - 1, stage)).Throws<RegistryException>();
            await Assert.That(tooSmall!.Diagnostic.Code).IsEqualTo("byte_limit");
            var rejected = await SendUa(commit, expectedBytes, stage);
            await Assert.That(rejected).IsEqualTo(expected);
            using var after = await persistence.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That(after.Find(target.ToXid())).IsNull();
            await Assert.That(await SendUa(new DeploymentRequest.InspectStage(target, stage.Id)) is HttpsDeploymentReply.Stage).IsTrue();

            var written = (HttpsDeploymentReply.Committed)await SendUa(commit, attempt: stage);
            await Assert.That(written.Created).IsTrue();
            await Assert.That(written.Target.ToXid()).IsEqualTo(target.ToXid());
            await Assert.That(await SendUa(commit, attempt: stage))
                .IsEqualTo(new HttpsDeploymentReply.Error("stage_unavailable", null, null, null));

            async ValueTask<HttpsDeploymentReply> SendUa(DeploymentRequest request, int limit = 4096,
                HttpsDeploymentReply.Stage? attempt = null)
            {
                var response = await receiver.ExecuteOpcUaAsync(request, caller, "alice", limit, CancellationToken.None);
                return OpcUaDeploymentReply.Decode(request, 0, response.StatusCode, response.Result, receiver.ControlLimits, attempt);
            }
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReceiverResumesDurableUploadAndConsumesStageOnlyAfterAuthorizedCommit()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-receiver-");
        try
        {
            var storePath = Directory.CreateDirectory(Path.Combine(directory.FullName, "store")).FullName;
            var stagingPath = Directory.CreateDirectory(Path.Combine(directory.FullName, "staging")).FullName;
            const string binding = "https-deploy/1:entry";
            var model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""));
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var options = new RegistryEngineOptions { RegistryId = "registry", PublicRoot = new("https://registry.example.test"), Model = model };
            var bounds = new HttpsDeploymentReply.Limits(8, 2, 4096, 8, 1, 120, 60);
            var bytes = new byte[] { 0xff, 0x00, 0x0a };
            var descriptor = new DeploymentDescriptor(3, "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                "application/octet-stream");
            var begin = new DeploymentRequest.Begin(target, DeploymentMode.Create, descriptor);
            var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
            string previousToken;
            HttpsDeploymentReply.Stage admitted;
            using (var files = LocalFileStore.Initialize(storePath))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var engine = new RegistryEngine(options, persistence, new AllowPolicy());
                await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(Caller("alice")));
                foreach (var (subject, id) in new[] { ("alice", "r"), ("bob", "other") })
                {
                    using var snapshot = await persistence.ReadSnapshotAsync();
                    var scope = new DeploymentGrantScope("registry", binding, subject, group, "rs",
                        new HashSet<string> { id }, new HashSet<DeploymentMode> { DeploymentMode.Create, DeploymentMode.Replace },
                        new HashSet<string> { "name" }, 8);
                    var grant = DeploymentGrants.Provision(snapshot, model, scope, CancellationToken.None);
                    using var prepared = await persistence.PrepareAsync(snapshot.Generation, [grant.Change]);
                    _ = await prepared.CommitAsync();
                }

                using var receiver = Open(engine);
                var noAuthentication = await receiver.ExecuteAsync(new DeploymentRequest.Limits(), new ClaimsPrincipal(),
                    "alice", CancellationToken.None);
                await Assert.That(noAuthentication.Status).IsEqualTo(401);
                var limits = (HttpsDeploymentReply.Limits)await Send(receiver, new DeploymentRequest.Limits());
                await Assert.That(limits).IsEqualTo(bounds);
                previousToken = ((HttpsDeploymentReply.Inspection)await Send(receiver, inspect)).Token!;
                admitted = (HttpsDeploymentReply.Stage)await Send(receiver, begin);
                await Assert.That(await Send(receiver, begin)).IsEqualTo(admitted);
                var quota = await receiver.ExecuteAsync(begin with { Target = RegistryPath.Parse(target.ToXid() + "2") },
                    Caller("alice"), "alice", CancellationToken.None);
                await Assert.That(quota.Status).IsEqualTo(429);
                var write = new DeploymentRequest.Append(admitted.Id, 0, bytes.AsMemory(0, 2));
                var other = (HttpsDeploymentReply.Error)await Send(receiver, write, subject: "bob");
                await Assert.That(other.Code).IsEqualTo("stage_unavailable");
                await Assert.That(other.NextOffset).IsNull();
                await Assert.That(await Send(receiver, write)).IsEqualTo(new HttpsDeploymentReply.Progress(2));
            }

            using var reopened = LocalFileStore.Open(storePath);
            using var retained = new LocalRegistryPersistence(reopened);
            using var resumed = Open(new RegistryEngine(options, retained, new AllowPolicy()));
            var observed = (HttpsDeploymentReply.Stage)await Send(resumed, new DeploymentRequest.InspectStage(target, null));
            await Assert.That(observed).IsEqualTo(admitted with { NextOffset = 2 });
            var mismatch = (HttpsDeploymentReply.Error)await Send(resumed, new DeploymentRequest.Append(admitted.Id, 0, bytes.AsMemory(0, 2)));
            await Assert.That(mismatch.NextOffset).IsEqualTo((ulong?)2);
            await Assert.That(await Send(resumed, new DeploymentRequest.Append(admitted.Id, 2, bytes.AsMemory(2))))
                .IsEqualTo(new HttpsDeploymentReply.Progress(3));
            var metadata = RegistryJson.Parse("""{"name":"deployed"}""");
            var previous = new DeploymentRequest.Commit(admitted.Id, previousToken, metadata.RootElement);
            var rejected = (HttpsDeploymentReply.Error)await Send(resumed, previous);
            await Assert.That(rejected.Code).IsEqualTo("invalid_request");
            var fresh = (HttpsDeploymentReply.Inspection)await Send(resumed, inspect);
            var commit = previous with { Token = fresh.Token! };
            await Assert.That(await Send(resumed, commit with { Metadata = InvalidName() }, stage: observed with { NextOffset = 3 }))
                .IsEqualTo(InvalidNameReply);
            var result = (HttpsDeploymentReply.Committed)await Send(resumed, commit, stage: observed with { NextOffset = 3 });
            await Assert.That(result.Created).IsTrue();
            await Assert.That(result.Descriptor).IsEqualTo(descriptor);
            var alreadyConsumed = (HttpsDeploymentReply.Error)await Send(resumed, commit);
            await Assert.That(alreadyConsumed.Code).IsEqualTo("stage_unavailable");
            var final = (HttpsDeploymentReply.Inspection)await Send(resumed, inspect);
            await Assert.That(final.Descriptor).IsEqualTo(descriptor);
            await Assert.That(final.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("deployed");
            var replacement = (HttpsDeploymentReply.Stage)await Send(resumed, begin with { Mode = DeploymentMode.Replace });
            var abort = new DeploymentRequest.Abort(target, replacement.Id);
            await Assert.That(await Send(resumed, abort)).IsEqualTo(new HttpsDeploymentReply.Aborted(true));
            await Assert.That(await Send(resumed, abort)).IsEqualTo(new HttpsDeploymentReply.Aborted(false));
            var afterAbort = (HttpsDeploymentReply.Error)await Send(resumed,
                new DeploymentRequest.Commit(replacement.Id, final.Token!, metadata.RootElement));
            await Assert.That(afterAbort.Code).IsEqualTo("stage_unavailable");
            await Assert.That(Directory.EnumerateFiles(stagingPath, "*.part").Any()).IsFalse();

            var oldPending = (HttpsDeploymentReply.Stage)await Send(resumed, begin with { Mode = DeploymentMode.Replace });
            _ = await Send(resumed, new DeploymentRequest.Append(oldPending.Id, 0, bytes.AsMemory(0, 2)));
            var orphan = Path.Combine(stagingPath, new string('a', 48) + ".part");
            var unrelated = Path.Combine(stagingPath, "not-a-stage.part");
            await File.WriteAllBytesAsync(orphan, bytes);
            await File.WriteAllBytesAsync(unrelated, bytes);
            await Assert.That(await resumed.InvalidateAfterRestoreAsync()).IsEqualTo(1);
            await Assert.That(await resumed.InvalidateAfterRestoreAsync()).IsEqualTo(0);
            var afterRestore = (HttpsDeploymentReply.Error)await Send(resumed,
                new DeploymentRequest.Commit(oldPending.Id, final.Token!, metadata.RootElement));
            await Assert.That(afterRestore.Code).IsEqualTo("stage_unavailable");
            await Assert.That(File.Exists(Path.Combine(stagingPath, oldPending.Id + ".part"))).IsFalse();
            await Assert.That(File.Exists(orphan)).IsFalse();
            await Assert.That(File.Exists(unrelated)).IsTrue();
            var retainedTarget = (HttpsDeploymentReply.Inspection)await Send(resumed, inspect);
            await Assert.That(retainedTarget.Descriptor).IsEqualTo(descriptor);
            await Assert.That(retainedTarget.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("deployed");
            var newPending = (HttpsDeploymentReply.Stage)await Send(resumed, begin with { Mode = DeploymentMode.Replace });
            await Assert.That(newPending.Id).IsNotEqualTo(oldPending.Id);
            var oldToken = (HttpsDeploymentReply.Error)await Send(resumed,
                new DeploymentRequest.Commit(newPending.Id, final.Token!, metadata.RootElement));
            await Assert.That(oldToken.Code).IsEqualTo("invalid_request");
            await Assert.That(await Send(resumed, new DeploymentRequest.Abort(target, newPending.Id)))
                .IsEqualTo(new HttpsDeploymentReply.Aborted(true));

            HttpsDeploymentReceiver Open(RegistryEngine engine) =>
                new(engine, "registry", binding, stagingPath, bounds, 2, 16, TimeProvider.System);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReopeningAnActualBackupDoesNotLetAnOldStagePublishAfterRestoreInvalidation()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-backup-");
        try
        {
            var livePath = Directory.CreateDirectory(Path.Combine(directory.FullName, "live")).FullName;
            var backupPath = Directory.CreateDirectory(Path.Combine(directory.FullName, "backup")).FullName;
            var stagingPath = Directory.CreateDirectory(Path.Combine(directory.FullName, "staging")).FullName;
            var otherStagingPath = Directory.CreateDirectory(Path.Combine(directory.FullName, "other-staging")).FullName;
            var model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
            var configuration = new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = model
            };
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var otherTarget = RegistryPath.Parse("/gs/g/rs/other/versions/v");
            var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
            var initial = RegistryJson.Parse("""{"name":"before-backup"}""");
            var replacement = RegistryJson.Parse("""{"name":"after-backup"}""");
            HttpsDeploymentReply.Stage pending;
            HttpsDeploymentReply.Stage otherPending;
            DeploymentRequest.Commit replace;

            using (var files = LocalFileStore.Initialize(livePath))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var engine = OpenEngine(persistence);
                await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(Caller("alice")));
                using var receiver = OpenReceiver(engine);
                using var otherReceiver = OpenReceiver(engine, other: true);
                _ = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]) { AllowReplace = true });
                _ = await otherReceiver.ProvisionGrantAsync(new("alice", group, "rs", ["other"], ["name"]));
                var observed = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
                var create = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
                _ = await Send(receiver, new DeploymentRequest.Commit(create.Id, observed.Token!, initial.RootElement), stage: create);
                observed = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
                pending = (HttpsDeploymentReply.Stage)await Send(receiver, new DeploymentRequest.Begin(target, DeploymentMode.Replace, null));
                otherPending = (HttpsDeploymentReply.Stage)await Send(otherReceiver,
                    new DeploymentRequest.Begin(otherTarget, DeploymentMode.Create, null));
                _ = await files.CreateBackupAsync(backupPath);

                replace = new DeploymentRequest.Commit(pending.Id, observed.Token!, replacement.RootElement);
                var committed = (HttpsDeploymentReply.Committed)await Send(receiver, replace, stage: pending);
                await Assert.That(committed.Created).IsFalse();
                var latest = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
                await Assert.That(latest.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("after-backup");
            }

            using var restored = LocalFileStore.Open(backupPath);
            using var restoredPersistence = new LocalRegistryPersistence(restored);
            var restoredEngine = OpenEngine(restoredPersistence);
            using var recovered = OpenReceiver(restoredEngine);
            using var otherRecovered = OpenReceiver(restoredEngine, other: true);
            var before = (HttpsDeploymentReply.Inspection)await Send(recovered, inspect);
            await Assert.That(before.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("before-backup");
            await Assert.That(await Send(recovered, new DeploymentRequest.InspectStage(target, pending.Id))).IsEqualTo(pending);
            await Assert.That(await recovered.InvalidateAfterRestoreAsync()).IsEqualTo(1);
            var stale = (HttpsDeploymentReply.Error)await Send(recovered, replace);
            await Assert.That(stale.Code).IsEqualTo("stage_unavailable");
            await Assert.That(await Send(otherRecovered, new DeploymentRequest.InspectStage(otherTarget, otherPending.Id)))
                .IsEqualTo(otherPending);
            await Assert.That(await otherRecovered.InvalidateAfterRestoreAsync()).IsEqualTo(1);

            var after = (HttpsDeploymentReply.Inspection)await Send(recovered, inspect);
            await Assert.That(after.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("before-backup");
            var next = (HttpsDeploymentReply.Stage)await Send(recovered, new DeploymentRequest.Begin(target, DeploymentMode.Replace, null));
            await Assert.That(next.Id).IsNotEqualTo(pending.Id);
            var invalid = (HttpsDeploymentReply.Error)await Send(recovered, replace with { Stage = next.Id });
            await Assert.That(invalid.Code).IsEqualTo("invalid_request");
            _ = await Send(recovered, replace with { Stage = next.Id, Token = after.Token! }, stage: next);
            var latestRestored = (HttpsDeploymentReply.Inspection)await Send(recovered, inspect);
            await Assert.That(latestRestored.Fields!["name"].GetProperty("value").GetString()).IsEqualTo("after-backup");

            RegistryEngine OpenEngine(LocalRegistryPersistence persistence) => new(configuration, persistence, new AllowPolicy());
            HttpsDeploymentReceiver OpenReceiver(RegistryEngine engine, bool other = false) => new(engine, new()
            {
                Registry = "registry",
                Binding = other ? "https-deploy/1:other" : "https-deploy/1:main",
                StagingDirectory = other ? otherStagingPath : stagingPath
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PublicationProtectionInvalidatesAnInFlightCommitAndSurvivesStoreReopen(bool automatic, bool hasDocument)
    {
        byte[] retainedBytes = [0xff, 0x00, 0x0a];
        byte[] replacementBytes = [0x05, 0x00, 0x0a];
        var retainedDescriptor = hasDocument ? DescribeDocument(retainedBytes) : null;
        var replacementDescriptor = hasDocument ? DescribeDocument(replacementBytes) : null;
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-protected-");
        try
        {
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var control = RegistryPath.Parse("/publications/p");
            var policy = new AllowPolicy();
            var storePath = Directory.CreateDirectory(Path.Combine(directory.FullName, "store")).FullName;
            var stagingPath = Directory.CreateDirectory(Path.Combine(directory.FullName, "staging")).FullName;
            var options = new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    $$"""
                    {
                      "groups": {
                        "gs": {
                          "singular": "g",
                          "resources": { "rs": { "singular": "r", "hasdocument": {{(hasDocument ? "true" : "false")}} } }
                        },
                        "publications": {
                          "singular": "publication",
                          "resources": { "snapshots": { "singular": "snapshot" } }
                        }
                      }
                    }
                    """))
            };
            using var files = LocalFileStore.Initialize(storePath);
            using var persistence = new LocalRegistryPersistence(files);
            var engine = new RegistryEngine(options, persistence, policy);
            var context = new RegistryOperationContext(Caller("alice"));
            foreach (var path in new[] { group, control })
            {
                await engine.ExecuteAsync(new(RegistryAction.Replace, path) { Metadata = RegistryJson.Parse("{}") }, context);
            }
            var inspect = new DeploymentRequest.InspectTarget(target, ["name"]);
            var beginReplace = new DeploymentRequest.Begin(target, DeploymentMode.Replace, replacementDescriptor);
            HttpsDeploymentReply.Stage replacement;
            using (var receiver = Open())
            {
                var invalid = await Assert.That(async () =>
                    await receiver.ProvisionGrantAsync(new("alice", control, "snapshots", ["s"], ["name"])))
                    .Throws<RegistryException>();
                await Assert.That(invalid!.Diagnostic.Code).IsEqualTo("invalid_request");
                _ = await receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], ["name"]) { AllowReplace = true });
                if (automatic) { await PublishLinkedAsync("before-creation"); }
                var absent = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
                var creation = (HttpsDeploymentReply.Stage)await Send(receiver,
                    new DeploymentRequest.Begin(target, DeploymentMode.Create, retainedDescriptor));
                if (hasDocument)
                {
                    var progress = (HttpsDeploymentReply.Progress)await Send(receiver,
                        new DeploymentRequest.Append(creation.Id, 0, retainedBytes));
                    creation = creation with { NextOffset = progress.NextOffset };
                }
                _ = (HttpsDeploymentReply.Committed)await Send(receiver,
                    new DeploymentRequest.Commit(creation.Id, absent.Token!, RegistryJson.Parse("""{"name":"original"}""").RootElement),
                    stage: creation);
                if (automatic)
                {
                    await PublishLinkedAsync("foreign", foreign: true);
                    await Assert.That(await Send(receiver, inspect)).IsTypeOf<HttpsDeploymentReply.Inspection>();
                }
                replacement = (HttpsDeploymentReply.Stage)await Send(receiver, beginReplace);
                if (hasDocument)
                {
                    var progress = (HttpsDeploymentReply.Progress)await Send(receiver,
                        new DeploymentRequest.Append(replacement.Id, 0, replacementBytes));
                    replacement = replacement with { NextOffset = progress.NextOffset };
                }
            }
            var denied = new HttpsDeploymentReply.Error("policy_denied", null, null, null);
            using (var receiver = Open())
            using (var administrator = Open("admin", Directory.CreateDirectory(Path.Combine(directory.FullName, "admin")).FullName))
            {
                var observed = (HttpsDeploymentReply.Inspection)await Send(receiver, inspect);
                var commit = new DeploymentRequest.Commit(replacement.Id, observed.Token!,
                    RegistryJson.Parse("""{"name":"changed"}""").RootElement);
                policy.BeforeAuthorize = (access, path) => access == RegistryAccess.Read && path.ToXid() == target.ToXid()
                    ? ProtectAsync(administrator) : ValueTask.CompletedTask;
                await Assert.That(await Send(receiver, commit, stage: replacement))
                    .IsEqualTo(new HttpsDeploymentReply.Error("conflict", null, null, null));
                policy.BeforeAuthorize = null;
                await Assert.That(await Send(receiver, commit, stage: replacement)).IsEqualTo(denied);
            }
            persistence.Dispose();
            files.Dispose();
            using var reopenedFiles = LocalFileStore.Open(storePath);
            using var reopenedPersistence = new LocalRegistryPersistence(reopenedFiles);
            var reopenedEngine = new RegistryEngine(options, reopenedPersistence, new AllowPolicy());
            using var reopened = Open(retainedEngine: reopenedEngine);
            await Assert.That(await Send(reopened, inspect)).IsEqualTo(denied);
            await Assert.That(await Send(reopened, beginReplace)).IsEqualTo(denied);
            await Assert.That(await Send(reopened, new DeploymentRequest.Abort(target, replacement.Id)))
                .IsEqualTo(new HttpsDeploymentReply.Aborted(true));
            var result = await reopenedEngine.ExecuteAsync(new(RegistryAction.Read, target), context);
            await Assert.That(result.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("original");
            if (hasDocument)
            {
                using var document = result.Document!.OpenRead();
                using var copy = new MemoryStream();
                await document.CopyToAsync(copy);
                await Assert.That(copy.ToArray().SequenceEqual(retainedBytes)).IsTrue();
            }

            ValueTask ProtectAsync(HttpsDeploymentReceiver administrator) => automatic
                ? PublishLinkedAsync("stable")
                : administrator.ProtectPublicationVersionAsync(target);

            async ValueTask PublishLinkedAsync(string channel, bool foreign = false)
            {
                var access = new PublicationRegistryAccess("http", "https://registry.example.test", new Dictionary<string, string>());
                var store = new PublicationChannelStore(persistence, access);
                var registryBytes = "{}"u8.ToArray();
                var targetBytes = hasDocument ? retainedBytes : "linked"u8.ToArray();
                var registry = Describe(access, "/publications/p/objects/registry/versions/content", registryBytes);
                var linked = Describe(foreign ? access with { Endpoint = "https://other.example.test" } : access,
                    target.ToXid(), targetBytes);
                var manifest = PublicationManifest.Create("urn:example:publication", "assembled", "linked",
                    registry, [new(target.ToXid(), "urn:example:registry", target.ToXid(), "https://registry.example.test/linked", linked)]);
                await store.PublishAsync("/publications/p/channels/" + channel, manifest.GetExactBytes(),
                    [new PublicationStoredObject(registry, registryBytes)], 0);

                static PublicationByteDescriptor Describe(PublicationRegistryAccess registryAccess, string xid, byte[] bytes) => new(new(registryAccess, xid),
                    "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);
            }

            HttpsDeploymentReceiver Open(string binding = "main", string? staging = null, RegistryEngine? retainedEngine = null) =>
                new(retainedEngine ?? engine, new()
                {
                    Registry = "registry",
                    Binding = "https-deploy/1:" + binding,
                    StagingDirectory = staging ?? stagingPath
                });
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static DeploymentDescriptor DescribeDocument(byte[] bytes) => new((ulong)bytes.Length,
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), "application/octet-stream");
    }

    [Test]
    public async Task ExpiryReleasesSharedQuotaWithoutRetiringAnotherBindingsFiles()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-deployment-expiry-");
        try
        {
            var firstDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "first")).FullName;
            var secondDirectory = Directory.CreateDirectory(Path.Combine(directory.FullName, "second")).FullName;
            var clock = new TestClock();
            var persistence = new InMemoryRegistryPersistence();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                TimeProvider = clock,
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""))
            }, persistence, new AllowPolicy());
            var group = RegistryPath.Parse("/gs/g");
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(Caller("alice")));
            using var first = Open(firstDirectory, "first");
            using var second = Open(secondDirectory, "second");
            _ = await first.ProvisionGrantAsync(new("alice", group, "rs", ["a"], ["name"]));
            _ = await second.ProvisionGrantAsync(new("alice", group, "rs", ["b"], ["name"]));
            var targetA = RegistryPath.Parse("/gs/g/rs/a/versions/v");
            var targetB = RegistryPath.Parse("/gs/g/rs/b/versions/v");
            var bytes = "abc"u8.ToArray();
            var descriptor = new DeploymentDescriptor(3,
                "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), null);
            var beginB = new DeploymentRequest.Begin(targetB, DeploymentMode.Create, descriptor);
            var old = (HttpsDeploymentReply.Stage)await Send(first, new DeploymentRequest.Begin(targetA, DeploymentMode.Create, descriptor));
            _ = await Send(first, new DeploymentRequest.Append(old.Id, 0, bytes));
            var blocked = await second.ExecuteAsync(beginB, Caller("alice"), "alice", CancellationToken.None);
            await Assert.That(blocked.Status).IsEqualTo(429);
            clock.Advance(TimeSpan.FromSeconds(30));
            var active = (HttpsDeploymentReply.Stage)await Send(second, beginB);
            _ = await Send(second, new DeploymentRequest.Append(active.Id, 0, bytes.AsMemory(0, 1)));
            var expiredFile = Path.Combine(firstDirectory, old.Id + ".part");
            var activeFile = Path.Combine(secondDirectory, active.Id + ".part");
            await Assert.That(File.Exists(expiredFile)).IsTrue();
            await Assert.That(await second.CollectExpiredStagesAsync()).IsEqualTo(0);
            var orphan = Path.Combine(firstDirectory, new string('b', 48) + ".part");
            await File.WriteAllBytesAsync(orphan, bytes);
            await Assert.That(await first.CollectExpiredStagesAsync()).IsEqualTo(1);
            await Assert.That(File.Exists(expiredFile)).IsFalse();
            await Assert.That(File.Exists(orphan)).IsFalse();
            await Assert.That(File.Exists(activeFile)).IsTrue();
            await Assert.That(await Send(second, new DeploymentRequest.InspectStage(targetB, active.Id)))
                .IsEqualTo(active with { NextOffset = 1 });
            await Assert.That(await Send(second, new DeploymentRequest.Abort(targetB, active.Id)))
                .IsEqualTo(new HttpsDeploymentReply.Aborted(true));

            HttpsDeploymentReceiver Open(string path, string binding) => new(engine, new()
            {
                Registry = "registry",
                Binding = binding,
                StagingDirectory = path,
                MaxDocumentBytes = 3,
                MaxChunkBytes = 3,
                MaxStagesPerGrant = 1,
                MaxTotalStages = 1,
                MaxStageBytesPerGrant = 3,
                MaxTotalStageBytes = 3,
                StageLifetimeSeconds = 30,
                TimeProvider = clock
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ReceiverFixture : IDisposable, IRegistryDocumentReferencePolicy
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("xregistry-stage-check-");
        private HttpsDeploymentReceiver? _receiver;
        internal static RegistryPath Target { get; } = RegistryPath.Parse("/gs/g/rs/r/versions/v");
        internal DeploymentPrepareBarrier Store { get; } = new(new InMemoryRegistryPersistence());
        internal RegistryOperationContext Context { get; } = new(Caller("alice"));
        internal RegistryEngine Engine { get; }

        internal static RegistryJson Model(bool document, bool setVersionId = true)
        {
            var source = JsonNode.Parse("""
                {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","attributes":{
                    "tier":{"type":"string","required":true,"default":"destination"},
                    "proxyurl":"uri","publication":"string","channelid":"string","publicationid":"string","publicationurl":"uri"
                }}}}}}
                """)!;
            var definition = source["groups"]!["gs"]!["resources"]!["rs"]!;
            definition["hasdocument"] = document;
            definition["setversionid"] = setVersionId;
            if (!document) { definition["attributes"]!["rurl"] = "uri"; }
            return RegistryJson.Parse(source.ToJsonString());
        }

        internal ReceiverFixture(bool document, bool setVersionId = true)
        {
            Engine = new(new RegistryEngineOptions
            {
                RegistryId = "registry", PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(Model(document, setVersionId)),
                DocumentReferencePolicy = this
            }, Store, new AllowPolicy());
        }

        internal async Task<HttpsDeploymentReceiver> StartAsync(string[]? fields = null)
        {
            var group = RegistryPath.Parse("/gs/g");
            await Engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, Context);
            _receiver = new(Engine, new()
            {
                Registry = "registry", Binding = "https-deploy/1:stage", StagingDirectory = _directory.FullName
            });
            await _receiver.ProvisionGrantAsync(new("alice", group, "rs", ["r"], fields ?? ["name"])
            {
                AllowReplace = true, ReadableFields = fields ?? ["name", "contenttype"]
            });
            return _receiver;
        }

        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default) =>
            reference.AbsoluteUri == "https://proxy.example/read-only"
                ? ValueTask.CompletedTask : throw new InvalidOperationException("Unanticipated external reference.");

        public void Dispose()
        {
            _receiver?.Dispose();
            _directory.Delete(recursive: true);
        }
    }

    private sealed class DeploymentPrepareBarrier(IRegistryPersistence inner) : IRegistryPersistence
    {
        private int _pause;
        internal TaskCompletionSource Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void PauseNextPrepare() => Volatile.Write(ref _pause, 1);
        public bool IsReadOnly => inner.IsReadOnly;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default)
        {
            var prepared = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            if (Interlocked.Exchange(ref _pause, 0) != 0)
            {
                Prepared.TrySetResult();
                await Release.Task;
            }
            return prepared;
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        internal void Advance(TimeSpan amount) => _now += amount;
    }

    private static ClaimsPrincipal Caller(string subject) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject)], "test"));

    private static System.Text.Json.JsonElement InvalidName() =>
        RegistryJson.Parse("""{"name":{"private":"must not appear in a reply"}}""").RootElement;

    private static HttpsDeploymentReply.Error InvalidNameReply => new("validation_error", null, "invalid_attribute", null);

    private static async ValueTask<HttpsDeploymentReply> Send(HttpsDeploymentReceiver receiver, DeploymentRequest request,
        string subject = "alice", HttpsDeploymentReply.Stage? stage = null)
    {
        var response = await receiver.ExecuteAsync(request, Caller(subject), subject, CancellationToken.None);
        return HttpsDeploymentReply.Decode(request, response.Status, HttpsDeploymentResponse.ContentType,
            HttpsDeploymentResponse.CacheControl, response.Body, new(), stage);
    }

    private sealed class AllowPolicy : IRegistryAuthorizationPolicy
    {
        internal Func<RegistryAccess, RegistryPath, ValueTask>? BeforeAuthorize { get; set; }

        public async ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default)
        {
            if (BeforeAuthorize is { } beforeAuthorize) { await beforeAuthorize(access, path); }
            return true;
        }
    }
}
