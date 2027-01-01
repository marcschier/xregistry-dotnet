// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class MediaMessageAssociationTests
{
    [Test]
    [Arguments("HTTP", "https://media.example/public")]
    [Arguments("SRT", "srt://media.example:9000")]
    public async Task PublisherMustApproveOpaqueMediaAddressesBeforeTheyCanReachTheOutbox(string protocol, string address)
    {
        const string path = "/endpoints/camera";
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            PublicRoot = new("https://registry.example/catalog"),
            RegistryId = "media",
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Media),
            IsMediaEndpoint = group => group.ToXid() == path && protocol == "HTTP",
            ApprovePublicMetadata = (group, metadata, _) => group.ToXid() == path &&
                metadata.GetProperty("protocol").GetString() == protocol &&
                metadata.GetProperty("protocoloptions").GetProperty("endpoints").EnumerateArray()
                    .All(item => item.GetProperty("uri").GetString() == address)
        }, store, new PermitPolicy());
        var method = protocol == "HTTP" ? "\"method\":\"GET\"," : "";
        string Options(string uri) => $$$"""
            {"protocoloptions":{ {{{method}}}"endpoints":[{"uri":"{{{uri}}}"}]}}
            """;
        var input = JsonNode.Parse(Options(address))!;
        input["protocol"] = protocol;
        input["usage"] = new JsonArray("consumer");
        await Send(engine, RegistryAction.Replace, path, input.ToJsonString());
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var failure = await Assert.That(async () => await Send(engine, RegistryAction.Patch, path,
            Options(address + "?ticket=private-marker"))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("forbidden");
        await Assert.That(failure.ToString()).DoesNotContain("private-marker");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var batch = (await engine.ReadEventBatchesAsync(Writer())).Single();
        await Assert.That(batch.Events.RootElement.GetRawText()).DoesNotContain("private-marker");
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("hTtP")]
    public async Task ExplicitHttpMediaContractChecksMergedStateAndMessageOwnership(string protocol)
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            PublicRoot = new("https://registry.example/catalog"),
            RegistryId = "media",
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Media),
            ObligationValidator = new RejectAcquisition(),
            IsMediaEndpoint = static path => path.ToXid() == "/endpoints/video"
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        const string path = "/endpoints/video";
        const string target = "/messagegroups/external/messages/item";
        await Send(engine, RegistryAction.Replace, target, "{}");
        await Send(engine, RegistryAction.Replace, "/endpoints/messages",
            """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"method":"POST"}}""");
        await Send(engine, RegistryAction.Replace, "/endpoints/messages/messages/direct", "{}");
        await Send(engine, RegistryAction.Replace, "/endpoints/messages/messages/alias", AliasBody(target));
        await Send(engine, RegistryAction.Replace, path, $$$"""
            {"usage":["consumer"],"protocol":"{{{protocol}}}","protocoloptions":{
              "method":"GET","endpoints":[{"uri":"https://media.example/live"}]}}
            """);
        await Send(engine, RegistryAction.Patch, path, """{"name":"camera"}""");
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var snapshot = await store.ReadSnapshotAsync();
        foreach (var body in new[]
        {
            """{"usage":["producer"]}""", """{"usage":["subscriber"]}""",
            """{"envelope":"CloudEvents/1.0"}""", """{"messagegroups":["/messagegroups/external"]}""",
            """{"protocoloptions":{"endpoints":[{"uri":"ftp://media.example/live"}]}}""",
            """{"messages":{"inline":{}}}""", """{"messages":{"copy":{"meta":{"xref":"/messagegroups/external/messages/item"}}}}"""
        })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, body), "invalid_attribute");
        }
        foreach (var body in new[] { "{}", AliasBody(target) })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Replace, path + "/messages/rejected", body), "invalid_attribute");
        }
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(snapshot.Generation);
        var restarted = new RegistryEngine(options, store, new PermitPolicy());
        await Assert.That((await restarted.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var retained = (await Send(restarted, RegistryAction.Read, path)).Metadata!;
        await Assert.That(retained.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That(EndpointDefinition.MaterializeMedia(retained).GetProtocolOption("method").GetString()).IsEqualTo("GET");
        await Assert.That(retained.RootElement.GetProperty("messagescount").GetInt32()).IsZero();
        await Assert.That((await Send(restarted, RegistryAction.Read, "/endpoints/messages")).Metadata!.RootElement
            .GetProperty("messagescount").GetInt32()).IsEqualTo(2);
    }

    private sealed class RejectAcquisition : IRegistryMetadataObligationValidator
    {
        public ValueTask ValidateAsync(RegistryMetadataObligationContext context, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("An invalid media association must be rejected before external validation.");
    }

    private const string Model = """
        {"groups":{"ports":{"singular":"port",
          "modelcompatiblewith":"https://xregistry.io/xreg/domains/endpoint/specs/model.json",
          "attributes":{"usage":{"type":"array","item":{"type":"string"}},"protocol":{"type":"string"}},
          "resources":{
            "notices":{"singular":"notice","hasdocument":false,
              "modelcompatiblewith":"https://xregistry.io/xreg/domains/message/specs/model.json"},
            "notes":{"singular":"note","hasdocument":false}
          }}}}
        """;

    [Test]
    [Arguments("messages", "message", "SRT", false)]
    [Arguments("messages", "message", "sRt", true)]
    [Arguments("notices", "notice", "SRT", false)]
    [Arguments("notices", "notice", "sRt", true)]
    public async Task MediaEndpointRejectsDirectAndAliasMessageCreationAtomically(
        string plural, string singular, string protocol, bool alias)
    {
        var model = WithMessageNames(plural, singular);
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model, store);
        await Send(engine, RegistryAction.Replace, "/ports/target", """{"usage":["consumer"],"protocol":"HTTP"}""");
        var target = "/ports/target/" + plural + "/original";
        await Send(engine, RegistryAction.Replace, target, "{}");
        await Send(engine, RegistryAction.Replace, "/ports/media",
            new JsonObject { ["usage"] = new JsonArray("consumer"), ["protocol"] = protocol }.ToJsonString());
        await Send(engine, RegistryAction.Replace, "/ports/media/notes/n", "{}");
        var before = (await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement.GetRawText();
        var targetBefore = (await Send(engine, RegistryAction.Read, target)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            generation = snapshot.Generation;
        }

        var path = "/ports/media/" + plural + "/rejected";
        var body = alias ? AliasBody(target) : "{}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, body), "invalid_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await Send(engine, RegistryAction.Read, target)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(targetBefore);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Read, path), "not_found");
        var restarted = Create(model, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, "/ports/media")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await ExpectCode(() => Send(restarted, RegistryAction.Read, path), "not_found");

        await Send(restarted, RegistryAction.Replace, "/ports/media/notes/another", "{}");
        await Send(restarted, RegistryAction.Replace, "/ports/messaging", """{"usage":["consumer"],"protocol":"HTTP"}""");
        await Send(restarted, RegistryAction.Replace, "/ports/messaging/" + plural + "/direct", "{}");
        await Send(restarted, RegistryAction.Replace, "/ports/messaging/" + plural + "/alias",
            AliasBody(target));
        var messaging = (await Send(restarted, RegistryAction.Read, "/ports/messaging")).Metadata!.RootElement;
        await Assert.That(messaging.GetProperty(plural + "count").GetInt32()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MediaEndpointRetainsUnannotatedResources(bool alias)
    {
        var model = JsonNode.Parse(Model)!;
        model["groups"]!["ports"]!["resources"]!["notices"]!.AsObject().Remove("modelcompatiblewith");
        var engine = Create(model.ToJsonString(), new InMemoryRegistryPersistence());
        await Send(engine, RegistryAction.Replace, "/ports/target", """{"usage":["consumer"],"protocol":"HTTP"}""");
        const string target = "/ports/target/notices/original";
        await Send(engine, RegistryAction.Replace, target, "{}");
        await Send(engine, RegistryAction.Replace, "/ports/media", """{"usage":["consumer"],"protocol":"SRT"}""");
        var body = alias ? AliasBody(target) : "{}";

        await Send(engine, RegistryAction.Replace, "/ports/media/notices/m", body);

        var group = (await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement;
        await Assert.That(group.GetProperty("noticescount").GetInt32()).IsEqualTo(1);
        var metadata = (await Send(engine, RegistryAction.Read, "/ports/media/notices/m/meta")).Metadata!.RootElement;
        await Assert.That(metadata.GetProperty("noticeid").GetString()).IsEqualTo("m");
        await Assert.That(metadata.TryGetProperty("xref", out var reference)).IsEqualTo(alias);
        if (alias) { await Assert.That(reference.GetString()).IsEqualTo(target); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConventionalMessagesAreRejectedWithoutResourceAnnotation(bool alias)
    {
        var model = JsonNode.Parse(WithMessageNames("messages", "message"))!;
        model["groups"]!["ports"]!["resources"]!["messages"]!.AsObject().Remove("modelcompatiblewith");
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        await Send(engine, RegistryAction.Replace, "/ports/target", """{"usage":["consumer"],"protocol":"HTTP"}""");
        const string target = "/ports/target/messages/original";
        await Send(engine, RegistryAction.Replace, target, "{}");
        await Send(engine, RegistryAction.Replace, "/ports/media", """{"usage":["consumer"],"protocol":"SRT"}""");
        var before = (await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync()) { generation = snapshot.Generation; }

        var body = alias ? AliasBody(target) : "{}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/ports/media/messages/m", body),
            "invalid_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/ports/media/messages/m"), "not_found");
    }

    [Test]
    [Arguments("messages")]
    [Arguments("notices")]
    public async Task EachMessageCompatibleResourceTypeIsRejected(string plural)
    {
        var model = JsonNode.Parse(Model)!;
        model["groups"]!["ports"]!["resources"]!["messages"] = new JsonObject
        {
            ["singular"] = "message",
            ["hasdocument"] = false,
            ["modelcompatiblewith"] = "https://xregistry.io/xreg/domains/message/specs/model.json"
        };
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        await Send(engine, RegistryAction.Replace, "/ports/media", """{"usage":["consumer"],"protocol":"SRT"}""");
        var before = (await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync()) { generation = snapshot.Generation; }

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/ports/media/" + plural + "/m", "{}"),
            "invalid_attribute");

        var after = (await Send(engine, RegistryAction.Read, "/ports/media")).Metadata!.RootElement;
        await Assert.That(after.GetRawText()).IsEqualTo(before);
        await Assert.That(after.GetProperty("messagescount").GetInt32()).IsEqualTo(0);
        await Assert.That(after.GetProperty("noticescount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
    }

    [Test]
    [Arguments("messages", "message")]
    [Arguments("notices", "notice")]
    public async Task NestedMediaMessageCreationRollsBackTheWholeGroup(string plural, string singular)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(WithMessageNames(plural, singular), store);
        var rootBefore = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            generation = snapshot.Generation;
        }

        var metadata = new JsonObject
        {
            ["usage"] = new JsonArray("consumer"),
            ["protocol"] = "SRT",
            [plural] = new JsonObject { ["m"] = new JsonObject() },
            ["notes"] = new JsonObject { ["n"] = new JsonObject() }
        };
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/ports/media", metadata.ToJsonString()),
            "invalid_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(rootBefore);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/ports/media"), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/ports/media/notes/n"), "not_found");
    }

    [Test]
    [Arguments("messages", "message")]
    [Arguments("notices", "notice")]
    public async Task NestedMediaMessageFailureRollsBackOtherGroupsInTheSameRequest(string plural, string singular)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(WithMessageNames(plural, singular), store);
        await Send(engine, RegistryAction.Replace, "/ports/good", """{"usage":["consumer"],"protocol":"HTTP"}""");
        var rootBefore = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText();
        var groupBefore = (await Send(engine, RegistryAction.Read, "/ports/good")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            generation = snapshot.Generation;
        }

        var metadata = new JsonObject
        {
            ["ports"] = new JsonObject
            {
                ["good"] = new JsonObject
                {
                    ["notes"] = new JsonObject { ["changed"] = new JsonObject() }
                },
                ["media"] = new JsonObject
                {
                    ["usage"] = new JsonArray("consumer"),
                    ["protocol"] = "SRT",
                    [plural] = new JsonObject { ["m"] = new JsonObject() }
                }
            }
        };
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/", metadata.ToJsonString()),
            "invalid_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(rootBefore);
        await Assert.That((await Send(engine, RegistryAction.Read, "/ports/good")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(groupBefore);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/ports/media"), "not_found");
        await ExpectCode(() => Send(engine, RegistryAction.Read, "/ports/good/notes/changed"), "not_found");
    }

    [Test]
    [Arguments("messages", "message")]
    [Arguments("notices", "notice")]
    public async Task SwitchingMessagingEndpointToMediaPreservesItsMessagesOnRejection(string plural, string singular)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = Create(WithMessageNames(plural, singular), store);
        await Send(engine, RegistryAction.Replace, "/ports/e", """{"usage":["consumer"],"protocol":"HTTP"}""");
        var message = "/ports/e/" + plural + "/m";
        await Send(engine, RegistryAction.Replace, message, "{}");
        var groupBefore = (await Send(engine, RegistryAction.Read, "/ports/e")).Metadata!.RootElement.GetRawText();
        var messageBefore = (await Send(engine, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            generation = snapshot.Generation;
        }

        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/ports/e", """{"protocol":"SRT"}"""),
            "invalid_attribute");

        await Assert.That((await Send(engine, RegistryAction.Read, "/ports/e")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(groupBefore);
        await Assert.That((await Send(engine, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(messageBefore);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
        await Send(engine, RegistryAction.Delete, message);
        var updated = await Send(engine, RegistryAction.Patch, "/ports/e", """{"protocol":"SRT"}""");
        await Assert.That(updated.Metadata!.RootElement.GetProperty("protocol").GetString()).IsEqualTo("SRT");
        await Assert.That(updated.Metadata.RootElement.GetProperty(plural + "count").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments("messages", "message")]
    [Arguments("notices", "notice")]
    public async Task AdoptingEndpointContractRejectsExistingMediaMessageAssociations(string plural, string singular)
    {
        var optedIn = WithMessageNames(plural, singular);
        var ordinary = optedIn.Replace(
            "\"modelcompatiblewith\":\"https://xregistry.io/xreg/domains/endpoint/specs/model.json\",",
            "", StringComparison.Ordinal);
        var store = new InMemoryRegistryPersistence();
        var engine = Create(ordinary, store);
        await Send(engine, RegistryAction.Replace, "/ports/e", """{"usage":["consumer"],"protocol":"SRT"}""");
        var message = "/ports/e/" + plural + "/m";
        await Send(engine, RegistryAction.Replace, message, "{}");
        var modelBefore = (await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText();
        var groupBefore = (await Send(engine, RegistryAction.Read, "/ports/e")).Metadata!.RootElement.GetRawText();
        var messageBefore = (await Send(engine, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        long generation;
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            generation = snapshot.Generation;
        }

        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/modelsource", optedIn), "model_compliance_error");

        await Assert.That((await Send(engine, RegistryAction.Read, "/modelsource")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(modelBefore);
        await Assert.That((await Send(engine, RegistryAction.Read, "/ports/e")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(groupBefore);
        await Assert.That((await Send(engine, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(messageBefore);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        using (var snapshot = await store.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Generation).IsEqualTo(generation);
        }
        await Send(engine, RegistryAction.Delete, message);
        await Send(engine, RegistryAction.Replace, "/modelsource", optedIn);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, message, "{}"), "invalid_attribute");
    }

    private static string AliasBody(string target) =>
        new JsonObject { ["meta"] = new JsonObject { ["xref"] = target } }.ToJsonString();

    private static string WithMessageNames(string plural, string singular) =>
        Model.Replace("\"notices\"", "\"" + plural + "\"", StringComparison.Ordinal)
            .Replace("\"notice\"", "\"" + singular + "\"", StringComparison.Ordinal);
}
