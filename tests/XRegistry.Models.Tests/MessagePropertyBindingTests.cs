// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MessagePropertyBindingTests
{
    [Test]
    [Arguments("xid")]
    [Arguments("inline")]
    [Arguments("unknown-root")]
    public async Task RuntimeBindingNeverInventsAnAbsoluteSchemaUri(string source)
    {
        var metadata = JsonNode.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"type":{"value":"count"},"source":{"value":"urn:events"}},
             "dataschemaformat":"JsonSchema/draft-07"}
            """)!;
        if (source == "xid") { metadata["dataschemaxid"] = "/schemagroups/g/schemas/s"; }
        if (source == "inline") { metadata["dataschema"] = JsonNode.Parse("""{"type":"integer"}"""); }
        if (source == "unknown-root") { metadata["dataschemauri"] = "/schemagroups/g/schemas/s"; }
        var definition = await MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse(metadata.ToJsonString()),
            new Uri("https://registry.example/messages/m"), model: BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents),
            path: RegistryPath.Parse("/messagegroups/g/messages/m")));
        var bound = MessagePropertyBinding.Create(definition, RegistryJson.Parse("""{"/envelopemetadata/id":"42"}"""));
        await Assert.That(bound.Values.RootElement.TryGetProperty("/envelopemetadata/dataschema", out _)).IsFalse();
        await Assert.That(bound.Definition.Obligations.Any(item => item.Kind == "message_schema_uri")).IsTrue();
    }

    [Test]
    public async Task PublicationDoesNotAdmitAConsumerOrIgnoreCancellation()
    {
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["consumer"],"protocol":"HTTP","messages":{"m":{"protocol":"HTTP","protocoloptions":{"method":"GET"}}}}
            """));
        var selected = endpoint.SelectMessage("m");
        var definition = await MessageDefinitionMaterializer.MaterializeAsync(new(selected.Metadata, new Uri("https://example.org/m")));
        var properties = MessagePropertyBinding.Create(definition);
        var denied = await Assert.That(async () => await endpoint.ValidatePublicationAsync("m", properties,
            ReadOnlyMemory<byte>.Empty, null, (_, _, _) => throw new InvalidOperationException("Unexpected validation.")))
            .Throws<RegistryException>();
        await Assert.That(denied!.Diagnostic.Path).IsEqualTo("/usage");
        await Assert.That(async () => await endpoint.ValidatePublicationAsync("m", properties, ReadOnlyMemory<byte>.Empty,
            null, cancellationToken: new CancellationToken(true))).Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("MQTT/5.0", """{"topic_name":"devices/{id}","qos":2,"retain":false,"correlation_data_binary":"AQI="}""",
        "/protocoloptions/qos", "2", "1")]
    [Arguments("MQTT/3.1.1", """{"topic_name":"devices/{id}","retain":false}""", "/protocoloptions/retain", "false", "true")]
    [Arguments("KAFKA", """{"topic":"events","key_binary":"AQI=","partition":3}""", "/protocoloptions/key_binary", "\"AQI=\"", "\"AQM=\"")]
    [Arguments("AMQP/1.0", """{"header":{"priority":1,"ttl":200}}""", "/protocoloptions/header/ttl", "200", "201")]
    public async Task NativeProtocolFieldsCannotBeOmittedOrOverridden(string protocol, string options,
        string path, string expected, string bad)
    {
        var definition = await Materialize(new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = JsonNode.Parse(options)
        }.ToJsonString());
        var variables = RegistryJson.Parse("""{"id":"pump"}""");
        var created = MessagePropertyBinding.Create(definition, variables: variables);
        await Assert.That(created.Values.RootElement.GetProperty(path).GetRawText()).IsEqualTo(expected);
        var received = JsonNode.Parse(created.Values.RootElement.GetRawText())!.AsObject();
        foreach (var changed in new[] { false, true })
        {
            if (changed) { received[path] = JsonNode.Parse(bad); }
            else { received.Remove(path); }
            var error = await Assert.That(() => MessagePropertyBinding.Validate(definition,
                RegistryJson.Parse(received.ToJsonString()), variables)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Path).IsEqualTo(path);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EndpointPublicationRequiresTheSelectedDefinitionAndPositiveSchemaEvidence(bool referenced)
    {
        const string message = """
            {"protocol":"HTTP","protocoloptions":{"method":"POST"},"datacontenttype":"application/json",
             "dataschemaformat":"JsonSchema/draft-07","dataschema":{"type":"integer"}}
            """;
        var messages = new JsonObject { ["count"] = JsonNode.Parse(message), ["other"] = JsonNode.Parse(message) };
        var input = JsonNode.Parse("""{"usage":["producer"],"protocol":"HTTP"}""")!;
        var group = new JsonObject();
        if (referenced)
        {
            input["messagegroups"] = new JsonArray("/messagegroups/counters");
            group["/messagegroups/counters"] = new JsonObject { ["messages"] = messages };
        }
        else { input["messages"] = messages; }
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse(input.ToJsonString()),
            options: new() { MessageGroups = RegistryJson.Parse(group.ToJsonString()) });
        var candidate = endpoint.SelectMessage("count");
        var materialized = await MessageDefinitionMaterializer.MaterializeAsync(new(candidate.Metadata,
            new Uri("https://registry.example/messagegroups/counters/messages/count")));
        var binding = MessagePropertyBinding.Create(materialized);
        var calls = 0;
        ValueTask<bool> Verify(MessagePropertyBinding selected, ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls++;
            var schema = selected.Constraints.DataSchema;
            var payload = RegistryJson.Parse(bytes.Span).RootElement;
            return ValueTask.FromResult(schema.GetProperty("type").ValueEquals("integer") &&
                payload.ValueKind == JsonValueKind.Number && payload.TryGetInt32(out _));
        }
        var valid = "42"u8.ToArray();
        foreach (var id in new[] { "unknown", "other" })
        {
            var failure = await Assert.That(async () => await endpoint.ValidatePublicationAsync(id, binding, valid,
                "application/json", Verify)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo(id == "unknown" ? "message_not_found" : "invalid_attribute");
        }
        await Assert.That(async () => await endpoint.ValidatePublicationAsync("count", binding, valid, "application/json"))
            .Throws<RegistryException>();
        await Assert.That(async () => await endpoint.ValidatePublicationAsync("count", binding, valid, "text/plain", Verify))
            .Throws<RegistryException>();
        await Assert.That(calls).IsZero();
        var mismatch = await Assert.That(async () => await endpoint.ValidatePublicationAsync("count", binding,
            "false"u8.ToArray(), "application/json", Verify)).Throws<RegistryException>();
        await Assert.That(mismatch!.Diagnostic.Path).IsEqualTo("/dataschema");
        await endpoint.ValidatePublicationAsync("count", binding, valid, "APPLICATION/JSON", Verify);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    [Arguments(null, "temperature")]
    [Arguments("/messagegroups/external", "pressure")]
    [Arguments("", "vendor.temperature")]
    public async Task CloudEventTypeSelectsAnExactMessageOrAnExplicitHostMapping(string? group, string type)
    {
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","messagegroups":["/messagegroups/external"],
             "messages":{"temperature":{"envelope":"CloudEvents/1.0","envelopemetadata":{"type":{"value":"temperature"}}},
             "mapped":{"envelope":"CloudEvents/1.0","envelopemetadata":{"type":{"value":"vendor.temperature"}}}}}
            """), options: new()
        {
            MessageGroups = RegistryJson.Parse("""
                {"/messagegroups/external":{"messages":{"pressure":{"envelope":"CloudEvents/1.0",
                  "envelopemetadata":{"type":{"value":"pressure"}}}}}}
                """)
        });
        var id = type == "vendor.temperature" ? "mapped" : type;
        var message = endpoint.SelectMessage(id, group);
        var definition = await MessageDefinitionMaterializer.MaterializeAsync(new(message.Metadata, new Uri("https://registry.example/m")));
        var values = new JsonObject
        {
            ["/envelopemetadata/id"] = "event-1",
            ["/envelopemetadata/specversion"] = "1.0",
            ["/envelopemetadata/type"] = type,
            ["/envelopemetadata/source"] = "urn:device:one"
        };
        var bound = MessagePropertyBinding.Validate(definition, RegistryJson.Parse(values.ToJsonString()));
        await Assert.That(bound.Constraints.Envelope).IsEqualTo("CloudEvents/1.0");
        await Assert.That(message.GroupReference).IsEqualTo(group ?? "");
        await endpoint.ValidatePublicationAsync(id, bound, ReadOnlyMemory<byte>.Empty, null, groupReference: group);
        values["/envelopemetadata/type"] = type.ToUpperInvariant();
        var mismatch = await Assert.That(() => MessagePropertyBinding.Validate(definition,
            RegistryJson.Parse(values.ToJsonString()))).Throws<RegistryException>();
        await Assert.That(mismatch!.Diagnostic.Path).IsEqualTo("/envelopemetadata/type");
    }

    [Test]
    public async Task IncompleteInheritanceAndUnboundVariablesCannotCreateRuntimeProperties()
    {
        var missing = await Materialize("""{"basemessage":"https://registry.example/missing"}""");
        var incomplete = await Assert.That(() => MessagePropertyBinding.Create(missing)).Throws<RegistryException>();
        await Assert.That(incomplete!.Diagnostic.Path).IsEqualTo("/basemessage");
        var definition = await Materialize("""{"protocol":"HTTP","protocoloptions":{"path":"/{part}"}}""");
        foreach (var input in new[] { "{}", """{"part":null}""", """{"part":true}""" })
        {
            var rejected = await Assert.That(() => MessagePropertyBinding.Create(definition,
                variables: RegistryJson.Parse(input))).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Path).IsEqualTo("/protocoloptions/path");
        }
        var args = RegistryJson.Parse(new JsonObject { ["part"] = new string('/', 120) }.ToJsonString());
        var overflow = await Assert.That(() => MessagePropertyBinding.Create(definition, variables: args,
            limits: new() { MaxBytes = 250 })).Throws<RegistryException>();
        await Assert.That(overflow!.Diagnostic.Code).IsEqualTo("template_string_limit");
        await Assert.That(() => MessagePropertyBinding.Create(definition, cancellationToken: new CancellationToken(true)))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task PublicationRechecksTheReferencedGroupAfterResolvingTheBase()
    {
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["producer"],"messagegroups":["/messagegroups/events"]}
            """), options: new()
        {
            MessageGroups = RegistryJson.Parse("""
                {"/messagegroups/events":{"protocol":"HTTP","messages":{"m":{"basemessage":"https://registry.example/base"}}}}
                """)
        });
        var selected = endpoint.SelectMessage("m");
        var result = await MessageDefinitionMaterializer.MaterializeAsync(new(selected.Metadata, new Uri("https://registry.example/m")),
            (reference, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(new(
                RegistryJson.Parse("""{"protocol":"KAFKA","protocoloptions":{"topic":"counts"}}"""), reference.TargetUri))));
        var bound = MessagePropertyBinding.Create(result);
        var error = await Assert.That(async () => await endpoint.ValidatePublicationAsync("m", bound,
            ReadOnlyMemory<byte>.Empty, null)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocol");
    }

    [Test]
    public async Task MissingRequiredEventContentCannotBePublishedFromSchemaFormatAlone()
    {
        var definition = await Materialize("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"source":{"value":"urn:device"},
             "type":{"value":"count"},"datacontenttype":{"required":true}},"dataschemaformat":"JsonSchema/draft-07"}
            """);
        var missing = await Assert.That(() => MessagePropertyBinding.Create(definition,
            RegistryJson.Parse("""{"/envelopemetadata/id":"one"}"""))).Throws<RegistryException>();
        await Assert.That(missing!.Diagnostic.Path).IsEqualTo("/envelopemetadata/datacontenttype");
        var bound = MessagePropertyBinding.Create(definition,
            RegistryJson.Parse("""{"/envelopemetadata/id":"one","/envelopemetadata/datacontenttype":"application/json"}"""));
        await Assert.That(bound.Constraints.PayloadContentType).IsEqualTo("application/json");
    }

    [Test]
    [Arguments(70, true)]
    [Arguments(71, false)]
    public async Task MultipartBoundaryLengthIsInclusive(int length, bool valid)
    {
        var text = "multipart/mixed; boundary=" + new string('b', length);
        var input = RegistryJson.Parse(new JsonObject { ["datacontenttype"] = text }.ToJsonString());
        if (valid)
        {
            await Assert.That(RegistryDomainRules.CompleteMessageMetadata(input).RootElement.GetProperty("datacontenttype")
                .GetString()).IsEqualTo(text);
            return;
        }
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/datacontenttype");
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("KAFKA")]
    [Arguments("AMQP/1.0")]
    [Arguments("MQTT/5.0")]
    [Arguments("MQTT/3.1.1")]
    [Arguments("NATS")]
    public async Task StructuredEndpointChecksOuterMediaWithoutInferringEventDataType(string protocol)
    {
        var input = JsonNode.Parse("""
            {"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"},
             "messages":{"temperature":{"envelope":"CloudEvents/1.0","envelopemetadata":{"type":{"value":"temperature"},"source":{"value":"urn:device:1"}}}}}
            """)!;
        input["protocol"] = protocol;
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse(input.ToJsonString()));
        var selected = endpoint.SelectMessage("temperature");
        var definition = await MessageDefinitionMaterializer.MaterializeAsync(new(selected.Metadata, new Uri("https://registry.example/m")));
        var binding = MessagePropertyBinding.Create(definition, RegistryJson.Parse("""{"/envelopemetadata/id":"event-2"}"""),
            cloudEventsMode: "structured");
        await Assert.That(binding.Values.RootElement.TryGetProperty("/envelopemetadata/datacontenttype", out _)).IsFalse();
        foreach (var wrong in new string?[] { null, "application/json" })
        {
            var rejected = await Assert.That(async () => await endpoint.ValidatePublicationAsync("temperature",
                binding, ReadOnlyMemory<byte>.Empty, wrong)).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Path).IsEqualTo("/envelopeoptions/format");
        }
        await endpoint.ValidatePublicationAsync("temperature", binding, ReadOnlyMemory<byte>.Empty, "Application/CloudEvents+JSON");
    }

    [Test]
    [Arguments("binary", "application/json")]
    [Arguments("structured", null)]
    public async Task BindingSelectedModeControlsEventDataInference(string mode, string? expected)
    {
        var definition = await Materialize("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"type":{"value":"counter"},"source":{"value":"urn:source"}},
             "datacontenttype":"application/json","dataschemaformat":"JsonSchema/draft-07","dataschema":{"type":"integer"}}
            """);
        var bound = MessagePropertyBinding.Create(definition, RegistryJson.Parse("""{"/envelopemetadata/id":"new"}"""),
            cloudEventsMode: mode);
        await Assert.That(bound.Constraints.PayloadContentType).IsEqualTo(expected);
        await Assert.That(bound.Values.RootElement.TryGetProperty("/envelopemetadata/datacontenttype", out var type))
            .IsEqualTo(expected is not null);
        if (expected is not null) { await Assert.That(type.GetString()).IsEqualTo(expected); }
        await Assert.That(bound.Values.RootElement.TryGetProperty("/envelopemetadata/dataschema", out _)).IsFalse();
        await Assert.That(definition.Constraints.PayloadContentType).IsNull();
    }

    [Test]
    public async Task DeclaredEventTemplatesMustResolveAndAgreeWithThePayloadAndExactSchemaObject()
    {
        var definition = await Materialize("""
            {"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},"envelopemetadata":{
              "type":{"value":"created"},"source":{"value":"urn:device"},
              "datacontenttype":{"type":"stringtemplate","value":"{media}"},
              "dataschema":{"value":"https://registry.example/schema.json#/{object}"}},
             "datacontenttype":"application/json","dataschemaformat":"JsonSchema/draft-07",
             "dataschemauri":"../schema.json#/count"}
            """);
        var supplied = RegistryJson.Parse("""{"/envelopemetadata/id":"42"}""");
        foreach (var variables in new[]
        {
            """{"media":"application/json"}""",
            """{"media":"text/plain","object":"count"}""",
            """{"media":"application/json","object":"other"}"""
        })
        {
            var failure = await Assert.That(() => MessagePropertyBinding.Create(definition, supplied,
                RegistryJson.Parse(variables))).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo(variables.Contains("object", StringComparison.Ordinal)
                ? "invalid_attribute" : "undefined_template_variable");
        }
        var result = MessagePropertyBinding.Create(definition, supplied,
            RegistryJson.Parse("""{"media":"application/json","object":"count"}"""));
        await Assert.That(result.Values.RootElement.GetProperty("/envelopemetadata/dataschema").GetString())
            .IsEqualTo("https://registry.example/schema.json#/count");
        await Assert.That(result.Values.RootElement.GetProperty("/envelopemetadata/datacontenttype").GetString())
            .IsEqualTo("application/json");
    }

    [Test]
    [Arguments("application-properties")]
    [Arguments("message-annotations")]
    [Arguments("delivery-annotations")]
    [Arguments("footer")]
    public async Task CustomAmqpUriAndUrlLiteralsStayStringsInEveryMap(string section)
    {
        var declarations = JsonNode.Parse("""
            {"asset":{"type":"uri","value":"urn:example:pump"},
             "address":{"type":"url","value":"https://example.test/%7Easset#name"},
             "link":{"type":"uri","value":"https://EXAMPLE.test/%2f"}}
            """);
        var metadata = new JsonObject
        {
            ["protocol"] = "AMQP/1.0",
            ["protocoloptions"] = new JsonObject { [section] = declarations }
        };
        var result = MessagePropertyBinding.Create(await Materialize(metadata.ToJsonString()));
        var prefix = "/protocoloptions/" + section + "/";
        await Assert.That(result.Values.RootElement.GetProperty(prefix + "asset").GetString()).IsEqualTo("urn:example:pump");
        await Assert.That(result.Values.RootElement.GetProperty(prefix + "address").GetString()).IsEqualTo("https://example.test/%7Easset#name");
        await Assert.That(result.Values.RootElement.GetProperty(prefix + "link").GetString()).IsEqualTo("https://EXAMPLE.test/%2f");
    }

    [Test]
    [Arguments("multipart/mixed", false)]
    [Arguments("multipart/mixed; boundary=\"\"", false)]
    [Arguments("multipart/mixed; boundary=\"a b \"", false)]
    [Arguments("multipart/mixed; boundary=\"a@b\"", false)]
    [Arguments("multipart/mixed; boundary=a; BOUNDARY=b", false)]
    [Arguments("multipart/related; boundary=\"a:b c\"", true)]
    [Arguments("multipart/form-data; BOUNDARY=q", true)]
    [Arguments("application/json; profile=\"test\"", true)]
    public async Task MultipartDeclarationsRequireOneValidBoundary(string contentType, bool valid)
    {
        var metadata = RegistryJson.Parse(new JsonObject { ["datacontenttype"] = contentType }.ToJsonString());
        if (valid)
        {
            var result = RegistryDomainRules.CompleteMessageMetadata(metadata);
            await Assert.That(result.RootElement.GetProperty("datacontenttype").GetString()).IsEqualTo(contentType);
            return;
        }
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(metadata)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/datacontenttype");
    }

    [Test]
    public async Task SharedVariablesAndClockAreBoundOnceWithoutChangingAuthoredMetadata()
    {
        var definition = await Materialize("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{
              "type":{"value":"example.{literal}"},"source":{"value":"https://producer.example/{device}"},
              "subject":{"type":"stringtemplate","value":"{device}/{device}"}},
             "protocol":"HTTP","protocoloptions":{"path":"/devices/{device}",
             "headers":[{"name":"X-Device","value":"{device}"},{"name":"X-Time","type":"timestamp","value":"0000-01-01T00:00:00Z"}],
             "query":[{"name":"raw &%23#","value":"{device}"},{"name":"raw &%23#","value":"again"}]}}
            """);
        var original = definition.Metadata.RootElement.GetRawText();
        var variables = RegistryJson.Parse("""{"device":"a/b &c"}""");
        var clock = new FixedClock();
        var bound = MessagePropertyBinding.Create(definition, RegistryJson.Parse("""{"/envelopemetadata/id":"event-1"}"""),
            variables, clock);
        var values = bound.Values.RootElement;
        await Assert.That(values.GetProperty("/envelopemetadata/specversion").GetString()).IsEqualTo("1.0");
        await Assert.That(values.GetProperty("/envelopemetadata/type").GetString()).IsEqualTo("example.{literal}");
        await Assert.That(values.GetProperty("/envelopemetadata/source").GetString()).IsEqualTo("https://producer.example/a%2Fb%20%26c");
        await Assert.That(values.GetProperty("/envelopemetadata/subject").GetString()).IsEqualTo("a/b &c/a/b &c");
        await Assert.That(values.GetProperty("/protocoloptions/path").GetString()).IsEqualTo("/devices/a%2Fb%20%26c");
        await Assert.That(values.GetProperty("/protocoloptions/headers/0").GetString()).IsEqualTo("a/b &c");
        await Assert.That(values.GetProperty("/protocoloptions/headers/1").GetString()).IsEqualTo("2026-04-01T02:03:04Z");
        await Assert.That(values.GetProperty("/envelopemetadata/time").GetString()).IsEqualTo("2026-04-01T02:03:04Z");
        await Assert.That(clock.Reads).IsEqualTo(1);
        await Assert.That(bound.GetHttpQuery()).IsEqualTo("raw%20%26%2523%23=a%2Fb%20%26c&raw%20%26%2523%23=again");
        var received = JsonNode.Parse(values.GetRawText())!;
        received["/envelopemetadata/time"] = "2026-04-01T02:03:05Z";
        _ = MessagePropertyBinding.Validate(definition, RegistryJson.Parse(received.ToJsonString()), variables);
        received["/protocoloptions/headers/0"] = "another";
        var mismatch = await Assert.That(() => MessagePropertyBinding.Validate(definition,
            RegistryJson.Parse(received.ToJsonString()), variables)).Throws<RegistryException>();
        await Assert.That(mismatch!.Diagnostic.Path).IsEqualTo("/protocoloptions/headers/0");
        await Assert.That(definition.Metadata.RootElement.GetRawText()).IsEqualTo(original);
    }

    [Test]
    [Arguments("100", true)]
    [Arguments("204", true)]
    [Arguments("599", true)]
    [Arguments("099", false)]
    [Arguments("600", false)]
    [Arguments("200 OK", false)]
    [Arguments("2x0", false)]
    [Arguments("{other}", false)]
    public async Task RenderedHttpStatusMustBeAnActualResponseCode(string status, bool accepted)
    {
        var definition = await Materialize("""{"protocol":"HTTP","protocoloptions":{"status":"{code}"}}""");
        var variables = RegistryJson.Parse(new JsonObject { ["code"] = status }.ToJsonString());
        MessagePropertyBinding Create() => MessagePropertyBinding.Create(definition, variables: variables);
        if (accepted)
        {
            await Assert.That(Create().Constraints.ProtocolOptions.GetProperty("status").GetString()).IsEqualTo(status);
        }
        else
        {
            var failure = await Assert.That(Create).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/status");
        }
    }

    [Test]
    public async Task LiteralNullAndMissingValuesRemainDistinctFromOptionalOmission()
    {
        var definition = await Materialize("""
            {"protocol":"AMQP/1.0","protocoloptions":{"application-properties":{
              "a/b":{"value":null},"required":{"required":true},"literal":{"value":"fixed"},"optional":{}}}}
            """);
        const string required = "/protocoloptions/application-properties/required";
        const string literal = "/protocoloptions/application-properties/literal";
        const string nil = "/protocoloptions/application-properties/a~1b";
        var created = MessagePropertyBinding.Create(definition, RegistryJson.Parse(new JsonObject { [required] = "ok" }.ToJsonString()));
        var values = created.Values.RootElement;
        await Assert.That(values.GetProperty(nil).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(values.GetProperty(literal).GetString()).IsEqualTo("fixed");
        await Assert.That(values.TryGetProperty("/protocoloptions/application-properties/optional", out _)).IsFalse();
        _ = MessagePropertyBinding.Validate(definition, created.Values);
        foreach (var key in new[] { required, literal, nil })
        {
            var received = JsonNode.Parse(values.GetRawText())!.AsObject();
            received.Remove(key);
            var missing = await Assert.That(() => MessagePropertyBinding.Validate(definition,
                RegistryJson.Parse(received.ToJsonString()))).Throws<RegistryException>();
            await Assert.That(missing!.Diagnostic.Path).IsEqualTo(key);
            received[key] = key == required ? JsonValue.Create(42) : JsonValue.Create("wrong");
            var bad = await Assert.That(() => MessagePropertyBinding.Validate(definition,
                RegistryJson.Parse(received.ToJsonString()))).Throws<RegistryException>();
            await Assert.That(bad!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        }
    }

    [Test]
    [Arguments("ulong", "0")]
    [Arguments("ulong", "18446744073709551615")]
    [Arguments("uuid", "\"f346ce07-68a1-413d-826a-f167fe007206\"")]
    [Arguments("string", "\"generated-id\"")]
    [Arguments("binary", "\"AP8=\"")]
    public async Task CallerAssignedAmqpMessageIdRetainsItsNativeType(string type, string json)
    {
        var definition = await Materialize(new JsonObject
        {
            ["protocol"] = "AMQP/1.0",
            ["protocoloptions"] = new JsonObject
            {
                ["properties"] = new JsonObject { ["message-id"] = new JsonObject { ["type"] = type, ["required"] = true } }
            }
        }.ToJsonString());
        await Assert.That(() => MessagePropertyBinding.Create(definition)).Throws<RegistryException>();
        var result = MessagePropertyBinding.Create(definition, RegistryJson.Parse($$"""{"/protocoloptions/properties/message-id":{{json}}}"""));
        var id = result.GetAmqpMessageId();
        if (type == "ulong") { await Assert.That((ulong)id!).IsEqualTo(json == "0" ? 0UL : ulong.MaxValue); }
        else if (type == "binary") { await Assert.That(((byte[])id!).SequenceEqual(new byte[] { 0, 255 })).IsTrue(); }
        else if (type == "uuid") { await Assert.That((Guid)id!).IsEqualTo(Guid.Parse("f346ce07-68a1-413d-826a-f167fe007206")); }
        else { await Assert.That((string)id!).IsEqualTo("generated-id"); }
    }

    [Test]
    [Arguments("ulong", "-1")]
    [Arguments("ulong", "18446744073709551616")]
    [Arguments("binary", "\"AR==\"")]
    [Arguments("uuid", "\"invalid\"")]
    public async Task RuntimeAmqpMessageIdsRejectOverflowAndNoncanonicalValues(string type, string value)
    {
        var definition = await Materialize("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"message-id":{"type":""" +
            "\"" + type + "\"}}}}");
        var failure = await Assert.That(() => MessagePropertyBinding.Create(definition,
            RegistryJson.Parse($$"""{"/protocoloptions/properties/message-id":{{value}}}"""))).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/protocoloptions/properties/message-id/value");
    }

    [Test]
    [Arguments("binary", "AP8=")]
    [Arguments("string", "caller")]
    [Arguments("stringtemplate", "{user}")]
    public async Task AmqpUserIdIsAlwaysBinaryAndTemplatedMessageIdIsText(string type, string value)
    {
        var metadata = JsonNode.Parse("""
            {"protocol":"AMQP/1.0","protocoloptions":{"properties":{"message-id":{"type":"stringtemplate","value":"id-{user}"},"user-id":{}}}}
            """)!;
        metadata["protocoloptions"]!["properties"]!["user-id"] = new JsonObject { ["type"] = type, ["value"] = value };
        var binding = MessagePropertyBinding.Create(await Materialize(metadata.ToJsonString()),
            variables: RegistryJson.Parse("""{"user":"\u00e9"}"""));
        await Assert.That((string)binding.GetAmqpMessageId()!).IsEqualTo("id-\u00e9");
        var expected = type == "binary" ? new byte[] { 0, 255 } : Encoding.UTF8.GetBytes(type == "string" ? "caller" : "\u00e9");
        await Assert.That(binding.GetAmqpUserId()!.SequenceEqual(expected)).IsTrue();
    }

    private static ValueTask<MessageMaterializationResult> Materialize(string json) =>
        MessageDefinitionMaterializer.MaterializeAsync(new(RegistryJson.Parse(json), new Uri("https://registry.example/messages/item")));

    private sealed class FixedClock : TimeProvider
    {
        internal int Reads { get; private set; }
        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2026, 4, 1, 2, 3, 4, TimeSpan.Zero).AddSeconds(Reads++);
    }
}
