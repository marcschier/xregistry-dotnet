// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;

namespace XRegistry.Server.Tests;

public class RegistryReadonlyValidationEpochTests
{
    [Test]
    [Arguments("format")]
    [Arguments("compatibility")]
    public async Task ReasonOnlyChangesAdvanceEpochOnceAndSurviveReopen(string aspect)
    {
        var store = new InMemoryRegistryPersistence();
        var validator = new AdvisoryValidator(aspect);
        var clock = new RegistryDeprecationLifecycleTests.RemovalClock();
        var options = new RegistryEngineOptions
        {
            RegistryId = "validation-reasons",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema",
                  "validateformat":true,"validatecompatibility":true}}}}}
                """)),
            ResourceValidator = validator,
            TimeProvider = clock
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        const string resource = "/teams/g/schemas/s";
        const string version = resource + "/versions/1$details";
        await Send(engine, RegistryAction.Replace, resource + "$details",
            """{"format":"test/v1","schema":"int","meta":{"compatibility":"backward"}}""");
        var before = (await Send(engine, RegistryAction.Read, version)).Metadata!.RootElement;
        var reason = aspect + "validatedreason";
        await Assert.That(before.GetProperty(reason).GetString()).IsEqualTo("first");
        validator.Reason = "second";
        clock.Utc += TimeSpan.FromSeconds(1);
        var update = await Send(engine, RegistryAction.Patch, resource + "/meta", """{"compatibility":"BACKWARD"}""");
        var reopened = new RegistryEngine(options, store, new PermitPolicy());
        var after = (await Send(reopened, RegistryAction.Read, version)).Metadata!.RootElement;
        await Assert.That(after.GetProperty(reason).GetString()).IsEqualTo("second");
        await Assert.That(after.GetProperty(aspect + "validated").GetBoolean()).IsFalse();
        await Assert.That(after.GetProperty("epoch").GetInt32()).IsEqualTo(before.GetProperty("epoch").GetInt32() + 1);
        await Assert.That(after.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        var batch = (await reopened.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == update.CorrelationId);
        var changed = batch.Events.RootElement.EnumerateArray().Single(item => item.GetProperty("type").ValueEquals("io.xregistry.version.updated"))
            .GetProperty("data").GetProperty("changed").EnumerateArray().Select(item => item.GetString()).ToArray();
        await Assert.That(changed.Contains(reason)).IsTrue();
        await Assert.That(changed.Contains(aspect + "validated")).IsFalse();

        validator.Valid = true;
        clock.Utc += TimeSpan.FromSeconds(1);
        await Send(reopened, RegistryAction.Patch, resource + "/meta", """{"compatibility":"backward"}""");
        var valid = (await Send(reopened, RegistryAction.Read, version)).Metadata!.RootElement;
        await Assert.That(valid.GetProperty(aspect + "validated").GetBoolean()).IsTrue();
        await Assert.That(valid.TryGetProperty(reason, out _)).IsFalse();
        await Assert.That(valid.GetProperty("epoch").GetInt32()).IsEqualTo(after.GetProperty("epoch").GetInt32() + 1);
        await Assert.That(valid.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
    }

    private sealed class AdvisoryValidator(string aspect) : IRegistryResourceValidator
    {
        internal string Reason { get; set; } = "first";
        internal bool Valid { get; set; }
        public IReadOnlyList<string> Formats => ["test/v1"];
        public IReadOnlyDictionary<string, IReadOnlyList<string>> Compatibilities { get; } =
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { ["test/v1"] = ["backward"] };

        public ValueTask<IReadOnlyDictionary<string, RegistryVersionValidation>> ValidateAsync(
            RegistryResourceValidationContext context, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = Valid ? RegistryValidationStatus.Valid : RegistryValidationStatus.Indeterminate;
            var result = new RegistryVersionValidation(
                aspect == "format" ? status : RegistryValidationStatus.Valid,
                aspect == "compatibility" ? status : RegistryValidationStatus.Valid,
                !Valid && aspect == "format" ? Reason : null, !Valid && aspect == "compatibility" ? Reason : null);
            return ValueTask.FromResult<IReadOnlyDictionary<string, RegistryVersionValidation>>(
                context.Versions.ToDictionary(v => v.VersionId, _ => result, StringComparer.Ordinal));
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ValidationChangeUpdatesVersionEpochAndBothProjectedEventsOnce(bool withAliases)
    {
        var store = new InMemoryRegistryPersistence();
        var clock = new RegistryDeprecationLifecycleTests.RemovalClock();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "validation-epoch",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema",
                  "validateformat":true,"validatecompatibility":true}}}}}
                """)),
            ResourceValidator = new BuiltInRegistryResourceValidator(),
            TimeProvider = clock
        }, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/teams/g/schemas/s$details",
            """{"format":"Avro/1.11.0","schema":"int"}""");
        var subjects = new List<string> { "/teams/g/schemas/s" };
        if (withAliases)
        {
            foreach (var alias in new[] { "/teams/a/schemas/a", "/teams/b/schemas/b" })
            {
                await Send(engine, RegistryAction.Replace, alias + "$details", """{"meta":{"xref":"/teams/g/schemas/s"}}""");
                subjects.Add(alias);
            }
        }
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s/versions/1$details")).Metadata!.RootElement;
        await Assert.That(before.GetProperty("formatvalidated").GetBoolean()).IsTrue();
        await Assert.That(before.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        var metaBefore = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s/meta")).Metadata!.RootElement;
        clock.Utc += TimeSpan.FromSeconds(1);
        var result = await Send(engine, RegistryAction.Patch, "/teams/g/schemas/s/meta", """{"compatibility":"backward"}""");
        var after = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s/versions/1$details")).Metadata!.RootElement;
        await Assert.That(after.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        var initialEpoch = before.GetProperty("epoch").GetInt32();
        await Assert.That(after.GetProperty("epoch").GetInt32()).IsEqualTo(initialEpoch + 1);
        await Assert.That(after.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That(result.Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(metaBefore.GetProperty("epoch").GetInt32() + 1);
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single(item => item.CorrelationId == result.CorrelationId);
        var events = batch.Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events.Length).IsEqualTo(subjects.Count * 2);
        foreach (var subject in subjects)
        {
            foreach (var kind in new[] { "version", "resource" })
            {
                var expected = kind == "version" ? subject + "/versions/1" : subject;
                var update = events.Single(item => item.GetProperty("subject").ValueEquals(expected));
                await Assert.That(update.GetProperty("type").GetString()).IsEqualTo($"io.xregistry.{kind}.updated");
                await Assert.That(update.GetProperty("data").GetProperty("changed").EnumerateArray()
                    .Any(name => name.ValueEquals("compatibilityvalidated"))).IsTrue();
            }
        }
        using var persisted = await store.ReadSnapshotAsync();
        var stored = persisted.Find("/teams/g/schemas/s/versions/1")!.Metadata.RootElement.GetProperty("attributes");
        await Assert.That(stored.GetProperty("compatibilityvalidated").GetBoolean()).IsTrue();
        await Assert.That(stored.GetProperty("epoch").GetInt32()).IsEqualTo(initialEpoch + 1);
        clock.Utc += TimeSpan.FromSeconds(1);
        await Send(engine, RegistryAction.Patch, "/teams/g/schemas/s/meta", """{"compatibility":"BACKWARD"}""");
        var same = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s/versions/1$details")).Metadata!.RootElement;
        await Assert.That(same.GetProperty("epoch").GetInt32()).IsEqualTo(initialEpoch + 1);
        await Assert.That(same.GetProperty("modifiedat").GetString()).IsEqualTo(after.GetProperty("modifiedat").GetString());
        clock.Utc += TimeSpan.FromSeconds(1);
        await Send(engine, RegistryAction.Patch, "/teams/g/schemas/s/meta", """{"compatibility":null}""");
        var cleared = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s/versions/1$details")).Metadata!.RootElement;
        await Assert.That(cleared.TryGetProperty("compatibilityvalidated", out _)).IsFalse();
        await Assert.That(cleared.TryGetProperty("compatibilityvalidatedreason", out _)).IsFalse();
        await Assert.That(cleared.GetProperty("epoch").GetInt32()).IsEqualTo(initialEpoch + 2);
        clock.Utc += TimeSpan.FromSeconds(1);
        await Send(engine, RegistryAction.Patch, "/teams/g/schemas/s/versions/1$details", """{"description":"user update"}""");
        var changed = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s/versions/1$details")).Metadata!.RootElement;
        await Assert.That(changed.GetProperty("epoch").GetInt32()).IsEqualTo(initialEpoch + 3);
        await Assert.That(changed.GetProperty("modifiedat").GetString()).IsNotEqualTo(before.GetProperty("modifiedat").GetString());
    }

    [Test]
    public async Task ValidationUpdatesReconcileModifiedTimeOrderingWithTheVersionIdTieBreaker()
    {
        var clock = new RegistryDeprecationLifecycleTests.RemovalClock();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "validation-order",
            PublicRoot = new Uri("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema","versionmode":"modifiedat","singleversionroot":true,
                  "validateformat":true,"validatecompatibility":true}}}}}
                """)),
            ResourceValidator = new BuiltInRegistryResourceValidator(),
            TimeProvider = clock
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/teams/g/schemas/s/versions/z-old$details",
            """{"format":"Avro/1.11.0","schema":"int"}""");
        clock.Utc += TimeSpan.FromSeconds(1);
        await Send(engine, RegistryAction.Replace, "/teams/g/schemas/s/versions/a-new$details",
            """{"format":"Avro/1.11.0","schema":"int"}""");
        var before = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(before.GetProperty("versionid").GetString()).IsEqualTo("a-new");
        clock.Utc += TimeSpan.FromSeconds(1);
        await Send(engine, RegistryAction.Patch, "/teams/g/schemas/s/meta", """{"compatibility":"backward"}""");
        var after = (await Send(engine, RegistryAction.Read, "/teams/g/schemas/s$details")).Metadata!.RootElement;
        await Assert.That(after.GetProperty("versionid").GetString()).IsEqualTo("z-old");
        await Assert.That(after.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
    }
}
