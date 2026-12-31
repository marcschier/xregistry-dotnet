// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class RegistryModelMutationSemanticsTests
{
    private const string ModelSource = """
        {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,
          "attributes":{"color":{"type":"string","enum":["red","blue"]}}}}}}}
        """;

    [Test]
    [Arguments("""{"attributes":{"name":{"immutable":true}}}""")]
    [Arguments("""{"attributes":{"name":{"readonly":true,"immutable":true}}}""")]
    [Arguments("""{"attributes":{"createdat":{"immutable":true}}}""")]
    [Arguments("""{"attributes":{"epoch":{"immutable":true}}}""")]
    [Arguments("""{"attributes":{"custom":{"type":"string","readonly":true,"immutable":true}}}""")]
    [Arguments("""{"constraints":{"rs.color":{"enum":["blue","red"]}}}""")]
    public async Task InvalidOverlaysCannotReplaceEitherModelView(string overlay)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(ModelSource, store);
        await Send(engine, RegistryAction.Replace, "/gs/g", """{"name":"original"}""");
        var source = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var effective = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var proposed = JsonNode.Parse(ModelSource)!;
        foreach (var field in JsonNode.Parse(overlay)!.AsObject())
        {
            proposed["groups"]!["gs"]![field.Key] = field.Value!.DeepClone();
        }
        using var before = await store.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", proposed.ToJsonString()), "model_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var reopened = Create(ModelSource, store);
        await Assert.That((await reopened.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That((await Send(reopened, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo(source);
        await Assert.That((await Send(reopened, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText()).IsEqualTo(effective);
        await Assert.That((await Send(reopened, RegistryAction.Read, "/gs/g")).Metadata!.RootElement.GetProperty("name").GetString())
            .IsEqualTo("original");
    }

    [Test]
    public async Task DisabledExtensionDefaultsCannotEnterThroughStartupOrModelReplacement()
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "test",
            PublicRoot = new("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse(ModelSource)),
            IsExtensionDisabled = static (_, pointer) => pointer == "/feature"
        };
        var startup = await Assert.That(() => new RegistryEngine(options with
        {
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"attributes":{"feature":{"type":"string","required":true,"default":"enabled"}}}
                """))
        }, store, new PermitPolicy())).Throws<RegistryException>();
        await Assert.That(startup!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(startup.Diagnostic.Path).IsEqualTo("/feature");

        var engine = new RegistryEngine(options, store, new PermitPolicy());
        await Send(engine, RegistryAction.Replace, "/gs/g", "{}");
        var proposed = JsonNode.Parse(ModelSource)!;
        proposed["groups"]!["gs"]!["attributes"] = JsonNode.Parse("""
            {"feature":{"type":"string","required":true,"default":"enabled"}}
            """);
        using var before = await store.ReadSnapshotAsync();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", proposed.ToJsonString()), "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var group = (await Send(engine, RegistryAction.Read, "/gs/g")).Metadata!.RootElement;
        await Assert.That(group.TryGetProperty("feature", out _)).IsFalse();
    }

    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("meta")]
    [Arguments("historical")]
    public async Task ReplacementRejectsIncompatibleStoredPlanesBeforePublishingEitherModel(string plane)
    {
        const string initial = """
            {"attributes":{"site":{"type":"string"}},"groups":{"gs":{"singular":"g",
              "attributes":{"site":{"type":"string"}},"resources":{"rs":{"singular":"r","hasdocument":false,
              "metaattributes":{"site":{"type":"string"}},"attributes":{"site":{"type":"string"}}}}}}}
            """;
        var store = new InMemoryRegistryPersistence();
        var engine = Create(initial, store);
        await Send(engine, RegistryAction.Replace, "/", """
            {"site":"original","gs":{"g":{"site":"original","rs":{"r":{"meta":{"site":"original","defaultversionid":"new","defaultversionsticky":true},
             "versions":{"old":{"site":"original"},"new":{"site":"permitted"}}}}}}}
            """);
        var source = JsonNode.Parse(initial)!;
        var group = source["groups"]!["gs"]!;
        var resource = group["resources"]!["rs"]!;
        var attributes = plane switch
        {
            "registry" => source["attributes"],
            "group" => group["attributes"],
            "meta" => resource["metaattributes"],
            _ => resource["attributes"]
        };
        attributes!["site"]!["enum"] = new JsonArray("permitted");
        var paths = new[] { "/modelsource", "/model", "/", "/gs/g", "/gs/g/rs/r/meta", "/gs/g/rs/r/versions" };
        var original = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            original[path] = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        }
        await Assert.That(RegistryJson.Parse(original["/gs/g/rs/r/meta"]).RootElement.GetProperty("defaultversionid").GetString())
            .IsEqualTo("new");
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", source.ToJsonString()), "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var reopened = Create(initial, store);
        await Assert.That((await reopened.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        foreach (var path in paths)
        {
            var retained = (await Send(reopened, RegistryAction.Read, path)).Metadata!.RootElement;
            await Assert.That(retained.GetRawText()).IsEqualTo(original[path]);
        }
    }

    [Test]
    [Arguments("modelsource", false)]
    [Arguments("modelsource", true)]
    [Arguments("capabilities", false)]
    [Arguments("capabilities", true)]
    public async Task ConfigurationUpdatesAdvanceRegistryEpochAndModificationTimeOncePerInteraction(
        string configuration, bool nested)
    {
        var clock = new ConfigurationClock();
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, clock);
        var initial = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        var createdAt = initial.GetProperty("createdat").GetDateTimeOffset();
        await Assert.That(initial.GetProperty("epoch").GetUInt64()).IsEqualTo(0UL);
        await Assert.That(createdAt).IsEqualTo(clock.Utc);
        await Assert.That(initial.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);

        for (var index = 1; index <= 2; index++)
        {
            clock.Utc = clock.Utc.AddMinutes(1);
            JsonObject update;
            if (configuration == "modelsource")
            {
                update = JsonNode.Parse(ModelSource)!.AsObject();
                update["description"] = "model-" + index;
            }
            else
            {
                update = new JsonObject { ["pagination"] = index == 1 };
            }

            var body = nested ? new JsonObject { [configuration] = update } : update;
            var action = nested || configuration == "capabilities" ? RegistryAction.Patch : RegistryAction.Replace;
            var path = nested ? "/" : "/" + configuration;
            var result = await Send(engine, action, path, body.ToJsonString());

            var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
            await Assert.That(root.GetProperty("epoch").GetUInt64()).IsEqualTo((ulong)index);
            await Assert.That(root.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(createdAt);
            await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
            var stored = (await Send(engine, RegistryAction.Read, "/" + configuration)).Metadata!.RootElement;
            if (configuration == "modelsource")
            {
                await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo("model-" + index);
                var model = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement;
                await Assert.That(model.GetProperty("description").GetString()).IsEqualTo("model-" + index);
            }
            else
            {
                await Assert.That(stored.GetProperty("pagination").GetBoolean()).IsEqualTo(index == 1);
            }

            var batches = await engine.ReadEventBatchesAsync(Writer());
            await Assert.That(batches.Count).IsEqualTo(index);
            var batch = batches.Single(item => item.CorrelationId == result.CorrelationId);
            var events = batch.Events.RootElement.EnumerateArray().ToArray();
            var eventTypes = events.Select(static item => item.GetProperty("type").GetString()!).ToArray();
            var expectedTypes = configuration == "modelsource"
                ? new[] { "io.xregistry.registry.updated", "io.xregistry.model.updated", "io.xregistry.modelsource.updated" }
                : new[] { "io.xregistry.registry.updated", "io.xregistry.capabilities.updated" };
            await Assert.That(eventTypes).IsEquivalentTo(expectedTypes, StringComparer.Ordinal);
            var registryEvent = events.Single(static item => item.GetProperty("subject").GetString() == "/");
            await Assert.That(registryEvent.GetProperty("type").GetString()).IsEqualTo("io.xregistry.registry.updated");
            await Assert.That(registryEvent.GetProperty("data").GetProperty("epoch").GetUInt64()).IsEqualTo((ulong)index);
            var changed = registryEvent.GetProperty("data").GetProperty("changed").EnumerateArray()
                .Select(static item => item.GetString()!).ToArray();
            var expectedChanges = configuration == "modelsource"
                ? new[] { "epoch", "modifiedat", "model", "modelsource" }
                : new[] { "epoch", "modifiedat", "capabilities" };
            await Assert.That(changed).IsEquivalentTo(expectedChanges, StringComparer.Ordinal);
            await Assert.That(events.All(item =>
                item.GetProperty("xregtxid").GetString() == result.CorrelationId)).IsTrue();
        }

        var restarted = Clocked(store, clock);
        var retained = (await Send(restarted, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("epoch").GetUInt64()).IsEqualTo(2UL);
        await Assert.That(retained.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(createdAt);
        await Assert.That(retained.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        var retainedConfiguration = (await Send(restarted, RegistryAction.Read, "/" + configuration)).Metadata!.RootElement;
        if (configuration == "modelsource")
        {
            await Assert.That(retainedConfiguration.GetProperty("description").GetString()).IsEqualTo("model-2");
            await Assert.That((await Send(restarted, RegistryAction.Read, "/model")).Metadata!.RootElement
                .GetProperty("description").GetString()).IsEqualTo("model-2");
        }
        else
        {
            await Assert.That(retainedConfiguration.GetProperty("pagination").GetBoolean()).IsFalse();
        }
    }

    [Test]
    [Arguments("modelsource")]
    [Arguments("capabilities")]
    public async Task RejectedNestedConfigurationUpdatePreservesRootConfigurationAndOutbox(string configuration)
    {
        var clock = new ConfigurationClock();
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, clock);
        var initialRoot = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        var initialConfiguration = (await Send(engine, RegistryAction.Read, "/" + configuration)).Metadata!.RootElement.GetRawText();
        using var before = await store.ReadSnapshotAsync();
        var initialEventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;
        var update = configuration == "modelsource"
            ? JsonNode.Parse(ModelSource)!.AsObject()
            : new JsonObject { ["pagination"] = true };
        if (configuration == "modelsource")
        {
            update["description"] = "accepted-after-rejection";
        }

        clock.Utc = clock.Utc.AddMinutes(1);
        var rejected = new JsonObject
        {
            [configuration] = update.DeepClone(),
            ["gs"] = new JsonObject { ["bad"] = new JsonObject { ["unknown"] = true } }
        };
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", rejected.ToJsonString()), "unknown_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(initialRoot);
        await Assert.That((await Send(engine, RegistryAction.Read, "/" + configuration)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(initialConfiguration);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(initialEventCount);

        var accepted = await Send(engine, RegistryAction.Patch, "/",
            new JsonObject { [configuration] = update }.ToJsonString());
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That(root.GetProperty("gscount").GetInt32()).IsEqualTo(0);
        var stored = (await Send(engine, RegistryAction.Read, "/" + configuration)).Metadata!.RootElement;
        if (configuration == "modelsource")
        {
            await Assert.That(stored.GetProperty("description").GetString()).IsEqualTo("accepted-after-rejection");
        }
        else
        {
            await Assert.That(stored.GetProperty("pagination").GetBoolean()).IsTrue();
        }
        var batches = await engine.ReadEventBatchesAsync(Writer());
        await Assert.That(batches.Count).IsEqualTo(initialEventCount + 1);
        await Assert.That(batches.Single().CorrelationId).IsEqualTo(accepted.CorrelationId);
    }

    [Test]
    public async Task CombinedConfigurationAndGroupUpdateTouchesRegistryOnce()
    {
        var clock = new ConfigurationClock();
        var engine = Clocked(new InMemoryRegistryPersistence(), clock);
        var model = JsonNode.Parse(ModelSource)!.AsObject();
        model["description"] = "combined";
        clock.Utc = clock.Utc.AddMinutes(1);
        var result = await Send(engine, RegistryAction.Patch, "/", new JsonObject
        {
            ["modelsource"] = model,
            ["capabilities"] = new JsonObject { ["pagination"] = true },
            ["gs"] = new JsonObject { ["g"] = new JsonObject() }
        }.ToJsonString());

        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That(root.GetProperty("gscount").GetInt32()).IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement
            .GetProperty("description").GetString()).IsEqualTo("combined");
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement
            .GetProperty("pagination").GetBoolean()).IsTrue();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Single().Events.RootElement.EnumerateArray().ToArray();
        var registryEvents = events.Where(static item => item.GetProperty("type").GetString() == "io.xregistry.registry.updated").ToArray();
        await Assert.That(registryEvents.Length).IsEqualTo(1);
        await Assert.That(registryEvents[0].GetProperty("data").GetProperty("epoch").GetUInt64()).IsEqualTo(1UL);
        var changed = registryEvents[0].GetProperty("data").GetProperty("changed").EnumerateArray()
            .Select(static item => item.GetString()!).ToArray();
        await Assert.That(changed).Contains("capabilities", StringComparer.Ordinal);
        await Assert.That(changed).Contains("model", StringComparer.Ordinal);
        await Assert.That(changed).Contains("gs", StringComparer.Ordinal);
        await Assert.That(events.All(item => item.GetProperty("xregtxid").GetString() == result.CorrelationId)).IsTrue();
    }

    [Test]
    [Arguments(RegistryAction.Patch)]
    [Arguments(RegistryAction.Replace)]
    public async Task OmittingRootConfigurationPreservesCapabilitiesAndBothModelViews(RegistryAction action)
    {
        var clock = new ConfigurationClock();
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, clock);
        var model = JsonNode.Parse(ModelSource)!.AsObject();
        model["description"] = "retained model";
        await Send(engine, RegistryAction.Replace, "/modelsource", model.ToJsonString());
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");

        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        var modelSource = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var effectiveModel = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var rootBefore = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        var epoch = rootBefore.GetProperty("epoch").GetUInt64();
        var createdAt = rootBefore.GetProperty("createdat").GetDateTimeOffset();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;

        clock.Utc = clock.Utc.AddMinutes(1);
        var result = await Send(engine, action, "/", """{"name":"updated"}""");
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(root.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch + 1);
        await Assert.That(root.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(createdAt);
        await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(capabilities);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(modelSource);
        await Assert.That((await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(effectiveModel);
        var batches = await engine.ReadEventBatchesAsync(Writer());
        await Assert.That(batches.Count).IsEqualTo(eventCount + 1);
        var events = batches.Single(batch => batch.CorrelationId == result.CorrelationId).Events.RootElement
            .EnumerateArray().Select(static item => item.GetProperty("type").GetString()!).ToArray();
        await Assert.That(events.Length).IsEqualTo(1);
        await Assert.That(events[0]).IsEqualTo("io.xregistry.registry.updated");

        var restarted = Clocked(store, clock);
        var retainedRoot = (await Send(restarted, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(retainedRoot.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch + 1);
        await Assert.That(retainedRoot.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(capabilities);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(modelSource);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(effectiveModel);
    }

    [Test]
    [Arguments(RegistryAction.Patch)]
    [Arguments(RegistryAction.Replace)]
    public async Task NullRootCapabilitiesRestoreServerDefaultsWithoutChangingModel(RegistryAction action)
    {
        var clock = new ConfigurationClock();
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, clock);
        var defaults = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        await Send(engine, RegistryAction.Patch, "/capabilities", """{"pagination":true}""");
        var configured = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement;
        await Assert.That(configured.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(configured.GetRawText()).IsNotEqualTo(defaults);
        var modelSource = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var effectiveModel = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var rootBefore = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        var epoch = rootBefore.GetProperty("epoch").GetUInt64();
        var createdAt = rootBefore.GetProperty("createdat").GetDateTimeOffset();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;

        clock.Utc = clock.Utc.AddMinutes(1);
        var result = await Send(engine, action, "/", """{"capabilities":null,"name":"reset"}""");
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("reset");
        await Assert.That(root.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch + 1);
        await Assert.That(root.GetProperty("createdat").GetDateTimeOffset()).IsEqualTo(createdAt);
        await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(defaults);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(modelSource);
        await Assert.That((await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(effectiveModel);
        var batches = await engine.ReadEventBatchesAsync(Writer());
        await Assert.That(batches.Count).IsEqualTo(eventCount + 1);
        var events = batches.Single(batch => batch.CorrelationId == result.CorrelationId).Events.RootElement
            .EnumerateArray().Select(static item => item.GetProperty("type").GetString()!).ToArray();
        var expectedEvents = new[] { "io.xregistry.registry.updated", "io.xregistry.capabilities.updated" };
        await Assert.That(events).IsEquivalentTo(expectedEvents, StringComparer.Ordinal);

        var restarted = Clocked(store, clock);
        var retainedRoot = (await Send(restarted, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(retainedRoot.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch + 1);
        await Assert.That(retainedRoot.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(defaults);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(modelSource);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(effectiveModel);
    }

    [Test]
    [Arguments(RegistryAction.Patch, "null")]
    [Arguments(RegistryAction.Patch, "{}")]
    [Arguments(RegistryAction.Replace, "null")]
    [Arguments(RegistryAction.Replace, "{}")]
    public async Task EmptyRootModelSourceRestoresDefaultModelBeforeOtherRootAttributes(
        RegistryAction action, string reset)
    {
        var clock = new ConfigurationClock();
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, clock);
        var custom = JsonNode.Parse(ModelSource)!.AsObject();
        custom["attributes"] = JsonNode.Parse("""
            {"rootext":{"type":"string"},"name":{"type":"string","enum":["before"]}}
            """);
        await Send(engine, RegistryAction.Replace, "/modelsource", custom.ToJsonString());
        var defaultModel = (await Send(Create("{}"), RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        var rootBefore = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        var epoch = rootBefore.GetProperty("epoch").GetUInt64();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;

        clock.Utc = clock.Utc.AddMinutes(1);
        var result = await Send(engine, action, "/", """{"modelsource":""" + reset + ""","name":"after"}""");
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("name").GetString()).IsEqualTo("after");
        await Assert.That(root.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch + 1);
        await Assert.That(root.GetProperty("modifiedat").GetDateTimeOffset()).IsEqualTo(clock.Utc);
        await Assert.That(root.TryGetProperty("gscount", out _)).IsFalse();
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo("{}");
        await Assert.That((await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(defaultModel);
        await Assert.That((await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(capabilities);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/gs"), "unknown_group_type");
        var batches = await engine.ReadEventBatchesAsync(Writer());
        await Assert.That(batches.Count).IsEqualTo(eventCount + 1);
        var events = batches.Single(batch => batch.CorrelationId == result.CorrelationId).Events.RootElement
            .EnumerateArray().Select(static item => item.GetProperty("type").GetString()!).ToArray();
        var expectedEvents = new[]
        {
            "io.xregistry.registry.updated", "io.xregistry.model.updated", "io.xregistry.modelsource.updated"
        };
        await Assert.That(events).IsEquivalentTo(expectedEvents, StringComparer.Ordinal);

        var restarted = Clocked(store, clock);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo("{}");
        await Assert.That((await Send(restarted, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(defaultModel);
        var retainedRoot = (await Send(restarted, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(retainedRoot.GetProperty("name").GetString()).IsEqualTo("after");
        await Assert.That(retainedRoot.GetProperty("epoch").GetUInt64()).IsEqualTo(epoch + 1);
    }

    [Test]
    [Arguments(RegistryAction.Patch, "null", "group")]
    [Arguments(RegistryAction.Patch, "{}", "group")]
    [Arguments(RegistryAction.Replace, "null", "group")]
    [Arguments(RegistryAction.Replace, "{}", "group")]
    [Arguments(RegistryAction.Patch, "null", "resource")]
    [Arguments(RegistryAction.Patch, "{}", "resource")]
    [Arguments(RegistryAction.Replace, "null", "resource")]
    [Arguments(RegistryAction.Replace, "{}", "resource")]
    [Arguments(RegistryAction.Patch, "null", "extension")]
    [Arguments(RegistryAction.Patch, "{}", "extension")]
    [Arguments(RegistryAction.Replace, "null", "extension")]
    [Arguments(RegistryAction.Replace, "{}", "extension")]
    public async Task IncompatibleRootModelResetPreservesEntitiesConfigurationAndEvents(
        RegistryAction action, string reset, string obstruction)
    {
        var clock = new ConfigurationClock();
        var store = new InMemoryRegistryPersistence();
        var engine = Clocked(store, clock);
        var custom = JsonNode.Parse(ModelSource)!.AsObject();
        custom["attributes"] = JsonNode.Parse("""{"rootext":{"type":"string"}}""");
        await Send(engine, RegistryAction.Replace, "/modelsource", custom.ToJsonString());
        var entityPath = obstruction switch
        {
            "group" => "/gs/g",
            "resource" => "/gs/g/rs/r",
            _ => "/"
        };
        await Send(engine, obstruction == "extension" ? RegistryAction.Patch : RegistryAction.Replace,
            entityPath, obstruction == "extension" ? """{"rootext":"retained"}""" : "{}");
        var entity = (await Send(engine, RegistryAction.Read, entityPath)).Metadata!.RootElement.GetRawText();
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        var modelSource = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var effectiveModel = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText();
        var capabilities = (await Send(engine, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText();
        var eventCount = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var before = await store.ReadSnapshotAsync();

        clock.Utc = clock.Utc.AddMinutes(1);
        var body = """{"modelsource":""" + reset + "}";
        await ExpectCode(() => Send(engine, action, "/", body), "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(eventCount);
        var restarted = Clocked(store, clock);
        await Assert.That((await Send(restarted, RegistryAction.Read, entityPath)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(entity);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(root);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(modelSource);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/model")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(effectiveModel);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/capabilities")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(capabilities);

        if (obstruction == "extension")
        {
            await Send(restarted, RegistryAction.Patch, "/", """{"rootext":null}""");
        }
        else
        {
            await Send(restarted, RegistryAction.Delete, "/gs/g");
        }
        await Send(restarted, action, "/", body);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo("{}");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExistingTypeSingularNamesCannotChangeEvenWithoutInstances(bool resource)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(ModelSource, persistence);
        await Send(engine, RegistryAction.Replace, "/modelsource", ModelSource);
        using var before = await persistence.ReadSnapshotAsync();
        var changed = JsonNode.Parse(ModelSource)!;
        var type = resource ? changed["groups"]!["gs"]!["resources"]!["rs"]! : changed["groups"]!["gs"]!;
        type["singular"] = "other";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", changed.ToJsonString()), "model_error");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = (await Send(engine, RegistryAction.Read, "/model")).Metadata!.RootElement.GetProperty("groups").GetProperty("gs");
        await Assert.That((resource ? retained.GetProperty("resources").GetProperty("rs") : retained)
            .GetProperty("singular").GetString()).IsEqualTo(resource ? "r" : "g");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClientCompatibilityPolicyProtectsUnusedCollectionsAcrossRestart(bool embedded)
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "test",
            PublicRoot = new("https://registry.example"),
            Model = RegistryModel.Compile(RegistryJson.Parse("{}")),
            AllowAnonymousReads = true,
            ApproveModelUpdate = static (current, proposed, _) => current.Groups.All(group =>
                proposed.Groups.TryGetValue(group.Key, out var next) &&
                group.Value.Resources.Keys.All(next.Resources.ContainsKey))
        };
        var initial = new RegistryEngine(options, store, new PermitPolicy());
        await Send(initial, RegistryAction.Replace, "/modelsource", ModelSource);
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        var source = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var before = await store.ReadSnapshotAsync();
        const string removal = """{"groups":{"gs":{"singular":"g"}}}""";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, embedded ? "/" : "/modelsource",
            embedded ? """{"name":"rejected","modelsource":""" + removal + "}" : removal), "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(source);

        await Send(engine, RegistryAction.Replace, "/gs/g/rs/r", """{"color":"red"}""");
        var narrowed = ModelSource.Replace("""["red","blue"]""", """["blue"]""", StringComparison.Ordinal);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", narrowed), "model_compliance_error");
        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/r")).Metadata!.RootElement
            .GetProperty("color").GetString()).IsEqualTo("red");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ChangingAPluralModelKeyCannotRenameExistingEntities(bool resource)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(ModelSource, persistence);
        const string existing = "/gs/g/rs/r";
        var proposed = resource
            ? ModelSource.Replace("\"rs\":", "\"newrs\":", StringComparison.Ordinal)
            : ModelSource.Replace("\"gs\":", "\"newgs\":", StringComparison.Ordinal);
        var newPath = resource ? "/gs/g/newrs/r" : "/newgs/g/rs/r";
        await Send(engine, RegistryAction.Replace, existing, """{"color":"red"}""");
        var original = (await Send(engine, RegistryAction.Read, existing)).Metadata!.RootElement.GetRawText();
        using var before = await persistence.ReadSnapshotAsync();

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", proposed), "model_compliance_error");
        using var rejected = await persistence.ReadSnapshotAsync();
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        await Assert.That((await Send(engine, RegistryAction.Read, existing)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(original);

        await Send(engine, RegistryAction.Delete, resource ? existing : "/gs/g");
        await Send(engine, RegistryAction.Replace, "/modelsource", proposed);
        await ExpectCode(() => Send(engine, RegistryAction.Read, newPath), "not_found");
        var replacement = (await Send(engine, RegistryAction.Replace, newPath, """{"color":"blue"}""")).Metadata!.RootElement;
        await Assert.That(replacement.GetProperty("xid").GetString()).IsEqualTo(newPath);
        await Assert.That(replacement.GetProperty("color").GetString()).IsEqualTo("blue");
    }

    [Test]
    public async Task ChangingDefaultPreservesExistingValuesAndAppliesOnNewEntitiesAndNullReset()
    {
        var initial = JsonNode.Parse(ModelSource)!;
        var attributes = initial["groups"]!["gs"]!["resources"]!["rs"]!["attributes"]!;
        attributes["color"]!["required"] = true;
        attributes["color"]!["default"] = "red";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(initial.ToJsonString(), store);

        await Send(engine, RegistryAction.Replace, "/gs/g/rs/first", "{}");
        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/first")).Metadata!
            .RootElement.GetProperty("color").GetString()).IsEqualTo("red");

        attributes["color"]!["default"] = "blue";
        await Send(engine, RegistryAction.Replace, "/modelsource", initial.ToJsonString());

        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/first")).Metadata!
            .RootElement.GetProperty("color").GetString()).IsEqualTo("red");
        await Send(engine, RegistryAction.Replace, "/gs/g/rs/second", "{}");
        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/second")).Metadata!
            .RootElement.GetProperty("color").GetString()).IsEqualTo("blue");

        await Send(engine, RegistryAction.Patch, "/gs/g/rs/first", """{"color":null}""");
        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/first")).Metadata!
            .RootElement.GetProperty("color").GetString()).IsEqualTo("blue");

        var restarted = Create(persistence: store);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/gs/g/rs/first")).Metadata!
            .RootElement.GetProperty("color").GetString()).IsEqualTo("blue");
    }

    [Test]
    [Arguments("enum")]
    [Arguments("required")]
    [Arguments("matchversions")]
    [Arguments("isdefault")]
    public async Task ExistingVersionFailuresDuringModelReplacementUseModelComplianceError(string kind)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(ModelSource, persistence);
        await Send(engine, RegistryAction.Replace, "/gs/g/rs/r", """{"color":"red"}""");
        if (kind is "matchversions" or "isdefault")
        {
            await Send(engine, RegistryAction.Post, "/gs/g/rs/r", """{"color":"blue"}""");
        }
        using var before = await persistence.ReadSnapshotAsync();
        var changed = JsonNode.Parse(ModelSource)!;
        var attributes = changed["groups"]!["gs"]!["resources"]!["rs"]!["attributes"]!;
        if (kind == "enum") { attributes["color"]!["enum"] = new JsonArray("blue"); }
        else if (kind == "required") { attributes["requiredfield"] = new JsonObject { ["type"] = "string", ["required"] = true }; }
        else if (kind == "matchversions") { attributes["color"]!["matchversions"] = true; }
        else { attributes["isdefault"] = new JsonObject { ["matchversions"] = true }; }
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", changed.ToJsonString()), "model_compliance_error");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/r")).Metadata!.RootElement
            .GetProperty("color").GetString()).IsEqualTo(kind is "matchversions" or "isdefault" ? "blue" : "red");
        var retained = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("groups").GetProperty("gs").GetProperty("resources").GetProperty("rs")
            .GetProperty("attributes").GetProperty("color").GetProperty("enum").GetArrayLength()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task IncompatibleResourceMetaRejectsModelReplacementWithoutChangingStoredState(bool required)
    {
        var source = JsonNode.Parse(ModelSource)!;
        var resource = source["groups"]!["gs"]!["resources"]!["rs"]!;
        resource["metaattributes"] = JsonNode.Parse("""{"status":{"type":"string","enum":["open","closed"]}}""");
        var initial = source.ToJsonString();
        var store = new InMemoryRegistryPersistence();
        var engine = Create(initial, store);
        const string path = "/gs/g/rs/r";
        await Send(engine, RegistryAction.Replace, path, """{"color":"red","meta":{"status":"open"}}""");
        var meta = (await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var before = await store.ReadSnapshotAsync();

        if (required)
        {
            resource["metaattributes"]!["owner"] = JsonNode.Parse("""{"type":"string","required":true}""");
        }
        else
        {
            resource["metaattributes"]!["status"]!["enum"] = new JsonArray("closed");
        }
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", source.ToJsonString()),
            "model_compliance_error");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText()).IsEqualTo(initial);
        await Assert.That((await Send(engine, RegistryAction.Read, path + "/meta")).Metadata!.RootElement.GetRawText()).IsEqualTo(meta);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path + "/meta", """{"status":"not-a-status"}"""),
            "invalid_attribute");
    }

    [Test]
    public async Task MatchVersionsUsesTheActualDefaultMembershipRatherThanStagedPlaceholderValues()
    {
        const string model = """
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,
              "attributes":{"isdefault":{"matchversions":true}}}}}}}
            """;
        var persistence = new InMemoryRegistryPersistence();
        var engine = Create(model, persistence);
        await Send(engine, RegistryAction.Replace, "/gs/g/rs/r/versions/v1", "{}");
        using var before = await persistence.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/gs/g/rs/r/versions/v2", "{}"), "mismatched_version_attribute");
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var retained = (await Send(engine, RegistryAction.Read, "/gs/g/rs/r")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("versionid").GetString()).IsEqualTo("v1");
        await Assert.That(retained.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await Assert.That((await Send(engine, RegistryAction.Read, "/gs/g/rs/r/versions/v1")).Metadata!.RootElement
            .GetProperty("isdefault").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task DefaultMembershipMatchingUsesOnlyTheVersionsRetainedAtCommit()
    {
        const string model = """
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false,"maxversions":1,
              "attributes":{"isdefault":{"matchversions":true}}}}}}}
            """;
        var engine = Create(model);
        await Send(engine, RegistryAction.Replace, "/gs/g/rs/r/versions/v1", "{}");
        await Send(engine, RegistryAction.Replace, "/gs/g/rs/r/versions/v2", "{}");
        var retained = (await Send(engine, RegistryAction.Read, "/gs/g/rs/r")).Metadata!.RootElement;
        await Assert.That(retained.GetProperty("versionid").GetString()).IsEqualTo("v2");
        await Assert.That(retained.GetProperty("versionscount").GetInt32()).IsEqualTo(1);
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/gs/g/rs/r/versions/v1"), "not_found");
    }

    private static RegistryEngine Clocked(IRegistryPersistence store, ConfigurationClock clock) => new(new()
    {
        RegistryId = "configuration",
        PublicRoot = new Uri("https://registry.example"),
        Model = RegistryModel.Compile(RegistryJson.Parse(ModelSource)),
        AllowCapabilityUpdates = true,
        TimeProvider = clock
    }, store, new PermitPolicy());

    private sealed class ConfigurationClock : TimeProvider
    {
        internal DateTimeOffset Utc { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Utc;
    }
}
