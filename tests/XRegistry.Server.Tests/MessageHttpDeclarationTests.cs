// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class MessageHttpDeclarationTests
{
    [Test]
    [Arguments("""{"status":""}""")]
    [Arguments("""{"status":"99"}""")]
    [Arguments("""{"status":"600"}""")]
    [Arguments("""{"status":"2O0"}""")]
    [Arguments("""{"status":"200 "}""")]
    [Arguments("""{"status":"\u0662\u0660\u0660"}""")]
    [Arguments("""{"status":"200","method":"GET"}""")]
    [Arguments("""{"status":"{+status}"}""")]
    [Arguments("""{"query":[{"name":"foo","required":null}]}""")]
    [Arguments("""{"query":[{"name":"foo","value":null}]}""")]
    public async Task InvalidResponseDeclarationsCannotPublishOrReplaceValidMessageMetadata(string options)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"protocol":"HTTP","protocoloptions":""" + options + "}"), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);

        await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"protocol":"HTTP","protocoloptions":{"status":"204","query":[{"name":"foo","value":"bar"}]}}""");
        var before = (await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m",
            """{"protocoloptions":""" + options + "}"), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("100")]
    [Arguments("204")]
    [Arguments("599")]
    [Arguments("{status}")]
    public async Task ValidResponseDeclarationsAndQueryDeclarationsRoundTrip(string status)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            $$$$"""{"protocol":"HTTP","protocoloptions":{"status":"{{{{status}}}}","query":[{"name":"foo","value":"bar"},{"name":"empty","value":"","required":true}]}}""");
        var options = result.Metadata!.RootElement.GetProperty("protocoloptions");
        var query = options.GetProperty("query");

        await Assert.That(options.GetProperty("status").GetString()).IsEqualTo(status);
        await Assert.That(query.GetArrayLength()).IsEqualTo(2);
        await Assert.That(query[0].GetProperty("name").GetString()).IsEqualTo("foo");
        await Assert.That(query[0].GetProperty("value").GetString()).IsEqualTo("bar");
        await Assert.That(query[0].GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(query[1].GetProperty("name").GetString()).IsEqualTo("empty");
        await Assert.That(query[1].GetProperty("value").GetString()).IsEqualTo("");
        await Assert.That(query[1].GetProperty("required").GetBoolean()).IsTrue();
        await Assert.That(options.TryGetProperty("method", out _)).IsFalse();
    }

    [Test]
    [Arguments(RegistryModelKind.Message)]
    [Arguments(RegistryModelKind.Media)]
    public async Task PackagedHttpQueryDeclarationsRejectMapsAndKeepRepeatedFreeFormNames(RegistryModelKind kind)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(kind);
        foreach (var query in new[] { """{"X-Token":"value"}""", "{}", "\"X-Token=value\"" })
        {
            var failure = await Assert.That(async () => await Send(engine, RegistryAction.Replace,
                "/messagegroups/g/messages/m", """{"protocol":"HTTP","protocoloptions":{"query":""" + query + "}}"))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a query shape rejection.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo("/messagegroups/g/messages/m/versions/1");
            var cause = failure.InnerException as RegistryException
                ?? throw new InvalidOperationException("Expected the metadata diagnostic.");
            await Assert.That(cause.Diagnostic.Path).IsEqualTo("/protocoloptions/query");
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        }

        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"protocol":"HTTP","protocoloptions":{"query":[
              {"name":"X-Token","value":"one"},{"name":"a~/b","value":"two"},{"name":"X-Token","value":"three"}]}}
            """);
        var declarations = result.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("query");
        await Assert.That(declarations.GetArrayLength()).IsEqualTo(3);
        await Assert.That(declarations[0].GetProperty("name").GetString()).IsEqualTo("X-Token");
        await Assert.That(declarations[0].GetProperty("value").GetString()).IsEqualTo("one");
        await Assert.That(declarations[1].GetProperty("name").GetString()).IsEqualTo("a~/b");
        await Assert.That(declarations[2].GetProperty("name").GetString()).IsEqualTo("X-Token");
        await Assert.That(declarations[2].GetProperty("value").GetString()).IsEqualTo("three");
        foreach (var declaration in declarations.EnumerateArray())
        {
            await Assert.That(declaration.GetProperty("required").GetBoolean()).IsFalse();
        }
    }

    [Test]
    public async Task MediaPresetUsesTheSelectedMessageModel()
    {
        var compiledMedia = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var media = compiledMedia.EffectiveModel.RootElement.GetProperty("groups").GetProperty("messagegroups");
        var message = BuiltInRegistryModels.Compile(RegistryModelKind.Message).EffectiveModel.RootElement
            .GetProperty("groups").GetProperty("messagegroups");
        var attributes = media.GetProperty("resources").GetProperty("messages").GetProperty("attributes");

        await Assert.That(attributes.TryGetProperty("basemessage", out _)).IsTrue();
        await Assert.That(attributes.TryGetProperty("basemessageuri", out _)).IsFalse();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(media.GetRawText()),
            JsonNode.Parse(message.GetRawText()))).IsTrue();
        await Assert.That(ReferenceEquals(compiledMedia.Groups["endpoints"].Resources["messages"],
            compiledMedia.Groups["messagegroups"].Resources["messages"])).IsTrue();
        using var authored = BuiltInRegistryModels.LoadSource(RegistryModelKind.Media);
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(compiledMedia.Source.RootElement.GetRawText()),
            JsonNode.Parse(authored.RootElement.GetRawText()))).IsTrue();
        var captured = RegistryModel.CompileCaptured(compiledMedia.Source, compiledMedia.ResolvedSource,
            new() { SourceUri = new Uri("https://xregistry.invalid/spec/workingdrafts/models/media-endpoints/model.json") });
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(captured.EffectiveModel.RootElement.GetRawText()),
            JsonNode.Parse(compiledMedia.EffectiveModel.RootElement.GetRawText()))).IsTrue();
        await Assert.That(ReferenceEquals(captured.Groups["endpoints"].Resources["messages"],
            captured.Groups["messagegroups"].Resources["messages"])).IsTrue();
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    [Arguments("hTtP")]
    public async Task MediaMessageHttpDeclarationsRetainCorrectedOptionsAcrossRestart(string protocol)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Media, store);
        const string path = "/messagegroups/g/messages/m";
        var input = $$$"""
            {"protocol":"{{{protocol}}}","protocoloptions":{"status":"204","query":[{"name":"foo","value":"bar"}],
              "headers":[{"name":"X-Example","value":"ready","specurl":"../header-definition"}]}}
            """;
        var result = await Send(engine, RegistryAction.Replace, path, input);
        var options = result.Metadata!.RootElement.GetProperty("protocoloptions");
        await Assert.That(options.GetProperty("status").GetString()).IsEqualTo("204");
        await Assert.That(options.GetProperty("query")[0].GetProperty("name").GetString()).IsEqualTo("foo");
        await Assert.That(options.GetProperty("query")[0].GetProperty("value").GetString()).IsEqualTo("bar");
        await Assert.That(options.GetProperty("query")[0].GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(options.GetProperty("headers")[0].GetProperty("specurl").GetString())
            .IsEqualTo("../header-definition");
        var materialized = await MessageDefinitionMaterializer.MaterializeAsync(new MessageDefinition(
            RegistryJson.Parse(input), new Uri("https://registry.example/message"),
            model: BuiltInRegistryModels.Compile(RegistryModelKind.Media)));
        var materializedOptions = materialized.Metadata.RootElement.GetProperty("protocoloptions");
        await Assert.That(materializedOptions.GetProperty("status").GetString()).IsEqualTo("204");
        await Assert.That(materializedOptions.GetProperty("query")[0].GetProperty("value").GetString()).IsEqualTo("bar");
        await Assert.That(materializedOptions.GetProperty("query")[0].GetProperty("required").GetBoolean()).IsFalse();
        foreach (var (invalid, pathToError) in new[]
        {
            ("""{"status":"600"}""", "/protocoloptions/status"),
            ("""{"status":"200","method":"GET"}""", "/protocoloptions/status"),
            ("""{"method":"two words"}""", "/protocoloptions/method")
        })
        {
            var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
                new MessageDefinition(RegistryJson.Parse(
                    $$"""{"protocol":"{{protocol}}","protocoloptions":{{invalid}}}"""),
                    new Uri("https://registry.example/message"),
                    model: BuiltInRegistryModels.Compile(RegistryModelKind.Media))))
                .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected invalid HTTP options.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo(pathToError);
        }
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[]
        {
            """{"protocoloptions":{"query":{"foo":"bar"}}}""",
            """{"protocoloptions":{"query":[{"name":"foo","value":false}]}}""",
            """{"protocoloptions":{"status":"200","method":"GET"}}""",
            """{"protocoloptions":{"headers":[{"name":"X-Example","value":null}]}}"""
        })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, invalid), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
                .IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path,
            $$$"""{"protocol":"{{{protocol}}}","protocoloptions":{"method":"two words"}}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);

        const string requestPath = "/messagegroups/g/messages/request";
        var request = $$$"""{"protocol":"{{{protocol}}}","protocoloptions":{"method":"CUSTOM+1"}}""";
        var requestResult = await Send(engine, RegistryAction.Replace, requestPath, request);
        await Assert.That(requestResult.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("method").GetString())
            .IsEqualTo("CUSTOM+1");
        var materializedRequest = await MessageDefinitionMaterializer.MaterializeAsync(new MessageDefinition(
            RegistryJson.Parse(request), new Uri("https://registry.example/request"),
            model: BuiltInRegistryModels.Compile(RegistryModelKind.Media)));
        await Assert.That(materializedRequest.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("method").GetString())
            .IsEqualTo("CUSTOM+1");
        var restarted = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Media, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await Send(restarted, RegistryAction.Read, requestPath)).Metadata!.RootElement
            .GetProperty("protocoloptions").GetProperty("method").GetString()).IsEqualTo("CUSTOM+1");
    }

    [Test]
    [Arguments("NATS", """{"reply-to":"replies.{device}","headers":[{"name":"X-A","value":"hello","specurl":"../header"}]}""", "reply-to", "replies.{device}")]
    [Arguments("MQTT/5.0", """{"correlation_data":"AAH/","content_type":"application/json; charset=utf-8","user_properties":[{"name":"X-A","value":"hello","specurl":"../header"}]}""", "correlation_data", "AAH/")]
    [Arguments("KAFKA", """{"topic":"orders.{device}","headers":[{"name":"X-A","value":"hello","specurl":"../header"}]}""", "topic", "orders.{device}")]
    public async Task MediaMessageOtherProtocolsUseCorrectedDeclarations(string protocol, string options, string field, string expected)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Media);
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            $$"""{"protocol":"{{protocol}}","protocoloptions":{{options}}}""");
        var actual = result.Metadata!.RootElement.GetProperty("protocoloptions");
        await Assert.That(actual.GetProperty(field).GetString()).IsEqualTo(expected);
        var headers = actual.GetProperty(protocol == "MQTT/5.0" ? "user_properties" : "headers");
        var header = headers[0];
        await Assert.That(header.GetProperty("specurl").GetString()).IsEqualTo("../header");
        if (protocol == "MQTT/5.0")
        {
            await Assert.That(actual.GetProperty("content_type").GetString()).IsEqualTo("application/json; charset=utf-8");
        }
    }

    [Test]
    public async Task MediaMessageAmqpSubjectUsesTheCorrectedOptionalDefault()
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Media);
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"protocol":"AMQP/1.0","protocoloptions":{"properties":{"subject":{"value":"orders"}}}}
            """);
        var subject = result.Metadata!.RootElement.GetProperty("protocoloptions")
            .GetProperty("properties").GetProperty("subject");
        await Assert.That(subject.GetProperty("value").GetString()).IsEqualTo("orders");
        await Assert.That(subject.GetProperty("required").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task MediaMessageBaseReferenceDoesNotAcquireItsTarget()
    {
        var validator = new NeverAcquire();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "media-message",
            PublicRoot = new Uri("https://registry.example/"),
            Model = BuiltInRegistryModels.Compile(RegistryModelKind.Media),
            ObligationValidator = validator
        }, new InMemoryRegistryPersistence(), new PermitPolicy());
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"basemessage":"https://unreachable.invalid/message"}""");
        await Assert.That(result.Metadata!.RootElement.GetProperty("basemessage").GetString())
            .IsEqualTo("https://unreachable.invalid/message");
        await Assert.That(validator.Calls).IsEqualTo(0);
    }

    private sealed class NeverAcquire : IRegistryMetadataObligationValidator
    {
        internal int Calls { get; private set; }

        public ValueTask ValidateAsync(RegistryMetadataObligationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Message base admission must not acquire its target.");
        }
    }
}
