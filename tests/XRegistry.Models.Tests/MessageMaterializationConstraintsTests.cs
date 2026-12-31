// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MessageMaterializationConstraintsTests
{
    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    [Arguments("hTtP")]
    public async Task HttpSelectorsDeriveRepresentationAndPayloadTypesFromTheFirstValuedContentTypeHeader(string protocol)
    {
        var metadata = RegistryJson.Parse($$$"""
            {"protocol":"{{{protocol}}}","protocoloptions":{"headers":[
             {"name":"Content-Type"},{"name":"content-type","value":"application/json"}]}}
            """);
        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            new(metadata, new Uri("https://registry.example/message"),
                model: BuiltInRegistryModels.Compile(RegistryModelKind.Message)));
        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Constraints.Protocol).IsEqualTo(protocol);
        await Assert.That(result.Constraints.BindingKind).IsEqualTo(MessageDefinitionBindingKind.ExplicitProtocol);
        await Assert.That(result.Constraints.RepresentationContentType).IsEqualTo("application/json");
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        var headers = result.Constraints.ProtocolOptions.GetProperty("headers");
        await Assert.That(headers.GetArrayLength()).IsEqualTo(2);
        await Assert.That(headers[0].TryGetProperty("value", out _)).IsFalse();
        await Assert.That(headers[1].GetProperty("value").GetString()).IsEqualTo("application/json");
    }

    [Test]
    [Arguments("HTTP/1.1")]
    [Arguments("hTtP/2")]
    [Arguments("HTTP/3")]
    public async Task VersionedHttpSelectorsCannotBypassTheHttpContract(string protocol)
    {
        var metadata = RegistryJson.Parse($$$"""
            {"protocol":"{{{protocol}}}","protocoloptions":{"method":"two words","status":"999",
             "headers":[{"name":"Content-Type","value":"application/json"}]}}
            """);
        var error = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(
            new(metadata, new Uri("https://registry.example/message"), model: HttpSelectorRuntimeModel()))).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocol");
    }

    [Test]
    [Arguments("""{"dataschemaformat":"JSONSchema/draft-07","dataschema":{}}""",
        """{"dataschemauri":"https://schema.example/new"}""", "/dataschemauri")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"method":"POST"}}""",
        """{"protocoloptions":{"status":"200"}}""", "/protocoloptions/status")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"key":"key"}}""",
        """{"protocoloptions":{"key_binary":"a2V5"}}""", "/protocoloptions/key_binary")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"text/plain"}]}}""",
        """{"datacontenttype":"application/json"}""", "/protocoloptions/headers/0/value")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"datacontenttype":{"value":"text/plain"}},"envelopeoptions":{"mode":"binary"}}""",
        """{"datacontenttype":"application/json"}""", "/envelopemetadata/datacontenttype/value")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"dataschema":{"value":"https://schema.example/old"}}}""",
        """{"dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schema.example/new"}""", "/envelopemetadata/dataschema/value")]
    public async Task CompositionRejectsContradictoryInheritedConstraints(string baseline, string overlay, string path)
    {
        var exception = await Assert.That(async () => await Compose(baseline, overlay)).Throws<RegistryException>();
        await Assert.That(exception!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(exception.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("/messagegroups/g/messages/m")]
    [Arguments("/endpoints/e/messages/m")]
    public async Task EffectiveSelectorMustRespectTheOwningGroupOrEndpoint(string path)
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""{"basemessage":"https://base.example/m"}"""),
            new Uri("https://registry.example" + path), model: BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents),
            path: RegistryPath.Parse(path), groupMetadata: RegistryJson.Parse("""{"protocol":"HTTP"}"""));
        var error = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(definition,
            (request, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(
                new(RegistryJson.Parse("""{"protocol":"NATS","protocoloptions":{}}"""), request.TargetUri))))).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocol");
    }

    [Test]
    public async Task SelectorChangesDiscardOnlyTheirOwnInheritedDeclarations()
    {
        var result = await Compose("""
            {"protocol":"HTTP","protocoloptions":{"method":"GET","headers":[{"name":"X-Test"}]},
             "envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"required":true,"value":"base"}},
             "envelopeoptions":{"mode":"structured"}}
            """, """
            {"protocol":"NATS","protocoloptions":{"subject":"orders"},"envelope":"cloudevents/1.0",
             "envelopemetadata":{"subject":{"required":false}}}
            """);
        await Assert.That(result.Constraints.ProtocolOptions.GetRawText()).IsEqualTo("""{"subject":"orders"}""");
        var subject = result.Constraints.EnvelopeMetadata.GetProperty("subject");
        await Assert.That(subject.GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(subject.GetProperty("value").GetString()).IsEqualTo("base");
        await Assert.That(result.Metadata.RootElement.GetProperty("envelopeoptions").GetProperty("mode").GetString()).IsEqualTo("structured");
        await Assert.That(result.PropertySources.ContainsKey("/protocoloptions/method")).IsFalse();

        var switched = await Compose("""
            {"protocol":"HTTP","protocoloptions":{"method":"GET","headers":[{"name":"X-Test"}]},
             "envelope":"Other/1","envelopemetadata":{"old":true},"envelopeoptions":{"old":true}}
            """, """
            {"protocol":"http","protocoloptions":{"headers":[]},"envelope":"CloudEvents/1.0","envelopemetadata":{}}
            """);
        await Assert.That(switched.Constraints.ProtocolOptions.GetProperty("method").GetString()).IsEqualTo("GET");
        await Assert.That(switched.Constraints.ProtocolOptions.GetProperty("headers").GetArrayLength()).IsEqualTo(0);
        await Assert.That(switched.Constraints.EnvelopeMetadata.TryGetProperty("old", out _)).IsFalse();
        await Assert.That(switched.Metadata.RootElement.TryGetProperty("envelopeoptions", out _)).IsFalse();
    }

    [Test]
    [Arguments("")]
    [Arguments("/schemagroups/g/schemas/event#Message")]
    public async Task UnknownRegistryBaseAndEmptyReferencesDoNotSupplySchemaUris(string locator)
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse($$$"""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},
             "dataschemaformat":"Custom/1","dataschemauri":"{{{locator}}}"}
            """), new Uri("https://registry.example/event")));
        await Assert.That(result.Constraints.EnvelopeMetadata.TryGetProperty("dataschema", out _)).IsFalse();
        await Assert.That(result.Obligations.Any(static o => o.Kind == "message_schema_uri")).IsTrue();
    }

    [Test]
    [Arguments("Message", true)]
    [Arguments("Different", false)]
    public async Task SchemaAgreementIncludesTheObjectFragmentAfterResolution(string fragment, bool matches)
    {
        var definition = new MessageDefinition(RegistryJson.Parse($$$"""
            {"envelope":"CloudEvents/1.0",
             "envelopemetadata":{"dataschema":{"value":"https://REGISTRY.example/root/schemas/s#{{{fragment}}}"}},
             "dataschemaformat":"Protobuf/3","dataschemauri":"/schemas/s#Message"}
            """), new Uri("https://registry.example/root/messages/m"), new Uri("https://registry.example/root"));
        if (matches)
        {
            var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);
            await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("dataschema").GetProperty("value").GetString())
                .IsEqualTo("https://REGISTRY.example/root/schemas/s#Message");
            return;
        }
        var failure = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(definition))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/envelopemetadata/dataschema/value");
    }

    [Test]
    public async Task UnresolvedTemplatesDoNotFallBackToOtherDeclarations()
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},
             "envelopemetadata":{"dataschema":{"value":"https://schema.example/{id}"},
               "datacontenttype":{"type":"stringtemplate","value":"{mime}"}},
             "datacontenttype":"application/json","dataschemaformat":"Custom/1","dataschemauri":"https://schema.example/event"}
            """), new Uri("https://registry.example/event")));
        await Assert.That(result.Constraints.PayloadContentType).IsNull();
        await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("dataschema").GetProperty("value").GetString())
            .IsEqualTo("https://schema.example/{id}");
        await Assert.That(result.Obligations.Any(static o => o.Kind == "message_schema_uri")).IsTrue();
        await Assert.That(result.Obligations.Any(static o => o.Kind == "message_payload_content_type")).IsTrue();
    }

    [Test]
    [Arguments("{}", "0000-01-01T00:00:00Z")]
    [Arguments("""{"value":"2030-01-02T03:04:05Z"}""", "2030-01-02T03:04:05Z")]
    public async Task PropertyDefaultsApplyAfterTheCompleteBaseOverlay(string time, string expectedTime)
    {
        var result = await Compose("""
            {"envelope":"CloudEvents/1.0",
             "envelopemetadata":{"subject":{"type":"uri","required":true,"value":"urn:base"}},
             "protocol":"HTTP","protocoloptions":{"headers":[{"name":"X-Trace","value":"trace"}]}}
            """, $$$"""
            {"envelopemetadata":{"subject":{"value":"urn:child"},"extension":{"value":"kept"},"time":{{{time}}}}}
            """);
        var envelope = result.Metadata.RootElement.GetProperty("envelopemetadata");
        await Assert.That(envelope.GetProperty("subject").GetProperty("type").GetString()).IsEqualTo("uri");
        await Assert.That(envelope.GetProperty("subject").GetProperty("required").GetBoolean()).IsTrue();
        await Assert.That(envelope.GetProperty("subject").GetProperty("value").GetString()).IsEqualTo("urn:child");
        await Assert.That(envelope.GetProperty("extension").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(envelope.GetProperty("extension").GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(envelope.GetProperty("time").GetProperty("value").GetString()).IsEqualTo(expectedTime);
        await Assert.That(result.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("headers")[0]
            .GetProperty("required").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments("{}", MessageDefinitionBindingKind.Unspecified)]
    [Arguments("""{"dataschemaformat":"JSONSchema/draft-07","dataschema":{"type":"object"}}""", MessageDefinitionBindingKind.Unspecified)]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{}}""", MessageDefinitionBindingKind.EnvelopeDefined)]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{}}""", MessageDefinitionBindingKind.ExplicitProtocol)]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{},"protocol":"AMQP/1.0","protocoloptions":{}}""", MessageDefinitionBindingKind.ExplicitProtocol)]
    public async Task BindingPrecedenceDoesNotInventAnImplicitConcreteProtocol(string json, MessageDefinitionBindingKind expected)
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(
            new(RegistryJson.Parse(json), new Uri("https://registry.example/messages/message")));
        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Constraints.BindingKind).IsEqualTo(expected);
        if (expected != MessageDefinitionBindingKind.ExplicitProtocol)
        {
            await Assert.That(result.Constraints.Protocol).IsNull();
        }
    }

    [Test]
    public async Task StructuredEnvelopeKeepsPayloadAndWireContentTypesDistinct()
    {
        var result = await Compose("""
            {"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"},
             "envelopemetadata":{"datacontenttype":{"value":"application/json"}},
             "dataschemaformat":"JSONSchema/draft-07","dataschema":{"type":"object"}}
            """, """
            {"datacontenttype":"application/cloudevents+json","protocol":"HTTP",
             "protocoloptions":{"headers":[{"name":"Content-Type","value":"application/cloudevents+json"}]}}
            """);
        await Assert.That(result.Constraints.RepresentationContentType).IsEqualTo("application/cloudevents+json");
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        await Assert.That(result.Constraints.BindingKind).IsEqualTo(MessageDefinitionBindingKind.ExplicitProtocol);
    }

    [Test]
    public async Task OpaqueSchemaAndExtensionValuesAreNotInterpretedAsDeclarations()
    {
        var input = RegistryJson.Parse("""
            {"dataschemaformat":"JSONSchema/draft-07",
             "dataschema":{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","properties":{"basemessage":{"default":"https://do-not-read.example"},
               "envelope":{"default":"not/an-envelope"}},"const":{"value":null,"number":18446744073709551617}},
             "extension":{"protocol":"HTTP","protocoloptions":{"method":"BAD METHOD"},"value":1.234567890123456789e-20}}
            """);
        var calls = 0;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(input, new Uri("https://registry.example/message"),
                model: MessageMaterializationTests.ExtensionModel()),
            (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("Opaque data must not become a source reference.");
            });
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.RootElement.GetProperty("dataschema").GetRawText()),
            JsonNode.Parse(input.RootElement.GetProperty("dataschema").GetRawText()))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Metadata.RootElement.GetProperty("extension").GetRawText()),
            JsonNode.Parse(input.RootElement.GetProperty("extension").GetRawText()))).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("dataschema").GetProperty("const").GetProperty("number").GetRawText())
            .IsEqualTo("18446744073709551617");
        await Assert.That(result.Metadata.RootElement.GetProperty("extension").GetProperty("value").GetRawText())
            .IsEqualTo("1.234567890123456789e-20");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    public async Task InheritedReferencesRetainTheirDeclaringRegistryAndBaseUriContext()
    {
        var baseline = new MessageDefinition(RegistryJson.Parse("""
            {"dataschemaformat":"JSONSchema/draft-07","dataschemauri":"schemas/event.json",
             "extension":{"specurl":"specs/base"}}
            """), new Uri("https://base.example/registry/messages/base"), new Uri("https://base.example/registry"));
        var original = new MessageDefinition(RegistryJson.Parse("""
            {"basemessage":"https://base.example/registry/messages/base",
             "extension":{"child":"local"}}
            """), new Uri("https://child.example/registry/messages/child"), new Uri("https://child.example/registry"),
            MessageMaterializationTests.ExtensionModel());
        var result = await MessageDefinitionMaterializer.MaterializeAsync(original,
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));
        await Assert.That(result.PropertySources["/dataschemauri"].Location.AbsoluteUri)
            .IsEqualTo("https://base.example/registry/messages/base");
        await Assert.That(result.PropertySources["/dataschemauri"].RegistryRoot!.AbsoluteUri)
            .IsEqualTo("https://base.example/registry");
        await Assert.That(result.PropertySources["/extension/specurl"].Location.AbsoluteUri)
            .IsEqualTo("https://base.example/registry/messages/base");
        await Assert.That(result.PropertySources["/extension/child"].Location.AbsoluteUri)
            .IsEqualTo("https://child.example/registry/messages/child");
        await Assert.That(result.Constraints.DataSchemaUri).IsEqualTo("schemas/event.json");
        await Assert.That(result.Original.Location.AbsoluteUri).IsEqualTo("https://child.example/registry/messages/child");
    }

    [Test]
    public async Task BinaryEventExampleKeepsRequiredTimeAndInfersPayloadAttributes()
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"time":{"required":true}},
             "envelopeoptions":{"mode":"binary"},"datacontenttype":"application/json",
             "dataschemaformat":"JsonSchema/draft-07","dataschemauri":"https://example.com/schemas/com.example.myevent.json"}
            """), new Uri("https://registry.example/message")));
        var attributes = result.Constraints.EnvelopeMetadata;
        foreach (var name in new[] { "id", "type", "time" })
        {
            await Assert.That(attributes.GetProperty(name).GetProperty("required").GetBoolean()).IsTrue();
        }
        await Assert.That(attributes.GetProperty("id").TryGetProperty("value", out _)).IsFalse();
        await Assert.That(attributes.GetProperty("type").GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(attributes.GetProperty("datacontenttype").GetProperty("value").GetString()).IsEqualTo("application/json");
        await Assert.That(attributes.GetProperty("dataschema").GetProperty("value").GetString())
            .IsEqualTo("https://example.com/schemas/com.example.myevent.json");
    }

    [Test]
    public async Task ImpliedCloudEventsRequirementsAndPayloadReferencesBecomeExplicitConstraints()
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},"envelopeoptions":{"mode":"binary"},
             "datacontenttype":"application/json","dataschemaformat":"JsonSchema/draft-07","dataschemauri":"https://schema.example/event"}
            """), new Uri("https://registry.example/message")));
        var expected = JsonNode.Parse("""
            {"specversion":{"type":"string","required":true,"value":"1.0"},
             "id":{"type":"string","required":true},"type":{"type":"string","required":true},
             "source":{"type":"uritemplate","required":true},
             "time":{"type":"timestamp","required":false,"value":"0000-01-01T00:00:00Z"},
             "dataschema":{"value":"https://schema.example/event","type":"uritemplate","required":false},
             "datacontenttype":{"value":"application/json","type":"string","required":false}}
            """);
        await Assert.That(JsonNode.DeepEquals(JsonNode.Parse(result.Constraints.EnvelopeMetadata.GetRawText()), expected)).IsTrue();
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        await Assert.That(result.Constraints.RepresentationContentType).IsEqualTo("application/json");
        await Assert.That(result.PropertySources["/envelopemetadata/dataschema/value"].Location.AbsoluteUri)
            .IsEqualTo("https://registry.example/message");
    }

    [Test]
    public async Task StructuredFormatAndSchemaFormatDoNotSupplyAnEventDataType()
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},
             "envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"},
             "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schema.example/event"}
            """), new Uri("https://registry.example/message")));
        await Assert.That(result.Constraints.RepresentationContentType).IsEqualTo("application/cloudevents+json");
        await Assert.That(result.Constraints.PayloadContentType).IsNull();
        await Assert.That(result.Constraints.EnvelopeMetadata.TryGetProperty("datacontenttype", out _)).IsFalse();
    }

    [Test]
    public async Task InlineSchemaInferenceNeverInventsAnAcquisitionUri()
    {
        var calls = 0;
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},
             "dataschemaformat":"JSONSchema/draft-07","dataschema":{"type":"object"}}
            """), new Uri("https://registry.example/message")), (_, _) =>
        {
            calls++;
            throw new InvalidOperationException("An inline schema does not authorize a metadata read.");
        });
        await Assert.That(result.Constraints.EnvelopeMetadata.TryGetProperty("dataschema", out _)).IsFalse();
        await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "message_schema_uri")).IsTrue();
        await Assert.That(result.Constraints.DataSchema.GetProperty("type").GetString()).IsEqualTo("object");
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("Custom/1")]
    [Arguments("JSONSchema/draft-07")]
    public async Task ARequiredEventDataTypeCannotBeSuppliedByTheSchemaFormat(string format)
    {
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse($$$"""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"datacontenttype":{"required":true}},
             "dataschemaformat":"{{{format}}}","dataschemauri":"urn:example:schema"}
            """), new Uri("https://registry.example/message")));
        await Assert.That(result.Constraints.PayloadContentType).IsNull();
        await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "message_payload_content_type")).IsTrue();
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("NATS")]
    [Arguments("KAFKA")]
    public async Task AHeaderWithoutAValueDoesNotHideALaterContentTypeConstraint(string protocol)
    {
        var metadata = RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = JsonNode.Parse("""
                {"headers":[{"name":"Content-Type"},{"name":"content-type","value":"application/json"}]}
                """)
        }.ToJsonString());
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(metadata, new Uri("https://registry.example/message")));
        await Assert.That(result.Constraints.RepresentationContentType).IsEqualTo("application/json");
        await Assert.That(result.Constraints.ProtocolOptions.GetProperty("headers").GetArrayLength()).IsEqualTo(2);
    }

    private static RegistryModel HttpSelectorRuntimeModel()
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var source = JsonNode.Parse(packaged.RootElement.GetRawText())!;
        var branches = source["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!
            ["protocol"]!["ifvalues"]!.AsObject();
        foreach (var protocol in new[] { "HTTP/1.1", "HTTP/2", "HTTP/3" })
        {
            // The custom model admits the same shapes without selecting the HTTP contract.
            branches[protocol] = branches["HTTP"]!.DeepClone();
        }
        return RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()));
    }

    private static ValueTask<MessageMaterializationResult> Compose(string baseline, string overlay)
    {
        var authored = JsonNode.Parse(overlay)!.AsObject();
        authored["basemessage"] = "https://base.example/message";
        return MessageDefinitionMaterializer.MaterializeAsync(
            new(RegistryJson.Parse(authored.ToJsonString()), new Uri("https://derived.example/message")),
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(
                new(RegistryJson.Parse(baseline), new Uri("https://base.example/message")))));
    }
}
