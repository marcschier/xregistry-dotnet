// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class RegistryDeprecationLifecycleTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RemovalBeforeEffectiveIsRejectedWithoutPublishingAnyEntities(bool resource)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, new());
        var path = resource ? "/teams/g/notes/n" : "/teams/g";
        var body = resource
            ? """{"meta":{"deprecated":{"effective":"2030-01-02T00:00:00Z","removal":"2030-01-01T00:00:00Z"}}}"""
            : """{"deprecated":{"effective":"2030-01-02T00:00:00Z","removal":"2030-01-01T00:00:00Z"}}""";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, body), "invalid_attribute");
        using var snapshot = await store.ReadSnapshotAsync();
        await Assert.That(snapshot.Generation).IsEqualTo(0L);
        await Assert.That(snapshot.EnumerateRecords().Count()).IsEqualTo(0);
    }

    [Test]
    [Arguments(false, "effective")]
    [Arguments(false, "removal")]
    [Arguments(true, "effective")]
    [Arguments(true, "removal")]
    public async Task DeprecationUpdatesRejectInvalidRangesAndReplaceNestedObjects(bool resource, string changed)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, new());
        var createPath = resource ? "/teams/g/notes/n" : "/teams/g";
        var path = resource ? createPath + "/meta" : createPath;
        var initial = resource
            ? """{"meta":{"deprecated":{"effective":"2030-01-01T00:00:00Z","removal":"2030-01-03T00:00:00Z"}}}"""
            : """{"deprecated":{"effective":"2030-01-01T00:00:00Z","removal":"2030-01-03T00:00:00Z"}}""";
        await Send(engine, RegistryAction.Replace, createPath, initial);
        var original = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        using var before = await store.ReadSnapshotAsync();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var failure = await Assert.ThrowsAsync<RegistryException>(async () =>
            await Send(engine, RegistryAction.Patch, path,
                """{"deprecated":{"effective":"2030-01-04T00:00:00Z","removal":"2030-01-03T00:00:00Z"}}"""))
            ?? throw new InvalidOperationException("The invalid deprecation update was accepted.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
        var arguments = (IReadOnlyDictionary<string, string>)failure.Data["xregistry.args"]!;
        await Assert.That(arguments["name"]).IsEqualTo("deprecated.removal");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(eventCount);
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(original);

        var patch = changed == "effective"
            ? """{"deprecated":{"effective":"2030-01-04T00:00:00Z"}}"""
            : """{"deprecated":{"removal":"2029-12-31T00:00:00Z"}}""";
        await Send(engine, RegistryAction.Patch, path, patch);
        var deprecated = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty("deprecated");
        await Assert.That(deprecated.GetProperty(changed).GetString())
            .IsEqualTo(changed == "effective" ? "2030-01-04T00:00:00Z" : "2029-12-31T00:00:00Z");
        await Assert.That(deprecated.TryGetProperty(changed == "effective" ? "removal" : "effective", out _)).IsFalse();
    }

    [Test]
    [Arguments("/teams/g", false)]
    [Arguments("/teams/g/notes/n", true)]
    [Arguments("/teams/g", true)]
    [Arguments("/teams/g/notes/n/versions/1", true)]
    public async Task FutureRemovalPromisesPreventDirectCascadeAndLastVersionDeletion(string path, bool resource)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, new());
        await CreateProtected(engine, resource);
        using var before = await store.ReadSnapshotAsync();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Delete, path), "bad_request");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(eventCount);
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("notescount").GetInt32())
            .IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement.GetProperty("versionid").GetString())
            .IsEqualTo("1");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeletionAtThePromisedInstantSucceeds(bool resource)
    {
        var clock = new RemovalClock();
        var engine = Clocked(new InMemoryRegistryPersistence(), clock);
        await CreateProtected(engine, resource);
        clock.Utc = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await Send(engine, RegistryAction.Delete, resource ? "/teams/g/notes/n" : "/teams/g");
        await ExpectCode(() => Send(engine, RegistryAction.Read, resource ? "/teams/g/notes/n" : "/teams/g"), "not_found");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EffectiveMayBeAbsentPastOrFutureAndDoesNotPromiseRemoval(bool resource)
    {
        var engine = Clocked(new InMemoryRegistryPersistence(), new());
        var entityPath = resource ? "/teams/g/notes/n" : "/teams/g";
        var metadataPath = resource ? entityPath + "/meta" : entityPath;
        await Send(engine, RegistryAction.Replace, entityPath, "{}");
        var initial = (await Send(engine, RegistryAction.Read, metadataPath)).Metadata!.RootElement;
        await Assert.That(initial.TryGetProperty("deprecated", out _)).IsFalse();

        var marked = await Send(engine, RegistryAction.Patch, metadataPath, """{"deprecated":{}}""");
        var emptyDeprecation = marked.Metadata!.RootElement.GetProperty("deprecated");
        await Assert.That(emptyDeprecation.TryGetProperty("effective", out _)).IsFalse();

        var past = await Send(engine, RegistryAction.Patch, metadataPath,
            """{"deprecated":{"effective":"2000-01-01T00:00:00Z"}}""");
        await Assert.That(past.Metadata!.RootElement.GetProperty("deprecated").GetProperty("effective").GetString())
            .IsEqualTo("2000-01-01T00:00:00Z");
        var future = await Send(engine, RegistryAction.Patch, metadataPath,
            """{"deprecated":{"effective":"2050-01-01T00:00:00Z"}}""");
        await Assert.That(future.Metadata!.RootElement.GetProperty("deprecated").GetProperty("effective").GetString())
            .IsEqualTo("2050-01-01T00:00:00Z");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, metadataPath,
            """{"deprecated":{"effective":"2050-01-01T00:00:00"}}"""), "invalid_attribute");
        var retained = (await Send(engine, RegistryAction.Read, metadataPath)).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("deprecated").GetProperty("effective").GetString())
            .IsEqualTo("2050-01-01T00:00:00Z");

        await Send(engine, RegistryAction.Delete, entityPath);
        await ExpectCode(() => Send(engine, RegistryAction.Read, entityPath), "not_found");
    }

    [Test]
    [Arguments("2030-01-01T02:00:00+02:00", "2030-01-01T00:00:00Z")]
    [Arguments("2030-01-01T00:00:00.123456788Z", "2030-01-01T00:00:00.123456789Z")]
    public async Task DeprecationOrderingUsesNormalizedInstantsAndFullFractionPrecision(string effective, string removal)
    {
        var engine = Clocked(new InMemoryRegistryPersistence(), new());
        var result = await Send(engine, RegistryAction.Replace, "/teams/g",
            "{\"deprecated\":{\"effective\":\"" + effective + "\",\"removal\":\"" + removal + "\"}}");
        await Assert.That(result.Metadata!.RootElement.GetProperty("deprecated").GetProperty("removal").GetString()).IsEqualTo(removal);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g", """
            {"deprecated":{"effective":"2030-01-01T00:00:00.123456789Z","removal":"2030-01-01T00:00:00.123456788Z"}}
            """), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/teams/g",
            """{"deprecated":{"removal":"2030-01-01T00:00:00"}}"""), "invalid_attribute");
        var after = await Send(engine, RegistryAction.Read, "/teams/g");
        await Assert.That(after.Metadata!.RootElement.GetProperty("deprecated").GetProperty("removal").GetString())
            .IsEqualTo(removal);
    }

    [Test]
    public async Task RemovalPromiseRemainsMutableAndDeletingAnUnprotectedVersionDoesNotRemoveItsResource()
    {
        var engine = Clocked(new InMemoryRegistryPersistence(), new());
        await CreateProtected(engine, resource: true);
        await Send(engine, RegistryAction.Post, "/teams/g/notes/n", "{}");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n/versions/1");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g/notes/n")).Metadata!.RootElement.GetProperty("versionscount").GetInt32())
            .IsEqualTo(1);
        await Send(engine, RegistryAction.Patch, "/teams/g/notes/n/meta", """{"deprecated":{"removal":null}}""");
        await Send(engine, RegistryAction.Delete, "/teams/g/notes/n");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g/notes/n"), "not_found");
    }

    [Test]
    public async Task SubtickRemovalPromisesAreNotRoundedDownToTheCurrentTime()
    {
        var clock = new RemovalClock { Utc = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        var engine = Clocked(new InMemoryRegistryPersistence(), clock);
        await Send(engine, RegistryAction.Replace, "/teams/g",
            """{"deprecated":{"removal":"2030-01-01T00:00:00.000000001Z"}}""");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/teams/g"), "bad_request");
        clock.Utc = clock.Utc.AddTicks(1);
        await Send(engine, RegistryAction.Delete, "/teams/g");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/teams/g"), "not_found");
    }

    [Test]
    public async Task RemovalPromisesDoNotBypassIdentityGuardsOrBecomeReadonlyIgnore()
    {
        var engine = Clocked(new InMemoryRegistryPersistence(), new());
        await CreateProtected(engine, resource: true);
        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/teams/g/notes/n",
            """{"noteid":"different"}"""), "mismatched_id");
        await ExpectCode(() => Send(engine, RegistryAction.Delete, "/teams/g", null,
            new KeyValuePair<string, string?>("ignore", "readonly")), "bad_request");
        await Assert.That((await Send(engine, RegistryAction.Read, "/teams/g")).Metadata!.RootElement.GetProperty("notescount").GetInt32())
            .IsEqualTo(1);
    }

    private static Task<RegistryResult> CreateProtected(RegistryEngine engine, bool resource) => Send(engine,
        RegistryAction.Replace, "/teams/g", resource
            ? """{"notes":{"n":{"meta":{"deprecated":{"removal":"2030-01-01T00:00:00Z"}}}}}"""
            : """{"deprecated":{"removal":"2030-01-01T00:00:00Z"},"notes":{"n":{}}}""").AsTask();

    private static RegistryEngine Clocked(IRegistryPersistence store, RemovalClock clock) => new(new()
    {
        RegistryId = "deprecation",
        PublicRoot = new Uri("https://registry.example"),
        Model = RegistryModel.Compile(RegistryJson.Parse(Model)),
        TimeProvider = clock
    }, store, new PermitPolicy());

    internal sealed class RemovalClock : TimeProvider
    {
        internal DateTimeOffset Utc { get; set; } = new(2029, 12, 31, 23, 59, 59, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Utc;
    }
}
