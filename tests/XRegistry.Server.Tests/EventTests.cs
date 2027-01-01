// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;
using static XRegistry.Server.Tests.RegistryCapabilityTests;

namespace XRegistry.Server.Tests;

public class EventTests
{
    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("default-version")]
    [Arguments("other-version")]
    [Arguments("meta")]
    public async Task AttributeEventsMatchTheChangedEntityAndItsDefaultProjection(string target)
    {
        var engine = await CreateVersionedNotes();
        const string resource = "/teams/g/notes/n";
        var (path, subjects) = target switch
        {
            "registry" => ("/", new[] { "/" }),
            "group" => ("/teams/g", ["/teams/g"]),
            "resource" => (resource, [resource, resource + "/versions/v1"]),
            "default-version" => (resource + "/versions/v1", [resource, resource + "/versions/v1"]),
            "other-version" => (resource + "/versions/v2", [resource + "/versions/v2"]),
            "meta" => (resource + "/meta", [resource]),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        var result = await Send(engine, RegistryAction.Patch, path,
            target == "meta" ? """{"labels":{"site":"east"}}""" : """{"name":"changed"}""");
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(static item => item.GetProperty("subject").GetString()!).ToArray()).IsEquivalentTo(subjects, StringComparer.Ordinal);
        foreach (var item in events)
        {
            var subject = item.GetProperty("subject").GetString();
            var entity = subject == "/" ? "registry" : subject == "/teams/g" ? "group" :
                subject == resource ? "resource" : "version";
            await Assert.That(item.GetProperty("type").GetString()).IsEqualTo("io.xregistry." + entity + ".updated");
            var expected = target == "meta" ? new[] { "meta.epoch", "meta.modifiedat", "meta.labels" } :
                ["epoch", "modifiedat", "name"];
            await Assert.That(ChangedNames(item)).IsEquivalentTo(expected, StringComparer.Ordinal);
        }
    }

    [Test]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("version")]
    public async Task DeletionEventsCoverDescendantsAndOnlyTheImmediateParentCollection(string target)
    {
        var engine = await CreateVersionedNotes();
        const string resource = "/teams/g/notes/n";
        var (path, parent, deleted, changed) = target switch
        {
            "group" => ("/teams/g", "/", new[] { "/teams/g", resource, resource + "/versions/v1", resource + "/versions/v2" },
                new[] { "epoch", "modifiedat", "teams", "teamscount" }),
            "resource" => (resource, "/teams/g", [resource, resource + "/versions/v1", resource + "/versions/v2"],
                ["epoch", "modifiedat", "notes", "notescount"]),
            "version" => (resource + "/versions/v2", resource, [resource + "/versions/v2"],
                ["meta.epoch", "meta.modifiedat", "versions", "versionscount"]),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        var result = await Send(engine, RegistryAction.Delete, path);
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(static item => item.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(deleted.Append(parent).ToArray(), StringComparer.Ordinal);
        foreach (var item in events)
        {
            var subject = item.GetProperty("subject").GetString();
            var entity = subject == "/" ? "registry" : subject == "/teams/g" ? "group" :
                subject == resource ? "resource" : "version";
            await Assert.That(item.GetProperty("type").GetString()).IsEqualTo("io.xregistry." + entity +
                (subject == parent ? ".updated" : ".deleted"));
            if (subject == parent)
            {
                await Assert.That(ChangedNames(item)).IsEquivalentTo(changed, StringComparer.Ordinal);
                await AssertEventEpochMatchesRead(engine, item, parent, parent == resource ? parent + "/meta" : null);
            }
            else
            {
                var data = item.GetProperty("data");
                await Assert.That(data.TryGetProperty("epoch", out _)).IsFalse();
                await Assert.That(data.TryGetProperty("meta.epoch", out _)).IsFalse();
            }
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task DeprecationChangesAndRemovalHaveSeparateObjectAndEntityChangedLists(bool resource, bool remove)
    {
        var engine = await CreateVersionedNotes();
        var subject = resource ? "/teams/g/notes/n" : "/teams/g";
        var path = resource ? subject + "/meta" : subject;
        const string deprecation = """{"deprecated":{"effective":"2025-01-01T00:00:00Z","reason":"retired"}}""";
        if (remove) { await Send(engine, RegistryAction.Patch, path, deprecation); }
        var result = await Send(engine, RegistryAction.Patch, path, remove ? """{"deprecated":null}""" : deprecation);
        var batch = (await engine.ReadEventBatchesAsync(Writer()))
            .Single(item => item.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        var prefix = resource ? "io.xregistry.resource." : "io.xregistry.group.";
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo([prefix + "updated", prefix + "deprecated"], StringComparer.Ordinal);
        await Assert.That(events.All(item => item.GetProperty("subject").GetString() == subject)).IsTrue();
        var deprecationEvent = events.Single(item => item.GetProperty("type").GetString() == prefix + "deprecated");
        await Assert.That(HasChangedData(deprecationEvent)).IsFalse();
        await Assert.That(batch.DeprecationTransitions[deprecationEvent.GetProperty("id").GetString()!])
            .IsEqualTo(remove ? RegistryDeprecationTransition.Removed : RegistryDeprecationTransition.SetOrChanged);
        var expected = resource ? new[] { "meta.epoch", "meta.modifiedat", "meta.deprecated" } :
            ["epoch", "modifiedat", "deprecated"];
        await Assert.That(ChangedNames(events.Single(item => item.GetProperty("type").GetString() == prefix + "updated")))
            .IsEquivalentTo(expected, StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeprecationAtCreationAndLaterChangeCaptureTheirTransitions(bool resource)
    {
        var engine = Create();
        var subject = resource ? "/teams/g/notes/n" : "/teams/g";
        var path = resource ? subject + "/meta" : subject;
        var body = resource ? """{"meta":{"deprecated":{"reason":"initial"}}}""" :
            """{"deprecated":{"reason":"initial"}}""";
        var created = await Send(engine, RegistryAction.Replace, subject, body);
        var changed = await Send(engine, RegistryAction.Patch, path, """{"deprecated":{"reason":"changed"}}""");
        var eventType = $"io.xregistry.{(resource ? "resource" : "group")}.deprecated";
        var batches = await engine.ReadEventBatchesAsync(Writer());
        foreach (var correlationId in new[] { created.CorrelationId, changed.CorrelationId })
        {
            var batch = batches.Single(item => item.CorrelationId == correlationId);
            var subjectEvents = batch.Events.RootElement.EnumerateArray()
                .Where(item => item.GetProperty("subject").GetString() == subject).ToArray();
            var lifecycleAction = correlationId == created.CorrelationId ? "created" : "updated";
            await Assert.That(subjectEvents.Select(static item => item.GetProperty("type").GetString()!).ToArray())
                .IsEquivalentTo([$"io.xregistry.{(resource ? "resource" : "group")}.{lifecycleAction}", eventType],
                    StringComparer.Ordinal);
            var deprecationEvent = subjectEvents.Single(item => item.GetProperty("type").GetString() == eventType);
            await Assert.That(deprecationEvent.GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
            await Assert.That(batch.DeprecationTransitions.Count).IsEqualTo(1);
            await Assert.That(batch.DeprecationTransitions[deprecationEvent.GetProperty("id").GetString()!])
                .IsEqualTo(RegistryDeprecationTransition.SetOrChanged);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnchangedOrRejectedDeprecationDoesNotRecordATransition(bool resource)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        var subject = resource ? "/teams/g/notes/n" : "/teams/g";
        var path = resource ? subject + "/meta" : subject;
        const string deprecation = """{"deprecated":{"reason":"retired"}}""";
        await Send(engine, RegistryAction.Replace, subject, "{}");
        await Send(engine, RegistryAction.Patch, path, deprecation);
        var repeated = await Send(engine, RegistryAction.Patch, path, deprecation);
        var repeatedBatch = (await engine.ReadEventBatchesAsync(Writer()))
            .Single(item => item.CorrelationId == repeated.CorrelationId);
        await Assert.That(repeatedBatch.DeprecationTransitions.Count).IsEqualTo(0);
        await Assert.That(repeatedBatch.Events.RootElement.EnumerateArray()
            .Any(item => item.GetProperty("type").GetString()!.EndsWith(".deprecated", StringComparison.Ordinal)))
            .IsFalse();

        using var before = await store.ReadSnapshotAsync();
        var beforeBatches = await engine.ReadEventBatchesAsync(Writer());
        var beforeValue = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement
            .GetProperty("deprecated").GetRawText();
        await Assert.That(async () => await Send(engine, RegistryAction.Patch, path,
            """{"deprecated":{"effective":"2025-01-02T00:00:00Z","removal":"2025-01-01T00:00:00Z"}}"""))
            .Throws<RegistryException>();
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(beforeBatches.Count);
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement
            .GetProperty("deprecated").GetRawText()).IsEqualTo(beforeValue);
    }

    [Test]
    [Arguments("array")]
    [Arguments("unknown-value")]
    [Arguments("non-string")]
    [Arguments("empty-id")]
    public async Task InvalidStoredDeprecationTransitionsAreRejected(string invalidCase)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        var result = await Send(engine, RegistryAction.Replace, "/teams/g", """{"deprecated":{}}""");
        using var snapshot = await store.ReadSnapshotAsync();
        var record = snapshot.Find("$events/" + result.CorrelationId)!;
        var eventId = record.Metadata.RootElement.GetProperty("events").EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == "io.xregistry.group.deprecated")
            .GetProperty("id").GetString()!;
        var metadata = JsonNode.Parse(record.Metadata.RootElement.GetRawText())!.AsObject();
        metadata["deprecationtransitions"] = invalidCase switch
        {
            "array" => new JsonArray(),
            "unknown-value" => new JsonObject { [eventId] = "unknown" },
            "non-string" => new JsonObject { [eventId] = true },
            "empty-id" => new JsonObject { [""] = "set" },
            _ => throw new ArgumentOutOfRangeException(nameof(invalidCase))
        };
        using var candidate = await store.PrepareAsync(snapshot.Generation,
            [RegistryMutation.Put(record.Key, RegistryJson.Parse(metadata.ToJsonString()))]);
        await candidate.CommitAsync();

        await Assert.That(async () => await engine.ReadEventBatchesAsync(Writer()))
            .Throws<InvalidDataException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NewResourceAndNondefaultVersionCreationReportExactMembershipChanges(bool newResource)
    {
        var engine = await CreateVersionedNotes();
        var resource = newResource ? "/teams/g/notes/second" : "/teams/g/notes/n";
        var path = resource + "/versions/v3";
        var result = await Send(engine, RegistryAction.Replace, path, "{}");
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(static item => item.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(newResource ? new[] { "/teams/g", resource, path } : [resource, path], StringComparer.Ordinal);
        var createdVersion = events.Single(item => item.GetProperty("subject").GetString() == path);
        await Assert.That(createdVersion.GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.created");
        await Assert.That(createdVersion.GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
        await AssertEventEpochMatchesRead(engine, createdVersion, path);
        var resourceEvent = events.Single(item => item.GetProperty("subject").GetString() == resource);
        await Assert.That(resourceEvent.GetProperty("type").GetString())
            .IsEqualTo("io.xregistry.resource." + (newResource ? "created" : "updated"));
        if (newResource)
        {
            await Assert.That(resourceEvent.GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
            await AssertEventEpochMatchesRead(engine, resourceEvent, resource, resource + "/meta");
            var group = events.Single(static item => item.GetProperty("subject").GetString() == "/teams/g");
            await Assert.That(group.GetProperty("type").GetString()).IsEqualTo("io.xregistry.group.updated");
            await Assert.That(ChangedNames(group)).IsEquivalentTo(["epoch", "modifiedat", "notes", "notescount"], StringComparer.Ordinal);
            await AssertEventEpochMatchesRead(engine, group, "/teams/g");
        }
        else
        {
            await Assert.That(ChangedNames(resourceEvent)).IsEquivalentTo(["meta.epoch", "meta.modifiedat", "versions", "versionscount"], StringComparer.Ordinal);
            await AssertEventEpochMatchesRead(engine, resourceEvent, resource, resource + "/meta");
        }
    }

    [Test]
    public async Task CommittedEventsUseCoreStructuredIdsAndOneCanonicalInteractionTime()
    {
        var engine = new RegistryEngine(new()
        {
            RegistryId = "core-events",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
            TimeProvider = new EventClock()
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var result = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single();
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events[0].GetProperty("id").GetString())
            .IsEqualTo(Convert.ToBase64String(Encoding.UTF8.GetBytes(result.CorrelationId + ":0")));
        await Assert.That(events[^1].GetProperty("id").GetString())
            .IsEqualTo(Convert.ToBase64String(Encoding.UTF8.GetBytes(result.CorrelationId + ":3")));
        await Assert.That(events.All(static item => item.GetProperty("time").GetString() == "2025-01-01T00:00:00Z")).IsTrue();
        var modifiedAt = result.Metadata!.RootElement.GetProperty("modifiedat").GetString();
        await Assert.That(events.All(item => item.GetProperty("data").GetProperty("time").GetString() == modifiedAt)).IsTrue();
        await Assert.That(events.All(static item => item.GetProperty("specversion").GetString() == "1.0")).IsTrue();
        await Assert.That(events.All(static item => item.GetProperty("source").GetString() == "https://registry.example")).IsTrue();
    }

    [Test]
    public async Task CommittedEventContextMirrorsPayloadAndIdentifiesTheExactEntityUnderAMountedRegistry()
    {
        const string root = "https://registry.example/mount";
        var engine = new RegistryEngine(new()
        {
            RegistryId = "mounted-events",
            PublicRoot = new Uri(root + "/"),
            Model = RegistryModel.Compile(RegistryJson.Parse(Model))
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        const string subject = "/teams/g/notes/n%3A1";
        await Send(engine, RegistryAction.Replace, subject, "{}");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single();
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        foreach (var change in events)
        {
            var payload = change.GetProperty("data");
            await Assert.That(change.GetProperty("type").GetString()).IsEqualTo(payload.GetProperty("action").GetString());
            await Assert.That(change.GetProperty("source").GetString()).IsEqualTo(root);
            await Assert.That(payload.GetProperty("registry").GetString()).IsEqualTo(root);
            await Assert.That(change.GetProperty("subject").GetString()).IsEqualTo(payload.GetProperty("xid").GetString());
        }
        var resource = events.Single(change => change.GetProperty("type").GetString() == "io.xregistry.resource.created");
        var entityUrl = resource.GetProperty("source").GetString() + resource.GetProperty("subject").GetString();
        await Assert.That(entityUrl).IsEqualTo(root + subject);
        await Assert.That(new Uri(entityUrl).IsAbsoluteUri).IsTrue();
    }

    [Test]
    public async Task CorrelationReservationsSurviveOutboxAcknowledgementAndEngineRestart()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        var result = await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        var correlation = result.CorrelationId!;
        await engine.AcknowledgeEventBatchAsync(correlation.ToUpperInvariant(), Writer());
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        using var acknowledged = await store.ReadSnapshotAsync();
        var reservation = acknowledged.Find("$correlations/" + correlation);
        await Assert.That(reservation).IsNotNull();
        await Assert.That(reservation!.Metadata.RootElement.GetProperty("correlationid").GetString()).IsEqualTo(correlation);
        var restarted = Create(persistence: store);
        var next = await Send(restarted, RegistryAction.Patch, "/teams/g", "{}");
        await Assert.That(string.Equals(next.CorrelationId, correlation, StringComparison.OrdinalIgnoreCase)).IsFalse();
        using var current = await store.ReadSnapshotAsync();
        await Assert.That(current.GetChildren("$correlations").Count()).IsEqualTo(2);
        await Assert.That(current.Find("$correlations/" + correlation)).IsNotNull();
    }

    [Test]
    public async Task ReopenedOutboxPreparesTheCommittedEventWithoutAcknowledgingIt()
    {
        var store = new InMemoryRegistryPersistence();
        var result = await Send(Create(persistence: store), RegistryAction.Replace, "/teams/g", "{}");
        var reopened = Create(persistence: store);
        var batch = (await reopened.ReadEventBatchesAsync(Writer())).Single();
        var events = batch.Events.RootElement;
        using var request = batch.CreateBinaryHttpRequest(events.GetArrayLength() - 1, new Uri("https://events.example/receive"));
        var original = events[events.GetArrayLength() - 1];
        await Assert.That(request.Headers.GetValues("ce-id").Single()).IsEqualTo(original.GetProperty("id").GetString());
        await Assert.That(request.Headers.GetValues("ce-xregtxid").Single()).IsEqualTo(result.CorrelationId);
        var body = RegistryJson.Parse(await request.Content!.ReadAsByteArrayAsync()).RootElement;
        await Assert.That(body.GetRawText()).IsEqualTo(original.GetProperty("data").GetRawText());
        await Assert.That((await reopened.ReadEventBatchesAsync(Writer())).Single().CorrelationId).IsEqualTo(result.CorrelationId);
    }

    [Test]
    public async Task ResponseReservationsRemainUniqueAcrossEnginesWithoutChangingEntitiesOrTheOutbox()
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(persistence: persistence);
        var mutation = await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetRawText();
        var first = await engine.ReserveResponseInteractionIdAsync();
        var reopened = Create(persistence: persistence);
        var second = await reopened.ReserveResponseInteractionIdAsync();
        var third = await engine.ReserveResponseInteractionIdAsync();
        await Assert.That(new[] { first, second, third, mutation.CorrelationId! }.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            .IsEqualTo(4);
        var after = (await Send(reopened, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetRawText();
        await Assert.That(after).IsEqualTo(before);
        await Assert.That((await reopened.ReadEventBatchesAsync(Writer())).Single().CorrelationId).IsEqualTo(mutation.CorrelationId);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find("$responseinteraction")!.Metadata.RootElement.GetProperty("last").GetUInt64()).IsEqualTo(3UL);
    }

    [Test]
    [Arguments(false, """{"last":2,"unexpected":true}""")]
    [Arguments(true, """{"last":2}""")]
    public async Task ResponseReservationDoesNotReplaceMalformedCounterState(bool hasDocument, string metadata)
    {
        const string key = "$responseinteraction";
        var store = new InMemoryRegistryPersistence();
        var value = RegistryJson.Parse(metadata);
        using var before = await store.ReadSnapshotAsync();
        using var document = new MemoryStream([42], writable: false);
        using (var candidate = await store.PrepareAsync(before.Generation, [hasDocument
            ? RegistryMutation.PutDocument(key, value, document)
            : RegistryMutation.PutWithoutDocument(key, value)]))
        {
            await candidate.CommitAsync();
        }

        var engine = Create(persistence: store);
        await Assert.That(async () => await engine.ReserveResponseInteractionIdAsync()).Throws<InvalidDataException>();
        await Assert.That(async () => await engine.AdvanceResponseInteractionWatermarkAsync("r10")).Throws<InvalidDataException>();
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation + 1);
        await Assert.That(after.Find(key)!.HasDocument).IsEqualTo(hasDocument);
        await Assert.That(after.Find(key)!.Metadata.RootElement.GetRawText()).IsEqualTo(metadata);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResponseReservationRetriesOnlyKnownCleanConflicts(bool uncertain)
    {
        var store = new ResponseReservationTestStore(uncertain);
        var engine = Create(persistence: store);
        if (uncertain)
        {
            await Assert.That(async () => await engine.ReserveResponseInteractionIdAsync())
                .Throws<RegistryCommitOutcomeUnknownException>();
        }
        else
        {
            await Assert.That(await engine.ReserveResponseInteractionIdAsync()).IsEqualTo("r1");
        }
        await Assert.That(store.Attempts).IsEqualTo(uncertain ? 1 : 2);
    }

    [Test]
    public async Task BinarySinkFailureRetainsTheBatchAndSuccessfulRedeliveryAcknowledgesIt()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g", "{}");
        var stored = (await engine.ReadEventBatchesAsync(Writer())).Single();
        using var handler = new RetryTestReceiver();
        using var client = new HttpClient(handler, disposeHandler: false);
        var sink = new RegistryBinaryHttpEventSink(client, new Uri("https://events.example/receive"));
        await Assert.That(async () => await engine.DeliverEventBatchesAsync(sink, Writer())).Throws<HttpRequestException>();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Single().CorrelationId).IsEqualTo(stored.CorrelationId);
        await Assert.That(await engine.DeliverEventBatchesAsync(sink, Writer())).IsEqualTo(1);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Assert.That(handler.Ids.Count).IsEqualTo(stored.Events.RootElement.GetArrayLength() + 1);
        await Assert.That(handler.Ids[0]).IsEqualTo(handler.Ids[1]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task BinarySinkRejectsAnInvalidLaterEventBeforeSendingAnyRequest(bool repeatedId)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [
              {"specversion":"1.0","type":"io.xregistry.group.updated","id":"id",
               "source":"https://registry.example","subject":"/teams/g","xregtxid":"transaction",
               "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example",
                       "xid":"/teams/g","txid":"transaction","epoch":2} },
              {"specversion":"1.0","type":"io.xregistry.group.updated","id":"{{(repeatedId ? "id" : "other")}}",
               "source":"https://registry.example","subject":"/teams/h","xregtxid":"transaction",
               "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example",
                       "xid":"/teams/h","txid":"{{(repeatedId ? "transaction" : "mismatched")}}","epoch":2} }
            ]
            """));
        using var handler = new RetryTestReceiver();
        using var client = new HttpClient(handler, disposeHandler: false);
        var sink = new RegistryBinaryHttpEventSink(client, new Uri("https://events.example/receive"));

        await Assert.That(async () => await sink.PublishAsync(batch)).Throws<InvalidDataException>();
        await Assert.That(handler.Ids).IsEmpty();
    }

    [Test]
    [Arguments("created", "updated", false, null)]
    [Arguments("updated", "updated", false, null)]
    [Arguments("deprecated", "deprecated", false, null)]
    [Arguments("updated", "deprecated", true, null)]
    [Arguments("updated", "deprecated", false, "2026-01-01T00:00:01Z")]
    [Arguments("updated", "deprecated", true, "2025-12-31T19:00:00-05:00")]
    [Arguments("updated", "deprecated", true, "2025-12-31T19:00:00.000-05:00")]
    [Arguments("updated", "deprecated", false, "2026-01-01T00:00:00.000000001Z")]
    public async Task BinarySinkChecksLifecyclePrecedenceAndInteractionTime(
        string first, string second, bool accepted, string? secondPayloadTime)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Create(writer =>
        {
            writer.WriteStartArray();
            WriteEvent(first, "/teams/g", "first");
            WriteEvent(second, "/teams/%67", "second");
            writer.WriteEndArray();

            void WriteEvent(string action, string subject, string id)
            {
                var type = "io.xregistry.group." + action;
                writer.WriteStartObject();
                writer.WriteString("specversion", "1.0");
                writer.WriteString("type", type);
                writer.WriteString("source", "https://registry.example");
                writer.WriteString("subject", subject);
                writer.WriteString("id", id);
                writer.WriteString("xregtxid", "transaction");
                writer.WriteStartObject("data");
                writer.WriteString("action", type);
                writer.WriteString("registry", "https://registry.example");
                writer.WriteString("xid", subject);
                writer.WriteString("txid", "transaction");
                if (id == "first") { writer.WriteString("time", "2026-01-01T00:00:00Z"); }
                else if (secondPayloadTime is not null) { writer.WriteString("time", secondPayloadTime); }
                if (action != "deprecated") { writer.WriteNumber("epoch", 2); }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }));
        using var handler = new RetryTestReceiver();
        using var client = new HttpClient(handler, disposeHandler: false);
        var sink = new RegistryBinaryHttpEventSink(client, new Uri("https://events.example/receive"));
        if (accepted)
        {
            await Assert.That(async () => await sink.PublishAsync(batch)).Throws<HttpRequestException>();
            await sink.PublishAsync(batch);
            await Assert.That(string.Join(",", handler.Ids)).IsEqualTo("first,first,second");
        }
        else
        {
            var failure = await Assert.That(async () => await sink.PublishAsync(batch)).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(secondPayloadTime is null
                ? "lifecycle or deprecation"
                : "payload time");
            await Assert.That(handler.Ids).IsEmpty();
        }
    }

    [Test]
    [Arguments("another", "transaction")]
    [Arguments("transaction", "another")]
    public async Task RefusesToPrepareACommittedEventWithConflictingTransactionFields(string payloadId, string legacyId)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.updated","id":"id",
              "source":"https://registry.example","subject":"/teams/g","xregtxid":"transaction","xregcorrelationid":"{{legacyId}}",
              "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example",
                "xid":"/teams/g","txid":"{{payloadId}}","epoch":2} }]
            """));
        var failure = await Assert.That(() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive")))
            .Throws<InvalidDataException>();
        await Assert.That(failure!.Message).IsEqualTo("The stored xRegistry event payload and interaction context disagree.");
    }

    [Test]
    [Arguments(false, false, false, false)]
    [Arguments(false, false, true, false)]
    [Arguments(true, false, false, false)]
    [Arguments(false, true, false, false)]
    [Arguments(false, false, false, true)]
    [Arguments(false, true, false, true)]
    public async Task BinaryEventPreparationPreservesTransactionOmission(
        bool contextId, bool payloadId, bool legacyId, bool nullContext)
    {
        var contextField = contextId ? """, "xregtxid":"transaction" """ :
            nullContext ? """, "xregtxid":null, "xregcorrelationid":null, "time":null """ : "";
        var payloadField = payloadId ? """, "txid":"transaction" """ : "";
        var legacyField = legacyId ? """, "xregcorrelationid":"transaction" """ : "";
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.updated","id":"id",
              "source":"https://registry.example","subject":"/teams/g"{{contextField}}{{legacyField}},
              "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example",
                "xid":"/teams/g","epoch":2{{payloadField}}} }]
            """));
        HttpRequestMessage Prepare() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive"));

        if (legacyId || contextId != payloadId)
        {
            var failure = await Assert.That(() => Prepare()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("interaction context disagree");
            return;
        }

        using var request = Prepare();
        using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        await Assert.That(request.Headers.Contains("ce-xregtxid")).IsFalse();
        await Assert.That(request.Headers.Contains("ce-time")).IsFalse();
        await Assert.That(document.RootElement.TryGetProperty("txid", out _)).IsFalse();
        await Assert.That(request.Headers.Contains("ce-xregcorrelationid")).IsFalse();
    }

    [Test]
    [Arguments("https://registry.example", "updated", """, "epoch":0""", null)]
    [Arguments("https://registry.example", "updated", """, "epoch":-1""", "epoch")]
    [Arguments("https://registry.example", "updated", "", "epoch")]
    [Arguments("https://registry.example", "deleted", """, "epoch":0""", "epoch")]
    [Arguments("https://registry.example", "created", """, "epoch":0, "changed":[]""", "changed")]
    [Arguments("https://registry.example", "updated", """, "epoch":0, "changed":[42]""", "changed")]
    [Arguments("https://registry.example", "updated", """, "epoch":0, "changed":["name","name"]""", "changed")]
    [Arguments("https://registry.example", "updated", """, "epoch":0, "changed":["name\u000A"]""", "changed")]
    [Arguments("https://registry.example", "updated", """, "epoch":0, "changed":["meta.name"]""", "changed")]
    [Arguments("https://registry.example?query=1", "updated", """, "epoch":0""", "Registry-root")]
    [Arguments("/relative", "updated", """, "epoch":0""", "Registry-root")]
    public async Task BinaryEventPreparationChecksTheSourceAndLifecyclePayload(string source, string action, string fields, string? detail)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.{{action}}","id":"id",
              "source":"{{source}}","subject":"/teams/g","xregtxid":"transaction",
              "data":{"action":"io.xregistry.group.{{action}}","registry":"{{source}}",
                "xid":"/teams/g","txid":"transaction"{{fields}}} }]
            """));
        HttpRequestMessage Prepare() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive"));
        if (detail is not null)
        {
            var failure = await Assert.That(() => Prepare()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains(detail);
            return;
        }
        using var request = Prepare();
        await Assert.That(request.Headers.GetValues("ce-source").Single()).IsEqualTo(source);
    }

    [Test]
    [Arguments(""" "datacontenttype":"application/example+json; profile=registry", """, "application/example+json; profile=registry")]
    [Arguments(""" "datacontenttype":null, """, "application/json; charset=utf-8")]
    [Arguments(""" "datacontenttype":"application/xml", """, null)]
    [Arguments(""" "datacontenttype":"application/json; charset=utf-16", """, null)]
    [Arguments(""" "data_base64":"e30=", """, null)]
    public async Task BinaryEventPreparationPreservesJsonMediaTypeAndRejectsContradictoryData(string attributes,
        string? expectedContentType)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.updated","id":"id",
              "source":"https://registry.example","subject":"/teams/g",{{attributes}}
              "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example","xid":"/teams/g","epoch":0} }]
            """));
        HttpRequestMessage Prepare() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive"));
        if (expectedContentType is null)
        {
            await Assert.That(() => Prepare()).Throws<InvalidDataException>();
            return;
        }
        using var request = Prepare();
        await Assert.That(request.Content!.Headers.ContentType!.ToString()).IsEqualTo(expectedContentType);
        await Assert.That(request.Headers.Contains("ce-datacontenttype")).IsFalse();
    }

    [Test]
    [Arguments("\"urn:example:schema:2026\"", "urn:example:schema:2026", true)]
    [Arguments("\"https://schemas.example/entry%2Fvalue\"", "https://schemas.example/entry%252Fvalue", true)]
    [Arguments("null", null, true)]
    [Arguments("\"/schemas/relative\"", null, false)]
    [Arguments("42", null, false)]
    public async Task BinaryEventPreparationRetainsTheAuthoredDataSchema(string schema, string? header, bool accepted)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.updated","id":"id",
              "source":"https://registry.example","subject":"/teams/g","dataschema":{{schema}},
              "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example","xid":"/teams/g","epoch":0} }]
            """));
        HttpRequestMessage Prepare() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive"));
        if (!accepted)
        {
            var failure = await Assert.That(() => Prepare()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("dataschema");
            return;
        }
        using var request = Prepare();
        await Assert.That(request.Headers.TryGetValues("ce-dataschema", out var values) ? values.Single() : null)
            .IsEqualTo(header);
    }

    [Test]
    [Arguments(""" "describedby":"https://schemas.example/a%2Fb", "retained":false, "sequence":-4, "unset":null, """, true)]
    [Arguments(""" "bad-name":"value", """, false)]
    [Arguments(""" "sequence":2147483648, """, false)]
    [Arguments(""" "other":{"nested":true}, """, false)]
    public async Task BinaryEventPreparationTranslatesScalarCloudEventExtensions(string attributes, bool accepted)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.updated","id":"id",
              "source":"https://registry.example","subject":"/teams/g",{{attributes}}
              "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example","xid":"/teams/g","epoch":0} }]
            """));
        HttpRequestMessage Prepare() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive"));
        if (!accepted)
        {
            var failure = await Assert.That(() => Prepare()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("CloudEvent extension");
            return;
        }
        using var request = Prepare();
        await Assert.That(request.Headers.GetValues("ce-describedby").Single()).IsEqualTo("https://schemas.example/a%252Fb");
        await Assert.That(request.Headers.GetValues("ce-retained").Single()).IsEqualTo("false");
        await Assert.That(request.Headers.GetValues("ce-sequence").Single()).IsEqualTo("-4");
        await Assert.That(request.Headers.Contains("ce-unset")).IsFalse();
    }

    [Test]
    [Arguments("io.xregistry.group.updated", "/teams/g/notes/n", "subject")]
    [Arguments("io.xregistry.group.updated", "/teams/g$details", "subject")]
    [Arguments("io.xregistry.model.created", "/model", "entity or action")]
    [Arguments("io.xregistry.version.deprecated", "/teams/g/notes/n/versions/1", "entity or action")]
    [Arguments("io.xregistry.group.Updated", "/teams/g", "entity or action")]
    public async Task BinaryEventPreparationRejectsUnsupportedEventIdentities(string type, string subject, string detail)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"{{type}}","id":"id",
              "source":"https://registry.example","subject":"{{subject}}","xregtxid":"transaction",
              "data":{"action":"{{type}}","registry":"https://registry.example",
                "xid":"{{subject}}","txid":"transaction"} }]
            """));
        var failure = await Assert.That(() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive")))
            .Throws<InvalidDataException>();
        await Assert.That(failure!.Message).Contains(detail);
    }

    [Test]
    [Arguments("\"2026-01-01T01:00:00+01:00\"", "\"2026-01-01T00:00:01.0000000Z\"", true)]
    [Arguments("\"2026-02-30T00:00:00Z\"", "\"2026-01-01T00:00:00.0000000Z\"", false)]
    [Arguments("\"2026-01-01T00:00:00Z\"", "\"2026-01-01T00:00:00\"", false)]
    [Arguments("\"2026-01-01T00:00:00Z\"", "42", false)]
    public async Task BinaryEventPreparationValidatesBothTimestampPlanesWithoutRewritingThem(
        string contextTime, string payloadTime, bool valid)
    {
        var batch = new RegistryEventBatch("transaction", RegistryJson.Parse($$"""
            [{"specversion":"1.0","type":"io.xregistry.group.updated","id":"id","time":{{contextTime}},
              "source":"https://registry.example","subject":"/teams/g","xregtxid":"transaction",
              "data":{"action":"io.xregistry.group.updated","registry":"https://registry.example",
                "xid":"/teams/g","txid":"transaction","epoch":2,"time":{{payloadTime}}} }]
            """));
        HttpRequestMessage Prepare() => batch.CreateBinaryHttpRequest(0, new Uri("https://events.example/receive"));
        if (!valid)
        {
            var failure = await Assert.That(() => Prepare()).Throws<InvalidDataException>();
            await Assert.That(failure!.Message).Contains("invalid timestamp");
            return;
        }
        using var request = Prepare();
        await Assert.That(request.Headers.GetValues("ce-time").Single()).IsEqualTo(contextTime[1..^1]);
        var payload = RegistryJson.Parse(await request.Content!.ReadAsByteArrayAsync());
        await Assert.That(payload.RootElement.GetProperty("time").GetRawText()).IsEqualTo(payloadTime);
    }

    [Test]
    public async Task CorrelationReservationAndOutboxShareTheAtomicPublicationQuota()
    {
        var store = new InMemoryRegistryPersistence(maxRecords: 4);
        var engine = Create(persistence: store);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/teams/g", "{}"), "operation_limit");
        using var snapshot = await store.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords().Count()).IsEqualTo(0);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("teamscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task DefaultPointerEventsIncludeBothVersionProjectionsWithoutInventingVersionUpdates()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
              "attributes":{"oldonly":{"type":"boolean"},"newonly":{"type":"string"}}}}}}}
            """);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1","oldonly":false}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2","newonly":""}""");
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"defaultversionid":"v1"}""");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(batch => batch.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Length).IsEqualTo(1);
        await Assert.That(events[0].GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        await Assert.That(events[0].GetProperty("subject").GetString()).IsEqualTo("/teams/g/notes/n");
        var names = events[0].GetProperty("data").GetProperty("changed").EnumerateArray().Select(static value => value.GetString()).ToArray();
        await Assert.That(names.Contains("oldonly", StringComparer.Ordinal)).IsTrue();
        await Assert.That(names.Contains("newonly", StringComparer.Ordinal)).IsTrue();
        await Assert.That(names.Contains("meta.defaultversionid", StringComparer.Ordinal)).IsTrue();
        await Assert.That(names.Contains("meta.epoch", StringComparer.Ordinal)).IsTrue();
        await Assert.That(names.Contains("meta.modifiedat", StringComparer.Ordinal)).IsTrue();
        await Assert.That(names.Count(static name => name == "versionid")).IsEqualTo(1);
        await Assert.That(names.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(names.Length);
        await Assert.That(names.Contains("note", StringComparer.Ordinal)).IsFalse();
    }

    [Test]
    public async Task DefaultPointerEventsIncludeTheStoredDocumentAttributeWithoutUpdatingVersions()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v1$details",
            """{"contenttype":"application/json","file":{"value":1}}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v2$details",
            """{"contenttype":"application/json","file":{"value":2}}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null, new KeyValuePair<string, string?>("inline", "file")))
            .Metadata!.RootElement;
        await Assert.That(before.GetProperty("versionid").GetString()).IsEqualTo("v2");
        await Assert.That(before.GetProperty("file").GetProperty("value").GetInt32()).IsEqualTo(2);
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/files/f/meta", """{"defaultversionid":"v1"}""");
        var after = (await Send(engine, RegistryAction.Read, "/teams/g/files/f$details", null, new KeyValuePair<string, string?>("inline", "file")))
            .Metadata!.RootElement;
        await Assert.That(after.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(after.GetProperty("file").GetProperty("value").GetInt32()).IsEqualTo(1);
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(batch => batch.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Length).IsEqualTo(1);
        await Assert.That(events[0].GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        await Assert.That(events[0].GetProperty("subject").GetString()).IsEqualTo("/teams/g/files/f");
        var names = events[0].GetProperty("data").GetProperty("changed").EnumerateArray().Select(static value => value.GetString()).ToArray();
        await Assert.That(names.Contains("file", StringComparer.Ordinal)).IsTrue();
        await Assert.That(names.Contains("filebase64", StringComparer.Ordinal)).IsFalse();
        await Assert.That(names.Contains("meta.defaultversionid", StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task DefaultPointerEventsDistinguishEmptyStoredDocumentsFromExternalOnlyContent(
        bool previousStored, bool nextStored)
    {
        var engine = CreateDocumentReferenceEngine();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v1$details", nextStored
            ? """{"filebase64":""}"""
            : """{"fileurl":"https://documents.example/v1"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v2$details", previousStored
            ? """{"filebase64":""}"""
            : """{"fileurl":"https://documents.example/v2"}""");
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/files/f/meta", """{"defaultversionid":"v1"}""");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(batch => batch.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Length).IsEqualTo(1);
        await Assert.That(events[0].GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        var names = events[0].GetProperty("data").GetProperty("changed").EnumerateArray().Select(static value => value.GetString()).ToArray();
        await Assert.That(names.Contains("file", StringComparer.Ordinal)).IsEqualTo(previousStored || nextStored);
        await Assert.That(names.Contains("fileurl", StringComparer.Ordinal)).IsEqualTo(!previousStored || !nextStored);
        await Assert.That(names.Count(static name => name == "file")).IsEqualTo(previousStored || nextStored ? 1 : 0);
    }

    [Test]
    [Arguments("")]
    [Arguments("AAE=")]
    public async Task ExternalReferenceReplacementReportsRemovalOfTheStoredDocument(string base64)
    {
        var engine = CreateDocumentReferenceEngine();
        await Send(engine, RegistryAction.Replace, "/teams/g/files/f/versions/v1$details",
            $$"""{"filebase64":"{{base64}}"}""");
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/files/f/versions/v1$details",
            """{"fileurl":"https://documents.example/replacement"}""");
        var redirected = await Send(engine, RegistryAction.Read, "/teams/g/files/f");
        await Assert.That(redirected.Kind).IsEqualTo(RegistryResultKind.SeeOther);
        await Assert.That(redirected.Location!.AbsoluteUri).IsEqualTo("https://documents.example/replacement");
        await Assert.That(redirected.Document).IsNull();
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(batch => batch.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.resource.updated", "io.xregistry.version.updated"], StringComparer.Ordinal);
        foreach (var item in events)
        {
            var names = item.GetProperty("data").GetProperty("changed").EnumerateArray().Select(static value => value.GetString()).ToArray();
            await Assert.That(names.Contains("file", StringComparer.Ordinal)).IsTrue();
            await Assert.That(names.Contains("fileurl", StringComparer.Ordinal)).IsTrue();
            await Assert.That(names.Contains("filebase64", StringComparer.Ordinal)).IsFalse();
        }
    }

    [Test]
    public async Task BinaryDocumentReplacementNamesTheDocumentOnResourceAndVersionUpdates()
    {
        var engine = Create();
        const string resource = "/teams/g/files/f";
        const string version = resource + "/versions/v1";
        await Send(engine, RegistryAction.Replace, version + "$details", """{"filebase64":"AAE="}""");
        var update = await Send(engine, RegistryAction.Patch, version + "$details", """{"filebase64":"AgM="}""");
        var events = await EventsFor(engine, update);
        await Assert.That(events.Select(item => item.GetProperty("type").GetString()!))
            .IsEquivalentTo(["io.xregistry.resource.updated", "io.xregistry.version.updated"], StringComparer.Ordinal);
        foreach (var item in events)
        {
            var names = ChangedNames(item);
            await Assert.That(names.Count(static name => name == "file")).IsEqualTo(1);
            await Assert.That(names.Contains("filebase64", StringComparer.Ordinal)).IsFalse();
        }
        var bytes = (await Send(engine, RegistryAction.Read, resource + "$details", null,
            new KeyValuePair<string, string?>("inline", "file"), new KeyValuePair<string, string?>("binary", null))).Metadata!.RootElement;
        await Assert.That(bytes.GetProperty("filebase64").GetString()).IsEqualTo("AgM=");
    }

    [Test]
    public async Task CreationAndDeprecationRemainSeparateWhileLifecycleUpdatesCoalesce()
    {
        var engine = Create();
        var result = await Send(engine, RegistryAction.Replace, "/teams/g", """
            {"deprecated":{"effective":"2025-01-01T00:00:00Z"},"notes":{"n":{}}}
            """);
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single();
        var group = batch.Events.RootElement.EnumerateArray().Where(static item => item.GetProperty("subject").GetString() == "/teams/g").ToArray();
        await Assert.That(group.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.group.created", "io.xregistry.group.deprecated"], StringComparer.Ordinal);
        var createdGroup = group.Single(static item => item.GetProperty("type").GetString() == "io.xregistry.group.created");
        await Assert.That(createdGroup.GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
        await AssertEventEpochMatchesRead(engine, createdGroup, "/teams/g");
        var deprecatedEvent = group.Single(static item => item.GetProperty("type").GetString() == "io.xregistry.group.deprecated");
        await Assert.That(HasChangedData(deprecatedEvent)).IsFalse();
        await Assert.That(group.All(item => item.GetProperty("xregtxid").GetString() == result.CorrelationId)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CrossReferenceResourceEventsUseTheFinalVisibleEpochs(bool secondHop)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target", """{"name":"target"}""");
        var target = "/teams/g/notes/target";
        if (secondHop)
        {
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/first-alias",
                "{\"meta\":{\"xref\":\"" + target + "\"}}");
            target = "/teams/g/notes/first-alias";
        }

        const string alias = "/teams/g/notes/alias";
        var result = await Send(engine, RegistryAction.Replace, alias,
            "{\"meta\":{\"xref\":\"" + target + "\"}}");
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(secondHop
                ? ["io.xregistry.group.updated", "io.xregistry.resource.created"]
                : ["io.xregistry.group.updated", "io.xregistry.resource.created", "io.xregistry.version.created"],
                StringComparer.Ordinal);
        var resourceEvent = events
            .Single(item => item.GetProperty("subject").GetString() == alias);

        await Assert.That(resourceEvent.GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.created");
        if (secondHop)
        {
            await AssertDanglingEventEpochs(store, resourceEvent, alias);
        }
        else
        {
            await AssertEventEpochMatchesRead(engine, resourceEvent, alias, alias + "/meta");
        }
    }

    [Test]
    public async Task RetentionPublishesBothVersionEventsForTheTargetAndItsAlias()
    {
        const string target = "/teams/g/notes/n";
        const string alias = "/teams/g/notes/alias";
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{
              "singular":"note","hasdocument":false,"versionmode":"semver","maxversions":2,"singleversionroot":true
            }}}}}
            """);
        await Send(engine, RegistryAction.Replace, target + "/versions/3.0.0", "{}");
        await Send(engine, RegistryAction.Replace, alias, """{"meta":{"xref":"/teams/g/notes/n"}}""");
        var result = await Send(engine, RegistryAction.Patch, target + "/versions", """{"1.0.0":{},"2.0.0":{}}""");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        foreach (var resource in new[] { target, alias })
        {
            var subject = resource + "/versions/1.0.0";
            var transient = events.Where(item => item.GetProperty("subject").GetString() == subject).ToArray();
            await Assert.That(transient.Length).IsEqualTo(2);
            await Assert.That(transient[0].GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.created");
            await Assert.That(transient[0].GetProperty("data").GetProperty("epoch").GetInt32()).IsEqualTo(0);
            await Assert.That(transient[1].GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.deleted");
            await Assert.That(transient[1].GetProperty("data").TryGetProperty("epoch", out _)).IsFalse();
            await Assert.That(events.Single(item => item.GetProperty("subject").GetString() == resource)
                .GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
            var versions = (await Send(engine, RegistryAction.Read, resource + "/versions")).Metadata!.RootElement;
            await Assert.That(versions.EnumerateObject().Select(static item => item.Name))
                .IsEquivalentTo(["2.0.0", "3.0.0"], StringComparer.Ordinal);
        }
        using var handler = new RetryTestReceiver();
        using var client = new HttpClient(handler, disposeHandler: false);
        var sink = new RegistryBinaryHttpEventSink(client, new Uri("https://events.example/receive"));
        await Assert.That(async () => await sink.PublishAsync(batch)).Throws<HttpRequestException>();
        await sink.PublishAsync(batch);
        await Assert.That(handler.Ids.Skip(1)).IsEquivalentTo(events.Select(item => item.GetProperty("id").GetString()!),
            StringComparer.Ordinal);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task DeletingACrossReferenceReportsOnlyItsFormerlyVisibleVersions(bool secondHop, bool deleteGroup)
    {
        var engine = Create();
        const string target = "/teams/g/notes/target";
        const string firstAlias = "/teams/g/notes/first";
        const string alias = "/teams/aliases/notes/alias";
        await Send(engine, RegistryAction.Replace, target + "/versions/v1", """{"name":"first"}""");
        await Send(engine, RegistryAction.Replace, target + "/versions/v2", """{"name":"second"}""");
        await Send(engine, RegistryAction.Patch, target + "/meta", """{"deprecated":{"effective":"2025-01-01T00:00:00Z"}}""");
        if (secondHop)
        {
            await Send(engine, RegistryAction.Replace, firstAlias, "{\"meta\":{\"xref\":\"" + target + "\"}}");
        }
        await Send(engine, RegistryAction.Replace, alias,
            "{\"meta\":{\"xref\":\"" + (secondHop ? firstAlias : target) + "\"}}");

        var deletion = await Send(engine, RegistryAction.Delete, deleteGroup ? "/teams/aliases" : alias, null);
        var events = await EventsFor(engine, deletion);
        var projected = events.Where(item => item.GetProperty("subject").GetString()!.StartsWith(alias, StringComparison.Ordinal))
            .Select(item => item.GetProperty("type").GetString() + ":" + item.GetProperty("subject").GetString()).ToArray();
        await Assert.That(projected).IsEquivalentTo(secondHop
            ? ["io.xregistry.resource.deleted:" + alias]
            : ["io.xregistry.resource.deleted:" + alias, "io.xregistry.version.deleted:" + alias + "/versions/v1",
                "io.xregistry.version.deleted:" + alias + "/versions/v2"], StringComparer.Ordinal);
        await Assert.That(events.Any(item => item.GetProperty("subject").GetString()!.StartsWith(target, StringComparison.Ordinal)))
            .IsFalse();
        var retained = await Send(engine, RegistryAction.Read, target + "/versions/v2", null);
        await Assert.That(retained.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("second");
    }

    [Test]
    [Arguments("shared")]
    [Arguments("second")]
    public async Task CrossReferenceConversionReportsTheVisibleVersionDeltaAndEpochs(string retainedName)
    {
        var engine = await CreateVersionedNotes();
        const string source = "/teams/g/notes/n";
        const string target = "/teams/g/notes/target";
        await Send(engine, RegistryAction.Replace, target + "/versions/v2", "{\"name\":\"" + retainedName + "\"}");
        await Send(engine, RegistryAction.Replace, target + "/versions/v3", """{"name":"target-only"}""");
        const string deprecation = """{"deprecated":{"effective":"2025-01-01T00:00:00Z","reason":"retired"}}""";
        await Send(engine, RegistryAction.Patch, source + "/meta", deprecation);
        await Send(engine, RegistryAction.Patch, target + "/meta", deprecation);
        var conversion = await Send(engine, RegistryAction.Patch, source + "/meta",
            """{"xref":"/teams/g/notes/target"}""");
        var events = await EventsFor(engine, conversion);
        await Assert.That(events.Select(item =>
                item.GetProperty("type").GetString() + ":" + item.GetProperty("subject").GetString()).ToArray())
            .IsEquivalentTo([
                "io.xregistry.resource.updated:" + source,
                "io.xregistry.resource.deprecated:" + source,
                "io.xregistry.version.deleted:" + source + "/versions/v1",
                "io.xregistry.version.updated:" + source + "/versions/v2",
                "io.xregistry.version.created:" + source + "/versions/v3"
            ], StringComparer.Ordinal);
        var transition = events.Single(item => item.GetProperty("type").GetString() == "io.xregistry.resource.deprecated");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == conversion.CorrelationId);
        await Assert.That(batch.DeprecationTransitions[transition.GetProperty("id").GetString()!])
            .IsEqualTo(RegistryDeprecationTransition.SetOrChanged);
        foreach (var id in new[] { "v2", "v3" })
        {
            var subject = source + "/versions/" + id;
            await AssertEventEpochMatchesRead(engine, events.Single(item => item.GetProperty("subject").GetString() == subject), subject);
        }
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == conversion.CorrelationId &&
            item.GetProperty("data").GetProperty("txid").GetString() == conversion.CorrelationId)).IsTrue();

        var removal = await Send(engine, RegistryAction.Patch, source + "/meta", """{"xref":null}""");
        var reverted = await EventsFor(engine, removal);
        await Assert.That(reverted.Count(item => item.GetProperty("type").GetString() == "io.xregistry.resource.updated" &&
            item.GetProperty("subject").GetString() == source)).IsEqualTo(1);
        var visible = await Send(engine, RegistryAction.Read, source + "/meta", null);
        var local = visible.Metadata!.RootElement.GetProperty("defaultversionid").GetString();
        await Assert.That(reverted.Where(item => item.GetProperty("type").GetString()!.StartsWith("io.xregistry.version.", StringComparison.Ordinal))
            .Select(item => item.GetProperty("type").GetString() + ":" + item.GetProperty("subject").GetString()).ToArray())
            .IsEquivalentTo([
                "io.xregistry.version.deleted:" + source + "/versions/v2",
                "io.xregistry.version.deleted:" + source + "/versions/v3",
                "io.xregistry.version.created:" + source + "/versions/" + local
            ], StringComparer.Ordinal);
    }

    [Test]
    public async Task UnlinkReportsOnlyAnUpdateForAVersionVisibleOnBothSides()
    {
        var engine = Create();
        const string alias = "/teams/g/notes/alias";
        const string target = "/teams/g/notes/target";
        await Send(engine, RegistryAction.Replace, target + "/versions/1", """{"name":"target"}""");
        await Send(engine, RegistryAction.Replace, alias, """{"meta":{"xref":"/teams/g/notes/target"}}""");
        var removed = await Send(engine, RegistryAction.Patch, alias + "/meta", """{"xref":null}""");
        var local = (await Send(engine, RegistryAction.Read, alias + "/versions/1")).Metadata!.RootElement;
        await Assert.That(local.TryGetProperty("name", out _)).IsFalse();
        var versionEvent = (await EventsFor(engine, removed)).Single(item =>
            item.GetProperty("type").GetString()!.StartsWith("io.xregistry.version.", StringComparison.Ordinal));
        await Assert.That(versionEvent.GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.updated");
        await Assert.That(versionEvent.GetProperty("subject").GetString()).IsEqualTo(alias + "/versions/1");
    }

    [Test]
    public async Task TargetVersionAndDeprecationChangesAlsoReachDirectAliases()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = await CreateVersionedNotes(store);
        const string target = "/teams/g/notes/n";
        const string alias = "/teams/g/notes/alias";
        const string otherAlias = "/teams/g/notes/other-alias";
        const string secondHop = "/teams/g/notes/second-hop";
        await Send(engine, RegistryAction.Replace, alias, """{"meta":{"xref":"/teams/g/notes/n"}}""");
        await Send(engine, RegistryAction.Replace, otherAlias, """{"meta":{"xref":"/teams/g/notes/n"}}""");
        await Send(engine, RegistryAction.Replace, secondHop, """{"meta":{"xref":"/teams/g/notes/alias"}}""");

        var change = await Send(engine, RegistryAction.Patch, target + "/versions/v2", """{"name":"new nondefault"}""");
        var events = await EventsFor(engine, change);
        await Assert.That(events.Select(item => item.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo([alias + "/versions/v2", otherAlias + "/versions/v2", target + "/versions/v2"], StringComparer.Ordinal);
        foreach (var item in events)
        {
            await Assert.That(item.GetProperty("xregtxid").GetString()).IsEqualTo(change.CorrelationId);
        }
        var projected = events.Single(item => item.GetProperty("subject").GetString() == alias + "/versions/v2");
        await Assert.That(projected.GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.updated");
        await AssertEventEpochMatchesRead(engine, projected, alias + "/versions/v2");

        var deprecated = await Send(engine, RegistryAction.Patch, target + "/meta",
            """{"deprecated":{"effective":"2025-01-01T00:00:00Z","reason":"retired"}}""");
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == deprecated.CorrelationId);
        var aliasEvents = batch.Events.RootElement.EnumerateArray()
            .Where(item => item.GetProperty("subject").GetString() == alias).ToArray();
        var lifecycle = aliasEvents.Single(item => item.GetProperty("type").GetString() == "io.xregistry.resource.updated");
        await Assert.That(ChangedNames(lifecycle)).Contains("meta.deprecated");
        await AssertEventEpochMatchesRead(engine, lifecycle, alias, alias + "/meta");
        var transition = aliasEvents.Single(item => item.GetProperty("type").GetString() == "io.xregistry.resource.deprecated");
        await Assert.That(batch.DeprecationTransitions[transition.GetProperty("id").GetString()!])
            .IsEqualTo(RegistryDeprecationTransition.SetOrChanged);

        var deleted = await Send(engine, RegistryAction.Delete, target, null);
        var deletionEvents = await EventsFor(engine, deleted);
        var aliasDeletions = deletionEvents.Where(item => item.GetProperty("type").GetString() == "io.xregistry.version.deleted")
            .Select(item => item.GetProperty("subject").GetString()!).Where(subject => subject.StartsWith(alias + "/", StringComparison.Ordinal));
        await Assert.That(aliasDeletions.ToArray()).IsEquivalentTo([alias + "/versions/v1", alias + "/versions/v2"], StringComparer.Ordinal);
        var aliasChanged = deletionEvents.Single(item => item.GetProperty("subject").GetString() == alias &&
            item.GetProperty("type").GetString() == "io.xregistry.resource.updated");
        await AssertDanglingEventEpochs(store, aliasChanged, alias);
        var deletionBatch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == deleted.CorrelationId);
        await Assert.That(deletionBatch.UnavailableDefaultEpochs).Contains(aliasChanged.GetProperty("id").GetString()!);

        var recreate = await Send(engine, RegistryAction.Replace, target + "/versions/new", """{"name":"new target"}""");
        var restored = (await EventsFor(engine, recreate)).Single(item =>
            item.GetProperty("subject").GetString() == alias + "/versions/new");
        await Assert.That(restored.GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.created");
        await AssertEventEpochMatchesRead(engine, restored, alias + "/versions/new");
    }

    [Test]
    public async Task TargetDefaultSwitchProjectsTheVisibleResourceChangesWithoutUpdatingAliasVersions()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
              "attributes":{"oldonly":{"type":"boolean"},"newonly":{"type":"string"}}}}}}}
            """);
        const string target = "/teams/g/notes/n";
        const string alias = "/teams/g/notes/alias";
        await Send(engine, RegistryAction.Replace, target, """{"versionid":"v1","oldonly":false}""");
        await Send(engine, RegistryAction.Post, target, """{"versionid":"v2","newonly":""}""");
        await Send(engine, RegistryAction.Replace, alias, """{"meta":{"xref":"/teams/g/notes/n"}}""");
        var result = await Send(engine, RegistryAction.Patch, target + "/meta", """{"defaultversionid":"v1"}""");
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(item => item.GetProperty("subject").GetString()!))
            .IsEquivalentTo([target, alias], StringComparer.Ordinal);
        var targetEvent = events.Single(item => item.GetProperty("subject").GetString() == target);
        var aliasEvent = events.Single(item => item.GetProperty("subject").GetString() == alias);
        await Assert.That(aliasEvent.GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        await Assert.That(aliasEvent.GetProperty("xregtxid").GetString()).IsEqualTo(result.CorrelationId);
        var names = ChangedNames(aliasEvent);
        await Assert.That(names).IsEquivalentTo(ChangedNames(targetEvent), StringComparer.Ordinal);
        foreach (var name in new[] { "oldonly", "newonly", "versionid", "meta.defaultversionid" })
        {
            await Assert.That(names.Contains(name, StringComparer.Ordinal)).IsTrue();
        }
        await AssertEventEpochMatchesRead(engine, aliasEvent, alias, alias + "/meta");
    }

    [Test]
    public async Task CrossReferenceAndLocalResourceCreationReportsBothVisibleVersions()
    {
        var engine = Create();
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/target/versions/remote", """{"name":"target"}""");
        var result = await Send(engine, RegistryAction.Patch, "/teams/g", """
            {"notes":{"fresh":{"versionid":"local"},"alias":{"meta":{"xref":"/teams/g/notes/target"}}}}
            """);
        var events = await EventsFor(engine, result);
        var resources = events.Where(static item => item.GetProperty("type").GetString() == "io.xregistry.resource.created").ToArray();
        await Assert.That(resources.Select(static item => item.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(["/teams/g/notes/fresh", "/teams/g/notes/alias"], StringComparer.Ordinal);
        var versions = events.Where(static item => item.GetProperty("type").GetString()!.StartsWith("io.xregistry.version.", StringComparison.Ordinal))
            .ToArray();
        await Assert.That(versions.Select(static item => item.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(["/teams/g/notes/fresh/versions/local", "/teams/g/notes/alias/versions/remote"],
                StringComparer.Ordinal);
        foreach (var version in versions)
        {
            await Assert.That(version.GetProperty("type").GetString()).IsEqualTo("io.xregistry.version.created");
            await AssertEventEpochMatchesRead(engine, version, version.GetProperty("subject").GetString()!);
        }
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == result.CorrelationId)).IsTrue();
    }

    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("resource")]
    [Arguments("version")]
    public async Task UpdatedLifecycleEventsCarryFinalEpochsAndResourceMetaEpoch(string target)
    {
        var engine = target == "version" ? await CreateVersionedNotes() : Create();

        // Creating a nested entity also updates the Registry in the same interaction.
        var created = target == "version" ? null :
            await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", "{}");
        JsonElement lifecycleEvent;
        string eventType;
        string readPath;
        string? metaPath = null;
        if (target == "registry")
        {
            lifecycleEvent = (await EventsFor(engine, created!))
                .Single(item => item.GetProperty("subject").GetString() == "/");
            eventType = "io.xregistry.registry.updated";
            readPath = "/";
        }
        else
        {
            var subject = target switch
            {
                "group" => "/teams/g",
                "resource" => "/teams/g/notes/n",
                "version" => "/teams/g/notes/n/versions/v1",
                _ => throw new ArgumentOutOfRangeException(nameof(target))
            };
            var (path, body, entity) = target switch
            {
                "group" => (subject, """{"name":"group-updated"}""", "group"),
                "resource" => (subject + "/meta", """{"labels":{"site":"west"}}""", "resource"),
                "version" => (subject, """{"name":"version-updated"}""", "version"),
                _ => throw new ArgumentOutOfRangeException(nameof(target))
            };
            var update = await Send(engine, RegistryAction.Patch, path, body);
            lifecycleEvent = (await EventsFor(engine, update))
                .Single(item => item.GetProperty("subject").GetString() == subject);
            eventType = "io.xregistry." + entity + ".updated";
            readPath = subject;
            if (target == "resource") { metaPath = subject + "/meta"; }
        }

        await Assert.That(lifecycleEvent.GetProperty("type").GetString()).IsEqualTo(eventType);
        await AssertEventEpochMatchesRead(engine, lifecycleEvent, readPath, metaPath);
    }

    [Test]
    public async Task RepeatedResourceUpdatesCoalesceChangedNamesAndKeepFinalEpochs()
    {
        var engine = Create("""
            {"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false,
              "attributes":{"oldonly":{"type":"boolean"},"newonly":{"type":"string"}}}}}}}
            """);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"versionid":"v1","oldonly":false}""");
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", """{"versionid":"v2","newonly":""}""");

        // This one operation records the ordinary Resource update and the default-Version projection update.
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta",
            """{"defaultversionid":"v1","labels":{"site":"west"}}""");
        var events = await EventsFor(engine, result);
        await Assert.That(events.Length).IsEqualTo(1);
        var resourceEvent = events.Single();
        await Assert.That(resourceEvent.GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        await Assert.That(resourceEvent.GetProperty("subject").GetString()).IsEqualTo("/teams/g/notes/n");
        var mergedNames = ChangedNames(resourceEvent);
        await Assert.That(mergedNames).IsEquivalentTo([
            "ancestorid", "createdat", "epoch", "isdefault", "meta.defaultversionid",
            "meta.defaultversionsticky", "meta.defaultversionurl", "meta.epoch", "meta.labels",
            "meta.modifiedat", "modifiedat", "newonly", "noteid", "oldonly", "self", "versionid", "xid"
        ], StringComparer.Ordinal);
        await AssertEventEpochMatchesRead(engine, resourceEvent, "/teams/g/notes/n", "/teams/g/notes/n/meta");
    }

    [Test]
    public async Task ModelUpdatesProduceDistinctPreparedAdministrativeEvents()
    {
        var engine = Create();
        var result = await Send(engine, RegistryAction.Replace, "/modelsource",
            Model.Replace("\"maxversions\":2", "\"maxversions\":3", StringComparison.Ordinal));
        var events = (await engine.ReadEventBatchesAsync(Writer())).Single().Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.registry.updated", "io.xregistry.model.updated", "io.xregistry.modelsource.updated"], StringComparer.Ordinal);
        await Assert.That(events.Single(static item => item.GetProperty("subject").GetString() == "/model")
            .GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
        await Assert.That(events.Single(static item => item.GetProperty("subject").GetString() == "/modelsource")
            .GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
        await Assert.That(ChangedNames(events.Single(static item => item.GetProperty("subject").GetString() == "/")))
            .IsEquivalentTo(["epoch", "modifiedat", "model", "modelsource"], StringComparer.Ordinal);
        await Assert.That(events.Any(item => item.TryGetProperty("xregcorrelationid", out _))).IsFalse();
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == result.CorrelationId &&
            item.GetProperty("data").GetProperty("txid").GetString() == result.CorrelationId)).IsTrue();
    }

    [Test]
    public async Task ModelSourceUpdateWithUnchangedEffectiveModelDoesNotReportModelUpdate()
    {
        var engine = Create();
        var source = Model.Replace("\"maxversions\":2", "\"maxversions\":2,\"hasdocument\":true", StringComparison.Ordinal);
        var result = await Send(engine, RegistryAction.Replace, "/modelsource", source);
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.registry.updated", "io.xregistry.modelsource.updated"], StringComparer.Ordinal);
        var registry = events.Single(static item => item.GetProperty("subject").GetString() == "/");
        await Assert.That(ChangedNames(registry)).IsEquivalentTo(["epoch", "modifiedat", "modelsource"], StringComparer.Ordinal);
    }

    [Test]
    public async Task ReplacingModelSourceWithEqualJsonDoesNotReportAdministrativeAttributeChanges()
    {
        var engine = Create();
        var source = Model.Replace("\"singular\":\"team\"", "\"singular\" : \"team\"", StringComparison.Ordinal);
        var result = await Send(engine, RegistryAction.Replace, "/modelsource", source);
        var events = await EventsFor(engine, result);
        var registry = events.Single();
        await Assert.That(registry.GetProperty("type").GetString()).IsEqualTo("io.xregistry.registry.updated");
        await Assert.That(ChangedNames(registry)).IsEquivalentTo(["epoch", "modifiedat"], StringComparer.Ordinal);
    }

    [Test]
    public async Task RecompilingUnchangedModelSourceReportsAnEffectiveIncludeChange()
    {
        const string source = """{"$include":"https://models.example/model"}""";
        var resolver = new MutableEventModelResolver();
        var compilation = new RegistryModelCompilationOptions { Resolver = resolver };
        var engine = new RegistryEngine(new()
        {
            RegistryId = "test",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(source), compilation),
            ModelCompilation = compilation
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        resolver.Included = Model.Replace("\"maxversions\":2", "\"maxversions\":3", StringComparison.Ordinal);

        var result = await Send(engine, RegistryAction.Replace, "/modelsource", source);
        var events = await EventsFor(engine, result);
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.registry.updated", "io.xregistry.model.updated"], StringComparer.Ordinal);
        var registry = events.Single(static item => item.GetProperty("subject").GetString() == "/");
        await Assert.That(ChangedNames(registry)).IsEquivalentTo(["epoch", "modifiedat", "model"], StringComparer.Ordinal);
    }

    private sealed class MutableEventModelResolver : IRegistryModelResolver
    {
        internal string Included { get; set; } = Model;

        public RegistryJson Resolve(Uri documentUri) => RegistryJson.Parse(Included);
    }

    [Test]
    public async Task RegistryAttributeUpdatesReportChangedNamesAndFinalEpoch()
    {
        var engine = Create();
        var result = await Send(engine, RegistryAction.Patch, "/", """{"name":"registry"}""");
        var registryEvent = (await EventsFor(engine, result)).Single();

        await Assert.That(registryEvent.GetProperty("type").GetString()).IsEqualTo("io.xregistry.registry.updated");
        await Assert.That(ChangedNames(registryEvent))
            .IsEquivalentTo(["epoch", "modifiedat", "name"], StringComparer.Ordinal);
        await AssertEventEpochMatchesRead(engine, registryEvent, "/");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReapplyingTheSameCapabilitiesDoesNotReportACapabilityChange(bool rootPatch)
    {
        var engine = MutableEngine();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");
        var result = rootPatch
            ? await Send(engine, RegistryAction.Patch, "/", """{"capabilities":{"pagination":true},"name":"updated"}""")
            : await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");

        var registry = (await EventsFor(engine, result)).Single();
        await Assert.That(registry.GetProperty("type").GetString()).IsEqualTo("io.xregistry.registry.updated");
        await Assert.That(ChangedNames(registry)).IsEquivalentTo(
            rootPatch ? ["epoch", "modifiedat", "name"] : ["epoch", "modifiedat"], StringComparer.Ordinal);
    }

    [Test]
    public async Task CapabilityUpdatesEmitBothCapabilityAndRegistryEvents()
    {
        var engine = MutableEngine();
        var result = await Send(engine, RegistryAction.Patch, "/", """{"capabilities":{"pagination":true}}""");
        var events = await EventsFor(engine, result);
        var registryEvent = events.Single(static item => item.GetProperty("subject").GetString() == "/");
        var capabilitiesEvent = events.Single(static item =>
            item.GetProperty("subject").GetString() == "/capabilities");

        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo([
                "io.xregistry.capabilities.updated",
                "io.xregistry.registry.updated"
            ], StringComparer.Ordinal);
        await Assert.That(ChangedNames(registryEvent))
            .IsEquivalentTo(["capabilities", "epoch", "modifiedat"], StringComparer.Ordinal);
        await Assert.That(ChangedNames(capabilitiesEvent)).IsEquivalentTo(["flags", "pagination"], StringComparer.Ordinal);
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == result.CorrelationId &&
            item.GetProperty("data").GetProperty("txid").GetString() == result.CorrelationId)).IsTrue();
        await AssertEventEpochMatchesRead(engine, registryEvent, "/");
    }

    [Test]
    public async Task OutboxEventsAreAtomicDeduplicatedAndCorrelated()
    {
        var engine = Create();
        var result = await Send(engine, RegistryAction.Replace, "/teams/g/notes/n", """{"name":"created"}""");
        var batches = await engine.ReadEventBatchesAsync(Writer());
        await Assert.That(batches.Count).IsEqualTo(1);
        await Assert.That(batches[0].CorrelationId).IsEqualTo(result.CorrelationId);
        var events = batches[0].Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Select(static item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.registry.updated", "io.xregistry.group.created",
                "io.xregistry.resource.created", "io.xregistry.version.created"], StringComparer.Ordinal);
        await Assert.That(events.Select(static item => item.GetProperty("subject").GetString()).Distinct().Count()).IsEqualTo(4);
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == result.CorrelationId)).IsTrue();
        await Assert.That(events.Select(static item => item.GetProperty("time").GetString()).Distinct().Count()).IsEqualTo(1);
        var registryEvent = events.Single(static item => item.GetProperty("subject").GetString() == "/");
        var groupEvent = events.Single(static item => item.GetProperty("subject").GetString() == "/teams/g");
        var resourceEvent = events.Single(static item => item.GetProperty("subject").GetString() == "/teams/g/notes/n");
        var versionEvent = events.Single(static item =>
            item.GetProperty("type").GetString() == "io.xregistry.version.created");
        await AssertEventEpochMatchesRead(engine, registryEvent, "/");
        await AssertEventEpochMatchesRead(engine, groupEvent, "/teams/g");
        await AssertEventEpochMatchesRead(engine, resourceEvent, "/teams/g/notes/n", "/teams/g/notes/n/meta");
        await AssertEventEpochMatchesRead(engine, versionEvent, versionEvent.GetProperty("subject").GetString()!);
        await Assert.That(resourceEvent.GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
        await Assert.That(versionEvent.GetProperty("data").TryGetProperty("changed", out _)).IsFalse();
        await Assert.That(ChangedNames(events.Single(static item => item.GetProperty("subject").GetString() == "/")))
            .IsEquivalentTo(["epoch", "modifiedat", "teams", "teamscount"], StringComparer.Ordinal);
        await Assert.That(async () => await Send(engine, RegistryAction.Patch, "/", """{"teams":{"bad":{"unknown":1}}}"""))
            .Throws<RegistryException>();
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(1);
        await engine.AcknowledgeEventBatchAsync(result.CorrelationId!, Writer());
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    private static RegistryEngine CreateDocumentReferenceEngine() => new(new()
    {
        RegistryId = "event-documents",
        PublicRoot = new Uri("https://registry.example"),
        Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
        DocumentReferencePolicy = new ValidationIntegrationTests.ReferencePolicy()
    }, new InMemoryRegistryPersistence(), new PermitPolicy());

    private static async Task<RegistryEngine> CreateVersionedNotes(IRegistryPersistence? store = null)
    {
        var engine = Create(persistence: store);
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/v1", """{"name":"first"}""");
        await Send(engine, RegistryAction.Replace, "/teams/g/notes/n/versions/v2", """{"name":"second"}""");
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta",
            """{"defaultversionid":"v1","defaultversionsticky":true}""");
        return engine;
    }

    private static async Task<JsonElement[]> EventsFor(RegistryEngine engine, RegistryResult result) =>
        (await engine.ReadEventBatchesAsync(Writer())).Single(batch => batch.CorrelationId == result.CorrelationId)
            .Events.RootElement.EnumerateArray().ToArray();

    private static string[] ChangedNames(JsonElement item) => item.GetProperty("data").GetProperty("changed")
        .EnumerateArray().Select(static value => value.GetString()!).ToArray();

    private static bool HasChangedData(JsonElement cloudEvent) =>
        cloudEvent.TryGetProperty("data", out var data) && data.TryGetProperty("changed", out _);

    private static async Task AssertDanglingEventEpochs(InMemoryRegistryPersistence store, JsonElement item, string path)
    {
        using var snapshot = await store.ReadSnapshotAsync();
        var epoch = snapshot.Find(path)!.Metadata.RootElement.GetProperty("attributes").GetProperty("epoch").GetUInt64();
        var data = item.GetProperty("data");
        await Assert.That(data.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch);
        await Assert.That(data.GetProperty("meta.epoch").GetUInt64()).IsEqualTo(epoch);
    }

    private static async Task AssertEventEpochMatchesRead(RegistryEngine engine, JsonElement item, string path,
        string? metaPath = null)
    {
        var expectedEpoch = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement
            .GetProperty("epoch").GetUInt64();
        var data = item.GetProperty("data");
        await Assert.That(data.GetProperty("epoch").GetUInt64()).IsEqualTo(expectedEpoch);
        if (metaPath is not null)
        {
            var expectedMetaEpoch = (await Send(engine, RegistryAction.Read, metaPath)).Metadata!.RootElement
                .GetProperty("epoch").GetUInt64();
            await Assert.That(data.GetProperty("meta.epoch").GetUInt64()).IsEqualTo(expectedMetaEpoch);
        }
    }

    private sealed class EventClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class RetryTestReceiver : HttpMessageHandler
    {
        internal List<string> Ids { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Ids.Add(request.Headers.GetValues("ce-id").Single());
            return Task.FromResult(new HttpResponseMessage(Ids.Count == 1
                ? System.Net.HttpStatusCode.ServiceUnavailable
                : System.Net.HttpStatusCode.NoContent));
        }

    }

    private sealed class ResponseReservationTestStore(bool uncertain) : IRegistryPersistence
    {
        private readonly InMemoryRegistryPersistence inner = new();
        internal int Attempts { get; private set; }
        public bool IsReadOnly => false;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default)
        {
            if (++Attempts == 1)
            {
                if (uncertain) { throw new RegistryCommitOutcomeUnknownException("Uncertain test outcome."); }
                throw new RegistryConcurrencyException();
            }
            return inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
        }
    }
}
