// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MessageMaterializationHeaderDeclarationsTests
{
    private static readonly Uri Location = new("https://registry.example/message");

    [Test]
    [Arguments("HTTP")]
    [Arguments("NATS")]
    [Arguments("KAFKA")]
    [Arguments("MQTT/5.0")]
    public async Task HeaderDomainDefaultsDoNotDependOnNestedModelDefaults(string protocol)
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(
            Metadata(Document(protocol, """{"name":"X-Test","value":"literal"}""")), Location, model: Model(protocol)));
        var header = Header(result.Metadata.RootElement, protocol);
        await Assert.That(header.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(header.GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(header.GetProperty("value").GetString()).IsEqualTo("literal");
        await Assert.That(header.GetProperty("name").GetString()).IsEqualTo("X-Test");
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("NATS")]
    [Arguments("KAFKA")]
    [Arguments("MQTT/5.0")]
    public async Task CallerModelDefaultsDoNotReplaceTheHeaderDomainDefaults(string protocol)
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(
            Metadata(Document(protocol, """{"name":"X-Test","value":"urn:example:literal"}""")), Location,
            model: Model(protocol, typeDefault: "uri", requiredDefault: true)));
        var header = Header(result.Metadata.RootElement, protocol);
        await Assert.That(header.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(header.GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(header.GetProperty("value").GetString()).IsEqualTo("urn:example:literal");
    }

    [Test]
    [Arguments("HTTP", "string")]
    [Arguments("HTTP", "any")]
    [Arguments("NATS", "string")]
    [Arguments("NATS", "any")]
    [Arguments("MQTT/5.0", "string")]
    [Arguments("MQTT/5.0", "any")]
    [Arguments("KAFKA", "string")]
    public async Task ModeledHeadersCannotDropAnInvalidLiteralNull(string protocol, string type)
    {
        var declaration = new JsonObject { ["name"] = "X-Test", ["type"] = type, ["value"] = null };
        var error = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(new(
            Metadata(Document(protocol, declaration.ToJsonString())), Location,
            model: Model(protocol, typeDefault: "string", requiredDefault: false)))).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo(HeaderPath(protocol) + "/value");
    }

    [Test]
    public async Task KafkaAnyHeaderKeepsALiteralNullAndAnAbsentValue()
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"protocol":"KAFKA","protocoloptions":{"headers":{
              "example":{"name":"X-Test","type":"any","value":null},
              "other":{"name":"X-Other","type":"any"}}}}
            """), Location, model: Model("KAFKA", typeDefault: "string", requiredDefault: false));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);

        var headers = result.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("headers");
        await Assert.That(headers.GetProperty("example").TryGetProperty("value", out var value)).IsTrue();
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(headers.GetProperty("example").GetProperty("type").GetString()).IsEqualTo("any");
        await Assert.That(headers.GetProperty("other").TryGetProperty("value", out _)).IsFalse();
        await Assert.That(result.PropertySources["/protocoloptions/headers/example/value"]).IsEqualTo(definition);
    }

    [Test]
    public async Task InheritedKafkaLiteralNullSurvivesAChildOverlayWithoutAValue()
    {
        var model = Model("KAFKA", typeDefault: "string", requiredDefault: false);
        var baseline = new MessageDefinition(Metadata(Document("KAFKA", """{"name":"X-Test","type":"any","value":null}""")),
            new Uri("https://base.example/message"), model: model);
        var authored = Document("KAFKA", """{"description":"child"}""");
        authored["basemessage"] = baseline.Location.AbsoluteUri;

        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            new(Metadata(authored), new Uri("https://derived.example/message"), model: model),
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));

        var header = Header(result.Metadata.RootElement, "KAFKA");
        await Assert.That(header.TryGetProperty("value", out var value)).IsTrue();
        await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(header.GetProperty("description").GetString()).IsEqualTo("child");
        await Assert.That(result.PropertySources["/protocoloptions/headers/example/value"].Location.AbsoluteUri)
            .IsEqualTo("https://base.example/message");
        await Assert.That(result.PropertySources["/protocoloptions/headers/example/description"].Location.AbsoluteUri)
            .IsEqualTo("https://derived.example/message");
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("NATS")]
    [Arguments("KAFKA")]
    [Arguments("MQTT/5.0")]
    public async Task NullHeaderContainersAreRejectedInsteadOfDropped(string protocol)
    {
        var document = new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject { [Field(protocol)] = null }
        };
        var error = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
            new(Metadata(document), Location))).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocoloptions/" + Field(protocol));
    }

    [Test]
    public async Task HeaderCompletionFollowsTheProtocolSelectorIgnoringCase()
    {
        var document = Document("HTTP", """{"name":"X-Test","value":"urn:example:literal"}""");
        document["protocol"] = "http";

        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(Metadata(document), Location,
            model: Model("HTTP", typeDefault: "uri", requiredDefault: true)));

        await Assert.That(result.Metadata.RootElement.GetProperty("protocol").GetString()).IsEqualTo("http");
        var header = Header(result.Metadata.RootElement, "HTTP");
        await Assert.That(header.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(header.GetProperty("required").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task HeaderCompletionFollowsTheModelDefaultProtocol()
    {
        var document = Document("HTTP", """{"name":"X-Test","value":"urn:example:literal"}""");
        document.Remove("protocol");

        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(Metadata(document), Location,
            model: Model("HTTP", typeDefault: "uri", requiredDefault: true, protocolDefault: "HTTP")));

        await Assert.That(result.Metadata.RootElement.GetProperty("protocol").GetString()).IsEqualTo("HTTP");
        var header = Header(result.Metadata.RootElement, "HTTP");
        await Assert.That(header.GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(header.GetProperty("required").GetBoolean()).IsFalse();
    }

    private static string Field(string protocol) => protocol == "MQTT/5.0" ? "user_properties" : "headers";

    private static string HeaderPath(string protocol) =>
        "/protocoloptions/" + Field(protocol) + (protocol == "KAFKA" ? "/example" : "/0");

    private static JsonObject Document(string protocol, string declaration)
    {
        var item = JsonNode.Parse(declaration);
        var headers = protocol == "KAFKA" ? (JsonNode)new JsonObject { ["example"] = item } : new JsonArray(item);
        return new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject { [Field(protocol)] = headers }
        };
    }

    private static RegistryJson Metadata(JsonObject document) => RegistryJson.Parse(document.ToJsonString());

    private static JsonElement Header(JsonElement metadata, string protocol)
    {
        var headers = metadata.GetProperty("protocoloptions").GetProperty(Field(protocol));
        return protocol == "KAFKA" ? headers.GetProperty("example") : headers[0];
    }

    // Models the header members, with optional caller defaults, so the tests can tell domain completion from model completion.
    private static RegistryModel Model(string protocol, string? typeDefault = null, bool? requiredDefault = null,
        string? protocolDefault = null)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var source = JsonNode.Parse(packaged.RootElement.GetRawText())!.AsObject();
        var attributes = source["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!;
        var type = new JsonObject { ["type"] = "string", ["required"] = true };
        var required = new JsonObject { ["type"] = "boolean", ["required"] = true };
        if (typeDefault is not null)
        {
            type["default"] = typeDefault;
        }
        if (requiredDefault is { } value)
        {
            required["default"] = value;
        }
        var options = attributes["protocol"]!["ifvalues"]![protocol]!["siblingattributes"]!["protocoloptions"]!["attributes"]!;
        options[Field(protocol)]!["item"] = new JsonObject
        {
            ["type"] = "object",
            ["attributes"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["type"] = type,
                ["required"] = required,
                ["value"] = new JsonObject { ["type"] = "any" },
                ["description"] = new JsonObject { ["type"] = "string" },
                ["specurl"] = new JsonObject { ["type"] = "uri" }
            }
        };
        if (protocolDefault is not null)
        {
            attributes["protocol"]!["required"] = true;
            attributes["protocol"]!["default"] = protocolDefault;
        }
        return RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()));
    }
}
