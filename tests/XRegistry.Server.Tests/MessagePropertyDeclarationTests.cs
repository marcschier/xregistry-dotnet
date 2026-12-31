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

public class MessagePropertyDeclarationTests
{
    [Test]
    [Arguments("options", "[]")]
    [Arguments("mode", "\"custom\"")]
    [Arguments("format", "42")]
    public async Task OpaqueCloudEventsOptionsRejectAtomicallyAndAllowReversal(string field, string invalid)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var options = model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["envelope"]!["ifvalues"]!["CloudEvents/1.0"]!["siblingattributes"]!["envelopeoptions"]!.AsObject();
        if (field == "options")
        {
            options["type"] = "any";
            options.Remove("attributes");
        }
        else
        {
            var attribute = options["attributes"]![field]!.AsObject();
            attribute["type"] = "any";
            attribute.Remove("enum");
        }
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string value) => new JsonObject
        {
            ["envelope"] = "CloudEvents/1.0",
            ["envelopemetadata"] = new JsonObject(),
            ["envelopeoptions"] = field == "options" ? JsonNode.Parse(value) : new JsonObject { [field] = JsonNode.Parse(value) }
        }.ToJsonString();
        var valid = field switch { "options" => "{}", "mode" => "\"binary\"", _ => "\"application/cloudevents+json\"" };
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata(invalid)), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, path, Metadata(valid));
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid)), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Send(engine, RegistryAction.Patch, path, """{"envelopeoptions":null}""");
        await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.TryGetProperty("envelopeoptions", out _)).IsFalse();
        var restored = await Send(engine, RegistryAction.Patch, path, Metadata(valid));
        await Assert.That(JsonNode.DeepEquals(
            JsonNode.Parse(restored.Metadata!.RootElement.GetProperty("envelopeoptions").GetRawText()),
            JsonNode.Parse(RegistryJson.Parse(Metadata(valid)).RootElement.GetProperty("envelopeoptions").GetRawText()))).IsTrue();
    }

    [Test]
    public async Task StructuredFormatMismatchCannotPublishOrChangeStoredRepresentation()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string format) => new JsonObject
        {
            ["envelope"] = "CloudEvents/1.0",
            ["envelopeoptions"] = new JsonObject { ["mode"] = "structured", ["format"] = format },
            ["envelopemetadata"] = new JsonObject
            {
                ["datacontenttype"] = new JsonObject { ["value"] = "application/json" }
            },
            ["datacontenttype"] = "application/cloudevents+json",
            ["protocol"] = "HTTP",
            ["protocoloptions"] = new JsonObject
            {
                ["headers"] = new JsonArray(new JsonObject { ["name"] = "Content-Type", ["value"] = "application/cloudevents+json" })
            }
        }.ToJsonString();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("application/json")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, path, Metadata("application/cloudevents+json"));
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var format in new[] { "application/json", "not a media type" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path,
                new JsonObject { ["envelopeoptions"] = new JsonObject { ["mode"] = "structured", ["format"] = format } }.ToJsonString()), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var revised = await Send(engine, RegistryAction.Patch, path,
            """{"envelopeoptions":{"mode":"structured","format":"APPLICATION/CLOUDEVENTS+JSON"}}""");
        await Assert.That(revised.Metadata!.RootElement.GetProperty("envelopeoptions").GetProperty("format").GetString())
            .IsEqualTo("APPLICATION/CLOUDEVENTS+JSON");
        await Assert.That(revised.Metadata.RootElement.GetProperty("envelopemetadata").GetProperty("datacontenttype").GetProperty("value").GetString())
            .IsEqualTo("application/json");
    }

    [Test]
    public async Task HttpQueryNamesAreNotDeclarationMetadataAndInvalidTemplatesRejectAtomically()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string name, string value) => new JsonObject
        {
            ["protocol"] = "HTTP",
            ["protocoloptions"] = new JsonObject
            {
                ["query"] = new JsonArray(new JsonObject { ["name"] = name, ["value"] = value })
            }
        }.ToJsonString();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("description", "{+device}")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, path, Metadata("description", "orders/{device}"));
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var (name, value) in new[]
        {
            ("description", "{device*}"), ("specurl", "{device*}"), ("type", "{device*}"), ("required", "{device*}"),
            ("{+name}", "orders")
        })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(name, value)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var updated = await Send(engine, RegistryAction.Patch, path, Metadata("required", "replies/{device}"));
        var declaration = updated.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("query")[0];
        await Assert.That(declaration.GetProperty("name").GetString()).IsEqualTo("required");
        await Assert.That(declaration.GetProperty("value").GetString()).IsEqualTo("replies/{device}");
        await Assert.That(declaration.GetProperty("required").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task UnversionedMqttCannotBypassMessageOrGroupDomainAdmission()
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var attributes = model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!.AsObject();
        attributes["protocol"]!.AsObject().Remove("ifvalues");
        attributes["protocoloptions"] = new JsonObject { ["type"] = "any" };
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string group = "/messagegroups/g";
        const string message = "/messagegroups/g/messages/m";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, group, """{"protocol":"MQTT"}"""), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, message,
            """{"protocol":"mqtt","protocoloptions":{}}"""), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, group, """{"protocol":"MQTT/5.0"}""");
        await Send(engine, RegistryAction.Replace, message, """{"protocol":"MQTT/5.0","protocoloptions":{"retain":false}}""");
        var groupBefore = (await Send(engine, RegistryAction.Read, group)).Metadata!.RootElement.GetRawText();
        var messageBefore = (await Send(engine, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, group, """{"protocol":"MQTT"}"""), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, message, """{"protocol":"mqtt"}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, group)).Metadata!.RootElement.GetRawText()).IsEqualTo(groupBefore);
        await Assert.That((await Send(engine, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText()).IsEqualTo(messageBefore);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, group)).Metadata!.RootElement.GetRawText()).IsEqualTo(groupBefore);
        await Assert.That((await Send(restarted, RegistryAction.Read, message)).Metadata!.RootElement.GetRawText()).IsEqualTo(messageBefore);
    }

    [Test]
    public async Task OpaqueKafkaPartitionRejectsNonIntegersWithoutChangingStoredState()
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["protocol"]!["ifvalues"]!["KAFKA"]!["siblingattributes"]!["protocoloptions"]!["attributes"]!["partition"]!["type"] = "any";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string value) => """{"protocol":"KAFKA","protocoloptions":{"partition":""" + value + "}}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("1.5")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, path, Metadata("0"));
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[] { "1e-1", "\"1\"", "false", "[]", "{}" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        foreach (var value in new[] { "1.0", "1e2", "0" })
        {
            var updated = await Send(engine, RegistryAction.Patch, path, Metadata(value));
            await Assert.That(RegistryNumber.FromElement(updated.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("partition")).IsInteger).IsTrue();
            await Assert.That(updated.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("partition").GetDecimal())
                .IsEqualTo(value == "1e2" ? 100m : value == "1.0" ? 1m : 0m);
        }
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText());
        var cleared = await Send(engine, RegistryAction.Patch, path, Metadata("null"));
        await Assert.That(cleared.Metadata!.RootElement.GetProperty("protocoloptions").TryGetProperty("partition", out _)).IsFalse();
    }

    [Test]
    [Arguments("HTTP", "path", "/orders/{device}")]
    [Arguments("MQTT/3.1.1", "topic_name", "orders/{device}")]
    [Arguments("MQTT/5.0", "topic_name", "orders/{device}")]
    [Arguments("MQTT/5.0", "response_topic", "replies/{device}")]
    [Arguments("MQTT/5.0", "content_type", "application/json")]
    [Arguments("KAFKA", "topic", "orders/{device}")]
    [Arguments("KAFKA", "key", "{device}")]
    [Arguments("NATS", "subject", "orders.{device}")]
    [Arguments("NATS", "reply-to", "replies.{device}")]
    public async Task OpaqueProtocolTextFieldsRejectInvalidWritesAndRetainAuthoredTemplates(
        string protocol, string field, string valid)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var options = model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["protocol"]!["ifvalues"]![protocol]!["siblingattributes"]!["protocoloptions"]!.AsObject();
        options["attributes"]![field]!["type"] = "any";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string value) => new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject { [field] = JsonNode.Parse(value) }
        }.ToJsonString();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("1")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var created = await Send(engine, RegistryAction.Replace, path, Metadata(JsonValue.Create(valid)!.ToJsonString()));
        await Assert.That(created.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty(field).GetString()).IsEqualTo(valid);
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[] { "false", "[]", """{"value":"orders"}""" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var cleared = await Send(engine, RegistryAction.Patch, path, Metadata("null"));
        await Assert.That(cleared.Metadata!.RootElement.GetProperty("protocoloptions").TryGetProperty(field, out _)).IsFalse();
        var restored = await Send(engine, RegistryAction.Patch, path, Metadata(JsonValue.Create(valid)!.ToJsonString()));
        await Assert.That(restored.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty(field).GetString()).IsEqualTo(valid);
    }

    [Test]
    public async Task OpaqueHttpQueryDeclarationsRejectInvalidShapesAtomicallyAndCompleteRequiredFlags()
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var options = model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["protocol"]!["ifvalues"]!["HTTP"]!["siblingattributes"]!["protocoloptions"]!.AsObject();
        options["attributes"]!["query"] = new JsonObject { ["type"] = "any" };
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string query) => """{"protocol":"HTTP","protocoloptions":{"query":""" + query + "}}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("""{"q":"x"}""")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var created = await Send(engine, RegistryAction.Replace, path,
            Metadata("""[{"name":"q","value":""},{"name":"a~/b","value":"orders/{device}","required":true}]"""));
        await Assert.That(created.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("query").GetRawText())
            .IsEqualTo("""[{"name":"q","value":"","required":false},{"name":"a~/b","value":"orders/{device}","required":true}]""");
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[]
        {
            "{}", "[null]", """[{"value":"x"}]""", """[{"name":"q","value":1}]""", """[{"name":"q","value":false}]""",
            """[{"name":"q","value":[]}]""", """[{"name":"q","required":"yes"}]"""
        })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var cleared = await Send(engine, RegistryAction.Patch, path, Metadata("null"));
        await Assert.That(cleared.Metadata!.RootElement.GetProperty("protocoloptions").TryGetProperty("query", out _)).IsFalse();
        var restored = await Send(engine, RegistryAction.Patch, path, Metadata("[]"));
        await Assert.That(restored.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("query").GetRawText()).IsEqualTo("[]");
    }

    [Test]
    [Arguments("MQTT/3.1.1")]
    [Arguments("MQTT/5.0")]
    public async Task OpaqueMqttRetainRejectsCoercionAndPreservesAtomicReversalAndRestart(string protocol)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["protocol"]!["ifvalues"]![protocol]!["siblingattributes"]!["protocoloptions"]!["attributes"]!["retain"]!["type"] = "any";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string value) => new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject { ["retain"] = JsonNode.Parse(value) }
        }.ToJsonString();
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("1")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var created = await Send(engine, RegistryAction.Replace, path, Metadata("false"));
        await Assert.That(created.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("retain").GetBoolean()).IsFalse();
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[] { "\"true\"", "0", "[]", """{"value":true}""" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        foreach (var value in new[] { "true", "false" })
        {
            var updated = await Send(engine, RegistryAction.Patch, path, Metadata(value));
            await Assert.That(updated.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("retain").GetBoolean())
                .IsEqualTo(value == "true");
        }
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText());
        var cleared = await Send(engine, RegistryAction.Patch, path, Metadata("null"));
        await Assert.That(cleared.Metadata!.RootElement.GetProperty("protocoloptions").TryGetProperty("retain", out _)).IsFalse();
    }

    [Test]
    public async Task OpaqueAmqpHeaderRejectsNonNativeShapesWithoutChangingStoredState()
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var header = model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["protocol"]!["ifvalues"]!["AMQP/1.0"]!["siblingattributes"]!["protocoloptions"]!["attributes"]!["header"]!.AsObject();
        header["type"] = "any";
        header.Remove("attributes");
        header.Remove("namecharset");
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string value) => """{"protocol":"AMQP/1.0","protocoloptions":{"header":""" + value + "}}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("[]")), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var created = await Send(engine, RegistryAction.Replace, path,
            Metadata("""{"durable":false,"first-acquirer":true,"priority":255,"ttl":4294967295,"delivery-count":0}"""));
        var retained = created.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("header");
        await Assert.That(retained.GetProperty("durable").GetBoolean()).IsFalse();
        await Assert.That(retained.GetProperty("first-acquirer").GetBoolean()).IsTrue();
        await Assert.That(retained.GetProperty("priority").GetInt32()).IsEqualTo(255);
        await Assert.That(retained.GetProperty("ttl").GetUInt32()).IsEqualTo(uint.MaxValue);
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[] { "[]", """{"durable":"true"}""", """{"first-acquirer":{"value":true}}""", """{"priority":256}""" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var updated = await Send(engine, RegistryAction.Patch, path, Metadata("""{"durable":true,"first-acquirer":false}"""));
        await Assert.That(updated.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("header").GetProperty("durable").GetBoolean()).IsTrue();
        await Assert.That(updated.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("header").GetProperty("first-acquirer").GetBoolean()).IsFalse();
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText())
            .IsEqualTo((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText());
    }

    [Test]
    [Arguments("../schemas/event.json#/$defs/Event")]
    [Arguments("urn:example:event")]
    [Arguments("")]
    public async Task OpaqueSchemaUriAttributesCannotBypassDomainSyntaxOrChangeStateOnInvalidPatches(string reference)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!["dataschemauri"]!["type"] = "any";
        var store = new InMemoryRegistryPersistence();
        var engine = Create(model.ToJsonString(), store);
        const string path = "/messagegroups/g/messages/m";
        JsonObject Metadata(string value) => new()
        {
            ["dataschemaformat"] = "JSONSchema/draft-07",
            ["dataschemauri"] = value
        };
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, Metadata("bad uri").ToJsonString()), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var created = await Send(engine, RegistryAction.Replace, path, Metadata(reference).ToJsonString());
        await Assert.That(created.Metadata!.RootElement.GetProperty("dataschemauri").GetString()).IsEqualTo(reference);
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[] { "schemas/%xz", "https://schemas.example\\event", "https://[invalid/event" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(invalid).ToJsonString()), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = Create(model.ToJsonString(), store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
    }

    [Test]
    public async Task CharsetEquivalentContentTypesPublishWithoutRewritingAndInvalidRevisionsRemainAtomic()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        const string path = "/messagegroups/g/messages/m";
        const string input = """
            {"datacontenttype":"text/plain; charset=utf-8; profile=Case",
             "envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},
             "envelopemetadata":{"datacontenttype":{"value":"TEXT/Plain; PROFILE=Case; CharSet=\"UTF-8\""}},
             "protocol":"HTTP","protocoloptions":{"headers":[
               {"name":"Content-Type","value":"Text/Plain; CHARSET=uTf-8; profile=Case"}]}}
            """;
        var created = await Send(engine, RegistryAction.Replace, path, input);
        await Assert.That(created.Metadata!.RootElement.GetProperty("datacontenttype").GetString())
            .IsEqualTo("text/plain; charset=utf-8; profile=Case");
        await Assert.That(created.Metadata.RootElement.GetProperty("envelopemetadata").GetProperty("datacontenttype").GetProperty("value").GetString())
            .IsEqualTo("TEXT/Plain; PROFILE=Case; CharSet=\"UTF-8\"");
        await Assert.That(created.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("headers")[0].GetProperty("value").GetString())
            .IsEqualTo("Text/Plain; CHARSET=uTf-8; profile=Case");
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var invalid in new[] { "text/plain; charset=US-ASCII; profile=Case", "text/plain; charset=UTF-8; profile=case" })
        {
            var patch = new JsonObject { ["datacontenttype"] = invalid }.ToJsonString();
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, patch), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
    }

    [Test]
    [Arguments("envelopemetadata")]
    [Arguments("properties")]
    [Arguments("application-properties")]
    [Arguments("message-annotations")]
    [Arguments("delivery-annotations")]
    [Arguments("footer")]
    public async Task OpaqueSpecificationUriPatchesRejectAtomicallyAcrossDeclarationSections(string section)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var model = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var attributes = model["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!;
        var target = section == "envelopemetadata"
            ? attributes["envelope"]!["ifvalues"]!["CloudEvents/1.0"]!["siblingattributes"]!["envelopemetadata"]!.AsObject()
            : attributes["protocol"]!["ifvalues"]!["AMQP/1.0"]!["siblingattributes"]!["protocoloptions"]!["attributes"]![section]!.AsObject();
        target["type"] = "any";
        target.Remove("attributes");
        var engine = Create(model.ToJsonString());
        var name = section == "properties" ? "subject" : "example";
        JsonObject Metadata(string reference)
        {
            var map = new JsonObject { [name] = new JsonObject { ["specurl"] = reference } };
            return section == "envelopemetadata"
                ? new JsonObject { ["envelope"] = "CloudEvents/1.0", ["envelopemetadata"] = map }
                : new JsonObject { ["protocol"] = "AMQP/1.0", ["protocoloptions"] = new JsonObject { [section] = map } };
        }
        await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", Metadata("../specs/property").ToJsonString());
        var before = (await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m",
            Metadata("bad uri").ToJsonString()), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText())
            .IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var updated = await Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m", Metadata("#property").ToJsonString());
        var declarations = section == "envelopemetadata" ? updated.Metadata!.RootElement.GetProperty(section)
            : updated.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty(section);
        await Assert.That(declarations.GetProperty(name).GetProperty("specurl").GetString()).IsEqualTo("#property");
    }

    [Test]
    [Arguments("boolean", "true")]
    [Arguments("integer", "42")]
    [Arguments("decimal", "1.25")]
    [Arguments("uinteger", "18446744073709551617")]
    [Arguments("array", "[true,false,true]")]
    [Arguments("array", "[]")]
    [Arguments("map", """{"one":1,"two":2}""")]
    [Arguments("object", """{"nested":[1,2]}""")]
    [Arguments("any", """{"nested":null,"numbers":[1,2]}""")]
    [Arguments("binary", "\"AAH/\"")]
    [Arguments("timestamp", "\"0000-01-01T00:00:00Z\"")]
    [Arguments("uri", "\"urn:device:42\"")]
    [Arguments("string", "\"{literal.part}\"")]
    [Arguments("stringtemplate", "\"text {id_1}\"")]
    [Arguments("uri", "\"relative/path\"")]
    [Arguments("integer", "2147483647")]
    [Arguments("integer", "-2147483648")]
    public async Task TypedCloudEventsPropertyValuesRetainTheirActualJsonTypes(string type, string value)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        var input = Definition("CloudEvents/1.0", null, "1foo", type, JsonNode.Parse(value));
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", input.ToJsonString());
        var declaration = result.Metadata!.RootElement.GetProperty("envelopemetadata").GetProperty("1foo");

        await Assert.That(declaration.GetProperty("type").GetString()).IsEqualTo(type);
        await Assert.That(declaration.TryGetProperty("value", out var actual)).IsTrue();
        using var expected = JsonDocument.Parse(value);
        await Assert.That(actual.ValueKind).IsEqualTo(expected.RootElement.ValueKind);
        await Assert.That(actual.GetRawText()).IsEqualTo(value);
    }

    [Test]
    [Arguments("application-properties")]
    [Arguments("message-annotations")]
    [Arguments("delivery-annotations")]
    [Arguments("footer")]
    public async Task AmqpMapsPreserveSymbolNamesAndTypedValues(string section)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        var input = Definition(null, section, "X-Custom/Flag~1", "boolean", JsonValue.Create(false));
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", input.ToJsonString());
        var declaration = result.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty(section).GetProperty("X-Custom/Flag~1");

        await Assert.That(declaration.GetProperty("value").GetBoolean()).IsFalse();
        await Assert.That(declaration.GetProperty("type").GetString()).IsEqualTo("boolean");
    }

    [Test]
    public async Task NullAtTheDeclarationBoundaryIsNotALiteralMember()
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        const string path = "/messagegroups/g/messages/m";
        await Send(engine, RegistryAction.Replace, path, """
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"value":"old"}}}
            """);
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path, """
            {"envelopemetadata":{"subject":{"value":null}}}
            """), "invalid_attribute");
        var result = await Send(engine, RegistryAction.Patch, path, """
            {"envelopemetadata":{"subject":null,"1foo":{"value":"new"}}}
            """);
        var declarations = result.Metadata!.RootElement.GetProperty("envelopemetadata");
        await Assert.That(declarations.TryGetProperty("subject", out _)).IsFalse();
        await Assert.That(declarations.GetProperty("1foo").GetProperty("value").GetString()).IsEqualTo("new");
    }

    [Test]
    [Arguments("number")]
    [Arguments("decimal")]
    public async Task ApplicationPropertiesPreserveLiteralNullAndWholeRecords(string type)
    {
        var store = new InMemoryRegistryPersistence();
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        const string path = "/messagegroups/g/messages/m";
        var result = await Send(engine, RegistryAction.Replace, path, $$$$$"""
            {"protocol":"AMQP/1.0","protocoloptions":{"application-properties":{
                "Diagnostic Flag":{"type":"boolean","value":null,"required":true,"specurl":"#diagnostic"},
                "Operation":{},"Amount":{"type":"{{{{{type}}}}}","value":1.234567890123456789}}}}
            """);
        var properties = result.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("application-properties");
        await Assert.That(properties.GetProperty("Diagnostic Flag").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(properties.GetProperty("Operation").TryGetProperty("value", out _)).IsFalse();
        await Assert.That(properties.GetProperty("Amount").GetProperty("value").GetRawText()).IsEqualTo("1.234567890123456789");
        var restarted = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message, store);
        var persisted = (await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetProperty("protocoloptions")
            .GetProperty("application-properties").GetProperty("Diagnostic Flag");
        await Assert.That(persisted.GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        var updated = await Send(restarted, RegistryAction.Patch, path, """
            {"protocoloptions":{"application-properties":{"Diagnostic Flag":{"value":"new"}}}}
            """);
        var replacement = updated.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("application-properties")
            .GetProperty("Diagnostic Flag");
        await Assert.That(replacement.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(replacement.GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(replacement.TryGetProperty("specurl", out _)).IsFalse();
        await Assert.That(replacement.GetProperty("value").GetString()).IsEqualTo("new");
    }

    [Test]
    public async Task PropertySpecificationReferencesAndSubjectUriRefinementAreValidDeclarations()
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"envelope":"CloudEvents/1.0","envelopemetadata":{
              "subject":{"type":"uri","value":"urn:device:42","specurl":"../subject-spec"},
              "optional":{"value":""}
            }}
            """);
        var metadata = result.Metadata!.RootElement.GetProperty("envelopemetadata");
        await Assert.That(metadata.GetProperty("subject").GetProperty("specurl").GetString()).IsEqualTo("../subject-spec");
        await Assert.That(metadata.GetProperty("subject").GetProperty("value").GetString()).IsEqualTo("urn:device:42");
        await Assert.That(metadata.GetProperty("optional").GetProperty("value").GetString()).IsEqualTo("");
    }

    [Test]
    [Arguments("boolean", "\"true\"")]
    [Arguments("integer", "1.25")]
    [Arguments("number", "\"1.25\"")]
    [Arguments("number", "1.25")]
    [Arguments("decimal", "\"1.25\"")]
    [Arguments("uinteger", "-1")]
    [Arguments("any", "null")]
    [Arguments("array", "true")]
    [Arguments("array", "[1,null]")]
    [Arguments("array", "[1,\"two\"]")]
    [Arguments("object", "[1,2]")]
    [Arguments("map", "[]")]
    [Arguments("binary", "\"not-base64\"")]
    [Arguments("symbol", "\"has space\"")]
    [Arguments("timestamp", "\"2026-02-30T00:00:00Z\"")]
    [Arguments("uri", "\"bad uri\"")]
    [Arguments("unknown-type", "\"text\"")]
    [Arguments("boolean", "null")]
    [Arguments("number", "1e400")]
    [Arguments("duration", "\"P\"")]
    [Arguments("duration", "\"P1DT\"")]
    [Arguments("duration", "\"P1.5M\"")]
    [Arguments("duration", "\"PT1M2H\"")]
    [Arguments("stringified integer", "\"1.5\"")]
    [Arguments("integer", "2147483648")]
    [Arguments("integer", "-2147483649")]
    [Arguments("string", "\"bad\\nvalue\"")]
    [Arguments("string", "\"\\uFDD0\"")]
    public async Task MismatchedTypedConstraintsRejectWithoutPublication(string type, string value)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        var input = Definition("CloudEvents/1.0", null, "count", type, JsonNode.Parse(value));
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", input.ToJsonString()), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Assert.That((await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement.GetProperty("messagegroupscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    public async Task DeclarationDefaultsAreDomainDefaultsWithoutInventingAbsentAttributes()
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"envelope":"CloudEvents/1.0","envelopemetadata":{
              "specversion":{},"id":{},"source":{},"type":{},"subject":{},"time":{},"extension":{}
            }}
            """);
        var declarations = result.Metadata!.RootElement.GetProperty("envelopemetadata");
        await Assert.That(declarations.GetProperty("specversion").GetProperty("value").GetString()).IsEqualTo("1.0");
        await Assert.That(declarations.GetProperty("subject").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(declarations.GetProperty("source").GetProperty("type").GetString()).IsEqualTo("uritemplate");
        await Assert.That(declarations.GetProperty("time").GetProperty("value").GetString()).IsEqualTo("0000-01-01T00:00:00Z");
        await Assert.That(declarations.GetProperty("id").GetProperty("required").GetBoolean()).IsTrue();
        await Assert.That(declarations.GetProperty("extension").GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(declarations.GetProperty("extension").TryGetProperty("value", out _)).IsFalse();
        await Assert.That(declarations.TryGetProperty("dataschema", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"id":{"required":false}}""")]
    [Arguments("""{"type":{"required":false}}""")]
    [Arguments("""{"source":{"required":false}}""")]
    [Arguments("""{"specversion":{"required":false}}""")]
    [Arguments("""{"specversion":{"value":"2.0"}}""")]
    [Arguments("""{"specversion":{"type":"uritemplate","value":"1.0"}}""")]
    [Arguments("""{"time":{"type":"string","value":"text"}}""")]
    [Arguments("""{"subject":{"type":"integer","value":42}}""")]
    [Arguments("""{"BadName":{"value":"text"}}""")]
    [Arguments("""{"valid":{"required":"true"}}""")]
    [Arguments("""{"valid":{"specurl":"bad uri"}}""")]
    [Arguments("""{"valid":42}""")]
    [Arguments("""{"id":{"value":""}}""")]
    [Arguments("""{"source":{"value":""}}""")]
    [Arguments("""{"subject":{"value":""}}""")]
    [Arguments("""{"dataschema":{"value":""}}""")]
    [Arguments("""{"valid":{"type":null}}""")]
    [Arguments("""{"valid":{"description":null}}""")]
    public async Task OpaqueCoreBoundariesDoNotWaiveDeclarationAndEnvelopeRules(string declarations)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"envelope":"CloudEvents/1.0","envelopemetadata":""" + declarations + "}"), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    [Test]
    public async Task InvalidTypedPatchPreservesTheStoredLiteralNullAndOutbox()
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            Definition(null, "application-properties", "nullable", "boolean", null).ToJsonString());
        var before = (await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m", """
            {"protocoloptions":{"application-properties":{"nullable":{"type":"boolean","value":"bad"}}}}
            """), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("AMQP/1.0", """{"header":{"priority":256}}""", """{"header":{"priority":255}}""")]
    [Arguments("AMQP/1.0", """{"header":{"ttl":-1}}""", """{"header":{"ttl":4294967295}}""")]
    [Arguments("AMQP/1.0", """{"header":{"delivery-count":4294967296}}""", """{"header":{"delivery-count":0}}""")]
    [Arguments("MQTT/3.1.1", """{"qos":3}""", """{"qos":2}""")]
    [Arguments("MQTT/5.0", """{"payload_format_indicator":2}""", """{"payload_format_indicator":1}""")]
    [Arguments("MQTT/5.0", """{"message_expiry_interval":-1}""", """{"message_expiry_interval":4294967295}""")]
    public async Task NativeProtocolIntegerRangesCannotBeExpandedByGenericCoreIntegers(
        string protocol, string invalid, string valid)
    {
        var engine = MessageEndpointRuntimeTests.CreateDomain(RegistryModelKind.Message);
        string Metadata(string options) => "{\"protocol\":\"" + protocol + "\",\"protocoloptions\":" + options + "}";
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", Metadata(invalid)), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var result = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", Metadata(valid));
        await Assert.That(result.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(result.Metadata!.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
    }

    [Test]
    public async Task CompletionPreservesOpaquePayloadSchemasInsteadOfTreatingThemAsDeclarations()
    {
        var input = RegistryJson.Parse("""
            {"dataschemaformat":"JsonSchema/draft-07","dataschema":{
              "type":"object","properties":{"example":{"type":"any","value":null,"required":"schema-specific"}}
            }}
            """);
        var completed = RegistryDomainRules.CompleteMessageMetadata(input);
        await Assert.That(completed.RootElement.GetProperty("dataschema").GetRawText())
            .IsEqualTo("""{"type":"object","properties":{"example":{"type":"any","value":null,"required":"schema-specific"}}}""");
    }

    [Test]
    public async Task CompletionEnforcesTheExpandedOutputByteBudgetAtTheExactBoundary()
    {
        var input = RegistryJson.Parse("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"time":{}}}""");
        const string expected = """{"envelope":"CloudEvents/1.0","envelopemetadata":{"time":{"type":"timestamp","required":false,"value":"0000-01-01T00:00:00Z"}}}""";
        var bytes = System.Text.Encoding.UTF8.GetByteCount(expected);
        await Assert.That(RegistryDomainRules.CompleteMessageMetadata(input, new() { MaxBytes = bytes }).RootElement.GetRawText())
            .IsEqualTo(expected);
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input, new() { MaxBytes = bytes - 1 }))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected the output limit to reject.");
        await Assert.That(error.Diagnostic.Code).IsEqualTo("byte_limit");
    }

    [Test]
    public async Task CompletionIsCancellableAndReturnsIndependentMetadata()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var input = RegistryJson.Parse("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"x":{"type":"any","value":true}}}""");
        await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input, cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        var result = RegistryDomainRules.CompleteMessageMetadata(input);
        await Assert.That(input.RootElement.GetProperty("envelopemetadata").GetProperty("x").TryGetProperty("required", out _)).IsFalse();
        await Assert.That(result.RootElement.GetProperty("envelopemetadata").GetProperty("x").GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(result.RootElement.GetProperty("envelopemetadata").GetProperty("x").GetProperty("value").GetBoolean()).IsTrue();
    }

    private static JsonObject Definition(string? envelope, string? section, string name, string type, JsonNode? value)
    {
        var declaration = new JsonObject { ["type"] = type, ["value"] = value };
        return envelope is not null
            ? new JsonObject { ["envelope"] = envelope, ["envelopemetadata"] = new JsonObject { [name] = declaration } }
            : new JsonObject
            {
                ["protocol"] = "AMQP/1.0",
                ["protocoloptions"] = new JsonObject { [section!] = new JsonObject { [name] = declaration } },
            };
    }
}
