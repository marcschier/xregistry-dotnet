// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Storage.File.Tests;

public class RegistryPersistenceTests
{
    [Test]
    public async Task PreservingSeveralDocumentsDoesNotConsumeOneOpenStreamPerMutation()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path, new() { MaxOpenDocumentStreams = 1 });
        using var persistence = new LocalRegistryPersistence(store);
        using var first = new MemoryStream([1]);
        using var second = new MemoryStream([2]);
        using (var created = await persistence.PrepareAsync(0,
        [
            RegistryMutation.PutDocument("/docs/a", RegistryJson.Parse("{}"), first),
            RegistryMutation.PutDocument("/docs/b", RegistryJson.Parse("{}"), second)
        ]))
        {
            await created.CommitAsync();
        }
        using (var updated = await persistence.PrepareAsync(1,
        [
            RegistryMutation.Put("/docs/a", RegistryJson.Parse("""{"name":"a"}""")),
            RegistryMutation.Put("/docs/b", RegistryJson.Parse("""{"name":"b"}"""))
        ]))
        {
            await updated.CommitAsync();
        }
        using var snapshot = await persistence.ReadSnapshotAsync();
        using (var one = snapshot.OpenDocument("/docs/a"))
        {
            await Assert.That(one.ReadByte()).IsEqualTo(1);
        }
        using (var two = snapshot.OpenDocument("/docs/b"))
        {
            await Assert.That(two.ReadByte()).IsEqualTo(2);
        }
        await Assert.That(Directory.GetFiles(Path.Combine(directory.Path, "staging")).Length).IsEqualTo(0);
    }

    [Test]
    public async Task MetadataIndexCreationDoesNotReadEveryDocumentButDocumentAccessStillVerifiesIntegrity()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var body = new MemoryStream([1, 2, 3]);
        using (var created = await store.PrepareAsync(0,
        [
            StorageMutation.Put("/docs/metadata", "{}"u8.ToArray()),
            StorageMutation.Put("/docs/blob", "{}"u8.ToArray(), body)
        ]))
        {
            store.Commit(created);
        }
        System.IO.File.Delete(Directory.GetFiles(Path.Combine(directory.Path, "blobs")).Single());
        using var persistence = new LocalRegistryPersistence(store);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find("/docs/metadata")!.HasDocument).IsFalse();
        await Assert.That(snapshot.Find("/docs/blob")!.HasDocument).IsTrue();
        await Assert.That(() => snapshot.OpenDocument("/docs/blob")).Throws<StorageException>();
    }

    [Test]
    public async Task PreserveRemoveReplaceAndEmptyContentSurviveAdapterRestartExactly()
    {
        using var directory = new TestDirectory();
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            using var document = new MemoryStream([0, 255, 10, 13]);
            using (var created = await persistence.PrepareAsync(0,
                [RegistryMutation.PutDocument("/items/one", RegistryJson.Parse("""{"epoch":184467440737095516160}"""), document)]))
            {
                await Assert.That(await created.CommitAsync()).IsEqualTo(1L);
            }
            using (var changed = await persistence.PrepareAsync(1,
                [RegistryMutation.Put("/items/one", RegistryJson.Parse("""{"epoch":184467440737095516161}"""))]))
            {
                await changed.CommitAsync();
            }
            using var snapshot = await persistence.ReadSnapshotAsync();
            using var stream = snapshot.OpenDocument("/items/one");
            using var output = new MemoryStream();
            await stream.CopyToAsync(output);
            await Assert.That(Convert.ToHexString(output.ToArray())).IsEqualTo("00FF0A0D");
            await Assert.That(document.CanRead).IsTrue();
        }
        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        using (var snapshot = await adapter.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(2L);
            await Assert.That(snapshot.Find("/items/one")!.Metadata.RootElement.GetProperty("epoch").GetRawText())
                .IsEqualTo("184467440737095516161");
        }
        using (var candidate = await adapter.PrepareAsync(2,
            [RegistryMutation.PutWithoutDocument("/items/one", RegistryJson.Parse("{}"))]))
        {
            await candidate.CommitAsync();
        }
        using (var missing = await adapter.ReadSnapshotAsync())
        {
            await Assert.That(missing.Find("/items/one")!.HasDocument).IsFalse();
            await Assert.That(() => missing.OpenDocument("/items/one")).Throws<InvalidOperationException>();
        }
        using var empty = new MemoryStream([]);
        using (var candidate = await adapter.PrepareAsync(3,
            [RegistryMutation.PutDocument("/items/one", RegistryJson.Parse("{}"), empty)]))
        {
            await candidate.CommitAsync();
        }
        using var present = await adapter.ReadSnapshotAsync();
        await Assert.That(present.Find("/items/one")!.HasDocument).IsTrue();
        using var emptyRead = present.OpenDocument("/items/one");
        await Assert.That(emptyRead.ReadByte()).IsEqualTo(-1);
    }

    [Test]
    public async Task SnapshotsKeepOneGenerationAcrossReplacementAndIndexOnlyImmediateOrdinalChildren()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var oldContent = new MemoryStream([1]);
        using (var initial = await persistence.PrepareAsync(0,
            [RegistryMutation.PutDocument("/docs/a", RegistryJson.Parse("""{"value":"old"}"""), oldContent)]))
        {
            await initial.CommitAsync();
        }
        using var old = await persistence.ReadSnapshotAsync();
        using var newContent = new MemoryStream([2]);
        using (var changed = await persistence.PrepareAsync(1,
        [
            RegistryMutation.PutDocument("/docs/a", RegistryJson.Parse("""{"value":"new"}"""), newContent),
            RegistryMutation.Put("/docs/nested/b", RegistryJson.Parse("{}")),
            RegistryMutation.Put("/docs-other/c", RegistryJson.Parse("{}"))
        ]))
        {
            await changed.CommitAsync();
        }
        using var current = await persistence.ReadSnapshotAsync();
        await Assert.That(old.Generation).IsEqualTo(1L);
        await Assert.That(current.Generation).IsEqualTo(2L);
        await Assert.That(old.Find("/docs/nested/b")).IsNull();
        await Assert.That(old.Find("/docs/a")!.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo("old");
        await Assert.That(current.Find("/docs/a")!.Metadata.RootElement.GetProperty("value").GetString()).IsEqualTo("new");
        await Assert.That(current.GetChildren("/docs").Single().Key).IsEqualTo("/docs/a");
        await Assert.That(current.GetChildren("/docs/nested").Single().Key).IsEqualTo("/docs/nested/b");
        await Assert.That(current.GetChildren("/DOCS").Count()).IsEqualTo(0);
        using var oldBytes = old.OpenDocument("/docs/a");
        using var newBytes = current.OpenDocument("/docs/a");
        await Assert.That(oldBytes.ReadByte()).IsEqualTo(1);
        await Assert.That(newBytes.ReadByte()).IsEqualTo(2);
    }

    [Test]
    public async Task DirectStoreMutationRefreshesOnlyNewSnapshotsAndRejectsStaleCandidates()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var old = await persistence.ReadSnapshotAsync();
        using var stale = await persistence.PrepareAsync(0, [RegistryMutation.Put("/old", RegistryJson.Parse("{}"))]);
        using (var direct = await store.PrepareAsync(0, [StorageMutation.Put("/new", "{}"u8.ToArray())]))
        {
            store.Commit(direct);
        }
        await Assert.That(async () => await stale.CommitAsync()).Throws<RegistryConcurrencyException>();
        using var current = await persistence.ReadSnapshotAsync();
        await Assert.That(current.Generation).IsEqualTo(1L);
        await Assert.That(current.Find("/new")!.Key).IsEqualTo("/new");
        await Assert.That(current.Find("/old")).IsNull();
        await Assert.That(old.Find("/new")).IsNull();
    }

    [Test]
    public async Task SnapshotAndDocumentLeasesOutliveAnOwningAdapterWithoutBlockingFinalReopen()
    {
        using var directory = new TestDirectory();
        var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store, ownsStore: true);
        using var content = new MemoryStream([8, 9]);
        using (var candidate = await persistence.PrepareAsync(0,
            [RegistryMutation.PutDocument("/doc", RegistryJson.Parse("{}"), content)]))
        {
            await candidate.CommitAsync();
        }
        using var snapshot = await persistence.ReadSnapshotAsync();
        persistence.Dispose();
        using var read = snapshot.OpenDocument("/doc");
        snapshot.Dispose();
        await Assert.That(read.ReadByte()).IsEqualTo(8);
        await Assert.That(read.ReadByte()).IsEqualTo(9);
        read.Dispose();
        using var reopened = LocalFileStore.Open(directory.Path);
        await Assert.That(reopened.ReadGeneration()).IsEqualTo(1L);
    }

    [Test]
    public async Task SnapshotQuotaIsExplicitAndReleasedWithoutClosingCallerOwnedStore()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store, maxSnapshots: 1);
        using var first = await persistence.ReadSnapshotAsync();
        var error = await Assert.That(async () => await persistence.ReadSnapshotAsync()).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("server_busy");
        first.Dispose();
        using var replacement = await persistence.ReadSnapshotAsync();
        await Assert.That(replacement.Generation).IsEqualTo(0L);
        persistence.Dispose();
        await Assert.That(store.ReadGeneration()).IsEqualTo(0L);
    }

    [Test]
    public async Task FileBackedEngineRestartsWithFrozenCustomModelExactBytesAndCommittedOutbox()
    {
        using var directory = new TestDirectory();
        const string model = """{"groups":{"teams":{"singular":"team","resources":{"files":{"singular":"file"}}}}}""";
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "fixture")], "fixture")));
        string? correlation;
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = Engine(persistence, "{}");
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/modelsource"))
            {
                Metadata = RegistryJson.Parse(model)
            }, context);
            using var content = new MemoryStream([0, 255, 127, 13, 10]);
            var created = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/a/files/b/versions/v1"))
            {
                Document = content,
                ContentType = "application/octet-stream"
            }, context);
            correlation = created.CorrelationId;
            await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
            await Assert.That(content.CanRead).IsTrue();
        }
        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        var restored = Engine(adapter, "{}");
        var result = await restored.ExecuteAsync(
            new(RegistryAction.Read, RegistryPath.Parse("/teams/a/files/b/versions/v1")), context);
        using var bytes = result.Document!.OpenRead();
        using var output = new MemoryStream();
        await bytes.CopyToAsync(output);
        await Assert.That(Convert.ToHexString(output.ToArray())).IsEqualTo("00FF7F0D0A");
        using var durable = await adapter.ReadSnapshotAsync();
        await Assert.That(durable.Find("$events/" + correlation) is not null).IsTrue();
        await Assert.That(durable.Find("$correlations/" + correlation) is not null).IsTrue();
        var before = durable.Generation;
        await Assert.That(async () => await restored.ExecuteAsync(
            new(RegistryAction.Replace, RegistryPath.Parse("/"))
            {
                Metadata = RegistryJson.Parse("""{"teams":{"valid":{"name":"valid"},"bad":{"undeclared":1}}}""")
            }, context)).Throws<RegistryException>();
        await Assert.That(reopened.ReadGeneration()).IsEqualTo(before);
        var unchanged = await restored.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/teams")), context);
        await Assert.That(unchanged.Metadata!.RootElement.EnumerateObject().Single().Name).IsEqualTo("a");
    }

    [Test]
    public async Task RestoredBackupSkipsResponseIdsIssuedAfterTheBackupWhenGivenAnIndependentWatermark()
    {
        using var source = new TestDirectory();
        using var backup = new TestDirectory();
        string highest;
        using (var store = LocalFileStore.Initialize(source.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = Engine(persistence, "{}");
            await Assert.That(await engine.ReserveResponseInteractionIdAsync()).IsEqualTo("r1");
            await store.CreateBackupAsync(backup.Path);
            await Assert.That(await engine.ReserveResponseInteractionIdAsync()).IsEqualTo("r2");
            highest = await engine.ReserveResponseInteractionIdAsync();
        }
        using (var restored = LocalFileStore.Open(backup.Path))
        using (var persistence = new LocalRegistryPersistence(restored))
        {
            var engine = Engine(persistence, "{}");
            await engine.AdvanceResponseInteractionWatermarkAsync(highest);
            var generation = restored.ReadGeneration();
            await engine.AdvanceResponseInteractionWatermarkAsync("r2");
            await Assert.That(restored.ReadGeneration()).IsEqualTo(generation);
            await Assert.That(await engine.ReserveResponseInteractionIdAsync()).IsEqualTo("r4");
        }
        using var reopened = LocalFileStore.Open(backup.Path);
        using var reopenedPersistence = new LocalRegistryPersistence(reopened);
        await Assert.That(await Engine(reopenedPersistence, "{}").ReserveResponseInteractionIdAsync()).IsEqualTo("r5");
        using var snapshot = await reopenedPersistence.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("$events").Any()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeprecationTransitionsSurviveFileStoreRestart(bool resource)
    {
        using var directory = new TestDirectory();
        const string model =
            """{"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false}}}}}""";
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "fixture")], "fixture")));
        var subject = resource ? "/teams/g/notes/n" : "/teams/g";
        var path = resource ? subject + "/meta" : subject;
        var type = $"io.xregistry.{(resource ? "resource" : "group")}.deprecated";
        string? setCorrelation;
        string? removedCorrelation;
        var eventIds = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = Engine(persistence, model);
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(subject))
            {
                Metadata = RegistryJson.Parse("{}")
            }, context);
            var set = await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(path))
            {
                Metadata = RegistryJson.Parse("""{"deprecated":{"reason":"retired"}}""")
            }, context);
            var removed = await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(path))
            {
                Metadata = RegistryJson.Parse("""{"deprecated":null}""")
            }, context);
            setCorrelation = set.CorrelationId;
            removedCorrelation = removed.CorrelationId;
            foreach (var batch in (await engine.ReadEventBatchesAsync(context))
                .Where(item => item.CorrelationId == setCorrelation || item.CorrelationId == removedCorrelation))
            {
                eventIds.Add(batch.CorrelationId, batch.Events.RootElement.EnumerateArray()
                    .Single(item => item.GetProperty("type").GetString() == type)
                    .GetProperty("id").GetString()!);
            }
        }

        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        var restored = Engine(adapter, model);
        var batches = await restored.ReadEventBatchesAsync(context);
        await Assert.That(eventIds.Count).IsEqualTo(2);
        foreach (var (correlation, expected) in new[]
        {
            (setCorrelation, RegistryDeprecationTransition.SetOrChanged),
            (removedCorrelation, RegistryDeprecationTransition.Removed)
        })
        {
            var batch = batches.Single(item => item.CorrelationId == correlation);
            var cloudEvent = batch.Events.RootElement.EnumerateArray()
                .Single(item => item.GetProperty("type").GetString() == type);
            await Assert.That(cloudEvent.GetProperty("id").GetString()).IsEqualTo(eventIds[batch.CorrelationId]);
            var payload = cloudEvent.GetProperty("data");
            await Assert.That(payload.GetProperty("action").GetString()).IsEqualTo(type);
            await Assert.That(payload.GetProperty("txid").GetString()).IsEqualTo(batch.CorrelationId);
            await Assert.That(payload.TryGetProperty("changed", out _)).IsFalse();
            await Assert.That(payload.TryGetProperty("epoch", out _)).IsFalse();
            await Assert.That(batch.DeprecationTransitions[cloudEvent.GetProperty("id").GetString()!])
                .IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments("/thingmodelgroups/g/thingmodels/pump/versions/184467440737095516160")]
    [Arguments("/thingmodelgroups/g/thingmodels/pump")]
    [Arguments("/thingmodelgroups/g")]
    public async Task IncrementalWatermarkBytesAndFixedLineSurviveDeletionAndSeparateAdapterRestarts(string deletedPath)
    {
        using var directory = new TestDirectory();
        const string resource = "/thingmodelgroups/g/thingmodels/pump";
        const string document = """{ "id": "urn:example:pump", "version": { "model": "184467440737095516160" } }""";
        var source = WotRegistryProfiles.Compile(WotVersionProfile.Incremental).Source.RootElement.GetRawText();
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "fixture")], "fixture")));
        string? correlation;
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = Engine(persistence, source);
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(document));
            var created = await engine.ExecuteAsync(new(RegistryAction.Post, RegistryPath.Parse(resource))
            {
                Document = content,
                ContentType = "application/tm+json",
                Metadata = RegistryJson.Parse("""{"wotid":"urn:example:pump","compatibilityline":"urn:example:line:a"}""")
            }, context);
            await Assert.That(created.Path.VersionId!.Value).IsEqualTo("184467440737095516160");
            correlation = created.CorrelationId;
        }
        using (var store = LocalFileStore.Open(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = Engine(persistence, "{}");
            var read = await engine.ExecuteAsync(new(RegistryAction.Read,
                RegistryPath.Parse(resource + "/versions/184467440737095516160")), context);
            using var reader = new StreamReader(read.Document!.OpenRead());
            await Assert.That(await reader.ReadToEndAsync()).IsEqualTo(document);
            await Assert.That(read.Metadata!.RootElement.GetProperty("compatibilityline").GetString())
                .IsEqualTo("urn:example:line:a");
            using var snapshot = await persistence.ReadSnapshotAsync();
            await Assert.That(snapshot.Find("$wotalloc" + resource)!.Metadata.RootElement.GetProperty("highwater").GetString())
                .IsEqualTo("184467440737095516160");
            await Assert.That(snapshot.Find("$events/" + correlation) is not null).IsTrue();
            await Assert.That(snapshot.Find("$correlations/" + correlation) is not null).IsTrue();
            await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse(deletedPath)), context);
        }
        using (var store = LocalFileStore.Open(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = Engine(persistence, "{}");
            using var content = new MemoryStream("""{"id":"urn:example:pump"}"""u8.ToArray());
            var next = await engine.ExecuteAsync(new(RegistryAction.Post, RegistryPath.Parse(resource))
            {
                Document = content,
                ContentType = "application/tm+json",
                Metadata = RegistryJson.Parse("""{"wotid":"urn:example:pump","compatibilityline":"urn:example:line:b"}""")
            }, context);
            await Assert.That(next.Path.VersionId!.Value).IsEqualTo("184467440737095516161");
        }
        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        using var durable = await adapter.ReadSnapshotAsync();
        await Assert.That(durable.Generation).IsEqualTo(3L);
        await Assert.That(durable.Find("$wotalloc" + resource)!.Metadata.RootElement.GetProperty("highwater").GetString())
            .IsEqualTo("184467440737095516161");
        await Assert.That(durable.Find(resource + "/versions/184467440737095516160")).IsNull();
        await Assert.That(durable.Find(resource + "/versions/184467440737095516161")!.HasDocument).IsTrue();
    }

    [Test]
    public async Task DescriptorReplayWindowSurvivesDurableReopenWithoutGrantingAnonymousAccess()
    {
        using var directory = new TestDirectory();
        var descriptor = RegistryPath.Parse("/descriptorgroups/assets/descriptors/pump/versions/1");
        var td = RegistryPath.Parse("/thingdescriptiongroups/assets/thingdescriptions/pump/versions/1.0.0");
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "publisher")], "fixture")));
        var model = System.Text.Json.Nodes.JsonObject.Create(BuiltInRegistryModels.Compile(RegistryModelKind.Wot).Source.RootElement)!;
        var descriptors = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor);
        model["groups"]!["descriptorgroups"] = System.Text.Json.Nodes.JsonObject.Create(
            descriptors.Source.RootElement.GetProperty("groups").GetProperty("descriptorgroups"));
        var options = new RegistryEngineOptions
        {
            RegistryId = "replay",
            PublicRoot = new Uri("https://registry.example/root"),
            Model = RegistryModel.Compile(RegistryJson.Parse(model.ToJsonString())),
            ProtectPublishedDescriptors = true,
            DescriptorRetention = static (_, _) => ValueTask.FromResult<RegistryDescriptorRetention?>(
                new(DateTimeOffset.MaxValue, []))
        };
        byte[] original;
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = new RegistryEngine(options, persistence, new Permit());
            await engine.ExecuteAsync(new(RegistryAction.Post, RegistryPath.Parse("/"))
            {
                Metadata = RegistryJson.Parse("""
                    {"descriptorgroups":{"assets":{"descriptors":{"pump":{"versions":{"1":{
                      "thingdescription":{"view":{"url":"https://registry.example/root/thingdescriptiongroups/assets/thingdescriptions/pump/versions/1.0.0"}}
                    }}}}}},"thingdescriptiongroups":{"assets":{"thingdescriptions":{"pump":{"versions":{"1.0.0":{
                      "wotid":"urn:pump","contenttype":"application/td+json","thingdescription":{
                        "id":"urn:pump","title":"Pump","version":{"instance":"1.0.0"}}
                    }}}}}}}
                    """)
            }, context);
            original = await ReadBytes(engine);
        }

        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        var restored = new RegistryEngine(options with { DescriptorRetention = null }, adapter, new Permit());
        foreach (var target in new[] { descriptor, td })
        {
            var denied = await Assert.ThrowsAsync<RegistryException>(async () =>
                await restored.ExecuteAsync(new(RegistryAction.Read, target), new(new ClaimsPrincipal())));
            await Assert.That(denied!.Diagnostic.Code).IsEqualTo("unauthorized");
            var blocked = await Assert.ThrowsAsync<RegistryException>(async () =>
                await restored.ExecuteAsync(new(RegistryAction.Delete, target), context));
            await Assert.That(blocked!.Diagnostic.Code).IsEqualTo("policy_denied");
        }
        await Assert.That((await ReadBytes(restored)).SequenceEqual(original)).IsTrue();
        using var snapshot = await adapter.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(1L);

        async Task<byte[]> ReadBytes(RegistryEngine engine)
        {
            var result = await engine.ExecuteAsync(new(RegistryAction.Read, td), context);
            using var stream = result.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            return bytes.ToArray();
        }
    }

    [Test]
    public async Task PublishedDescriptorIdentityCannotBeReassignedAfterDurableReopen()
    {
        using var directory = new TestDirectory();
        const string resource = "/descriptorgroups/assets/descriptors/pump";
        const string version = resource + "/versions/1";
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "fixture")], "fixture")));
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = DescriptorEngine(persistence);
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version))
            {
                Metadata = RegistryJson.Parse("""{"entityid":"urn:assets:pump","entries":{}}""")
            }, context);
            await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse(resource)), context);
        }

        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        var restarted = DescriptorEngine(adapter);
        var error = await Assert.That(async () => await restarted.ExecuteAsync(
            new(RegistryAction.Replace, RegistryPath.Parse(resource + "/versions/2"))
            {
                Metadata = RegistryJson.Parse("""{"entityid":"urn:assets:other","entries":{}}""")
            }, context)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        using var snapshot = await adapter.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(2L);
        await Assert.That(snapshot.Find(resource)).IsNull();
        await Assert.That(snapshot.Find(version)).IsNull();
    }

    [Test]
    public async Task DescriptorAliasAndItsTargetRetainTheirPublicationIdentityAfterFileStoreReopen()
    {
        using var directory = new TestDirectory();
        const string target = "/descriptorgroups/assets/descriptors/pump";
        const string alias = "/descriptorgroups/assets/descriptors/alias";
        const string reference = """{"meta":{"xref":"/descriptorgroups/assets/descriptors/pump"}}""";
        const string initial = """{"entityid":"urn:assets:pump","entries":{}}""";
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "fixture")], "fixture")));
        using (var store = LocalFileStore.Initialize(directory.Path))
        using (var persistence = new LocalRegistryPersistence(store))
        {
            var engine = DescriptorEngine(persistence);
            await Execute(engine, RegistryAction.Replace, target + "/versions/1", initial);
            await Execute(engine, RegistryAction.Replace, alias, reference);
            await Execute(engine, RegistryAction.Delete, alias);
            await Execute(engine, RegistryAction.Delete, target);
        }

        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        var restarted = DescriptorEngine(adapter);
        using (var before = await adapter.ReadSnapshotAsync())
        {
            await Reject(alias, """{"meta":{"xref":"/descriptorgroups/assets/descriptors/other"}}""");
            await Reject(alias + "/versions/1", initial);
            await Reject(target + "/versions/2", """{"entityid":"urn:assets:other","entries":{}}""");
            using var after = await adapter.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            await Assert.That(after.Find(alias)).IsNull();
            await Assert.That(after.Find(target)).IsNull();
        }

        await Execute(restarted, RegistryAction.Replace, target + "/versions/2", initial);
        await Execute(restarted, RegistryAction.Replace, alias, reference);
        var restored = (await Execute(restarted, RegistryAction.Read, alias)).Metadata!.RootElement;
        await Assert.That(restored.GetProperty("entityid").GetString()).IsEqualTo("urn:assets:pump");
        await Assert.That(restored.GetProperty("versionid").GetString()).IsEqualTo("2");

        async Task Reject(string path, string body)
        {
            var error = await Assert.That(async () => await Execute(restarted, RegistryAction.Replace, path, body))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        }

        ValueTask<RegistryResult> Execute(RegistryEngine engine, RegistryAction action, string path, string? body = null) =>
            engine.ExecuteAsync(new(action, RegistryPath.Parse(path))
            { Metadata = body is null ? null : RegistryJson.Parse(body) }, context);
    }

    [Test]
    public async Task CompetingOpenUsdClaimsPreserveOneDurableOwnerAndAllowFallbackAfterReopen()
    {
        using var directory = new TestDirectory();
        using var store = LocalFileStore.Initialize(directory.Path);
        using var persistence = new LocalRegistryPersistence(store);
        using var otherPersistence = new LocalRegistryPersistence(store);
        var first = OpenUsdEngine(persistence);
        var second = OpenUsdEngine(otherPersistence);
        const string collection = "/usdassetgroups/g/usdassets";
        const string candidate = collection + "/a.b$details";
        var caller = new ClaimsPrincipal(new ClaimsIdentity("fixture"));
        var context = new RegistryOperationContext(caller);
        await first.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/usdassetgroups/g"))
        {
            Metadata = RegistryJson.Parse("""
                {"name":"g","rootlayer":"scene.usda","usdassets":{"scene.usda":{
                  "name":"scene.usda","assetidentifier":"scene.usda","assetkind":"RootLayer",
                  "format":"OpenUSD/1.0","usdassetbase64":"I3VzZGEgMS4wCg=="}}}
                """)
        }, context);
        long generation;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            generation = before.Generation;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = new RegistryOperationContext(caller)
        {
            PrepareResponseAsync = async (_, token) =>
            {
                ready.SetResult();
                await resume.Task.WaitAsync(token);
            }
        };
        const string winner = "a/b";
        const string loser = "a.b";
        var stale = second.ExecuteAsync(Write(candidate, loser, "Ag=="), concurrent, timeout.Token).AsTask();
        await ready.Task.WaitAsync(timeout.Token);
        try
        {
            await first.ExecuteAsync(Write(candidate, winner, "AQ=="), context, timeout.Token);
        }
        finally
        {
            resume.SetResult();
        }
        await Assert.That(async () => await stale).Throws<RegistryConcurrencyException>();

        otherPersistence.Dispose();
        persistence.Dispose();
        store.Dispose();
        using var reopened = LocalFileStore.Open(directory.Path);
        using var adapter = new LocalRegistryPersistence(reopened);
        using (var after = await adapter.ReadSnapshotAsync())
        {
            await Assert.That(after.Generation).IsEqualTo(generation + 1);
        }
        var restarted = OpenUsdEngine(adapter);
        var retained = (await restarted.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(candidate)), context)).Metadata!;
        await Assert.That(retained.RootElement.GetProperty("assetidentifier").GetString()).IsEqualTo(winner);
        var fallback = OpenUsdIdentifiers.AssignSymbolicId(loser, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scene.usda"] = "scene.usda",
            ["a.b"] = retained.RootElement.GetProperty("assetidentifier").GetString()!
        }, 256, 2);
        await restarted.ExecuteAsync(Write($"{collection}/{fallback}$details", loser, "Ag=="), context);
        await AssertDocumentAsync(collection + "/a.b/versions/1", "AQ==");
        await AssertDocumentAsync($"{collection}/{fallback}/versions/1", "Ag==");
        using var final = await adapter.ReadSnapshotAsync();
        await Assert.That(final.Generation).IsEqualTo(generation + 2);

        async Task AssertDocumentAsync(string path, string expected)
        {
            var result = await restarted.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(path)), context);
            using var stream = result.Document!.OpenRead();
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            await Assert.That(Convert.ToBase64String(bytes.ToArray())).IsEqualTo(expected);
        }

        static RegistryOperation Write(string path, string identifier, string base64) =>
            new(RegistryAction.Replace, RegistryPath.Parse(path))
            {
                Metadata = RegistryJson.Parse($$"""
                    {"name":"{{identifier}}","assetidentifier":"{{identifier}}","assetkind":"Texture",
                     "format":"Opaque/1.0","contenttype":"application/octet-stream","usdassetbase64":"{{base64}}"}
                    """)
            };
    }

    private static RegistryEngine OpenUsdEngine(IRegistryPersistence persistence) => new(new()
    {
        RegistryId = "durable-openusd",
        PublicRoot = new Uri("https://registry.example/root"),
        Model = BuiltInRegistryModels.Compile(RegistryModelKind.OpenUsd)
    }, persistence, new Permit());

    private static RegistryEngine DescriptorEngine(IRegistryPersistence persistence) => new(new()
    {
        RegistryId = "durable-descriptor",
        PublicRoot = new Uri("https://registry.example/root"),
        Model = BuiltInRegistryModels.CompileForServer(RegistryModelKind.Descriptor),
        ProtectPublishedDescriptors = true
    }, persistence, new Permit());

    private static RegistryEngine Engine(IRegistryPersistence persistence, string model) => new(new()
    {
        RegistryId = "durable",
        PublicRoot = new Uri("https://registry.example/root"),
        Model = RegistryModel.Compile(RegistryJson.Parse(model))
    }, persistence, new Permit());

    private sealed class Permit : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }
}
