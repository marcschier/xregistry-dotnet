// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MessageEndpointRuntimeRulesTests
{
    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    public async Task HttpSelectorsPreserveRequestOptionsAndCompleteHeaderDeclarations(string protocol)
    {
        var metadata = RegistryJson.Parse($$$"""
            {"protocol":"{{{protocol}}}","protocoloptions":{"method":"POST","path":"/orders/{device}",
             "query":[{"name":"q","value":""},{"name":"a~/b","value":"orders/{device}","required":true}],
             "headers":[{"name":"X-Json","value":"{\"count\":1}"},{"name":"x-json","required":true,"value":"second"}]}}
            """);
        var completed = RegistryDomainRules.CompleteMessageMetadata(metadata);
        await Assert.That(completed.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
        var options = completed.RootElement.GetProperty("protocoloptions");
        await Assert.That(options.GetProperty("method").GetString()).IsEqualTo("POST");
        await Assert.That(options.GetProperty("path").GetString()).IsEqualTo("/orders/{device}");
        var query = options.GetProperty("query");
        await Assert.That(query.GetArrayLength()).IsEqualTo(2);
        await Assert.That(query[0].GetProperty("name").GetString()).IsEqualTo("q");
        await Assert.That(query[0].GetProperty("value").GetString()).IsEqualTo("");
        await Assert.That(query[0].GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(query[1].GetProperty("name").GetString()).IsEqualTo("a~/b");
        await Assert.That(query[1].GetProperty("value").GetString()).IsEqualTo("orders/{device}");
        await Assert.That(query[1].GetProperty("required").GetBoolean()).IsTrue();
        await Assert.That(metadata.RootElement.GetProperty("protocoloptions").GetProperty("query")[0]
            .TryGetProperty("required", out _)).IsFalse();
        var headers = options.GetProperty("headers");
        await Assert.That(headers.GetArrayLength()).IsEqualTo(2);
        await Assert.That(headers[0].GetProperty("type").GetString()).IsEqualTo("string");
        await Assert.That(headers[0].GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(headers[0].GetProperty("value").GetString()).IsEqualTo("""{"count":1}""");
        await Assert.That(headers[1].GetProperty("name").GetString()).IsEqualTo("x-json");
        await Assert.That(headers[1].GetProperty("required").GetBoolean()).IsTrue();
        await Assert.That(headers[1].GetProperty("value").GetString()).IsEqualTo("second");
        await Assert.That(metadata.RootElement.GetProperty("protocoloptions").GetProperty("headers")[0]
            .TryGetProperty("type", out _)).IsFalse();
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    public async Task HttpSelectorsRejectInvalidOptionsAtExactPaths(string protocol)
    {
        (string Options, string Path)[] cases =
        [
            ("""{"query":{"q":"x"}}""", "/protocoloptions/query"),
            ("""{"query":[{"name":"a~/b","value":false}]}""", "/protocoloptions/query/0/value"),
            ("""{"query":[null]}""", "/protocoloptions/query/0"),
            ("""{"query":[{"name":"q","value":"{+device}"}]}""", "/protocoloptions/query/0/value"),
            ("""{"method":"POST","status":"200"}""", "/protocoloptions/status"),
            ("""{"status":"099"}""", "/protocoloptions/status"),
            ("""{"status":"000"}""", "/protocoloptions/status"),
            ("""{"status":"600"}""", "/protocoloptions/status"),
            ("""{"status":"700"}""", "/protocoloptions/status"),
            ("""{"status":""}""", "/protocoloptions/status"),
            ("""{"status":"20"}""", "/protocoloptions/status"),
            ("""{"status":"2000"}""", "/protocoloptions/status"),
            ("""{"status":"2a0"}""", "/protocoloptions/status"),
            ("""{"status":"{+status}"}""", "/protocoloptions/status"),
            ("""{"status":200}""", "/protocoloptions/status"),
            ("""{"method":"two words"}""", "/protocoloptions/method"),
            ("""{"path":false}""", "/protocoloptions/path"),
            ("""{"path":"/orders/{device*}"}""", "/protocoloptions/path"),
            ("""{"headers":{}}""", "/protocoloptions/headers"),
            ("""{"headers":[{"value":"missing name"}]}""", "/protocoloptions/headers/0/name"),
            ("""{"headers":[{"name":"bad name","value":"x"}]}""", "/protocoloptions/headers/0/name"),
            ("""{"headers":[{"name":"X-A","type":"integer","value":"1"}]}""", "/protocoloptions/headers/0/type"),
            ("""{"headers":[{"name":"X-A","required":"true"}]}""", "/protocoloptions/headers/0/required"),
            ("""{"headers":[{"name":"X-A","value":null}]}""", "/protocoloptions/headers/0/value"),
            ("""{"headers":[{"name":"X-A","extra":true}]}""", "/protocoloptions/headers/0/extra")
        ];
        foreach (var (options, path) in cases)
        {
            await Rejects($$"""{"protocol":"{{protocol}}","protocoloptions":{{options}}}""", path);
        }
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    public async Task HttpSelectorsPreserveResponseStatusBoundariesAndOptionalQuery(string protocol)
    {
        foreach (var status in new[] { "100", "200", "599", "{status}" })
        {
            var completed = RegistryDomainRules.CompleteMessageMetadata(RegistryJson.Parse($$$"""
                {"protocol":"{{{protocol}}}","protocoloptions":{"status":"{{{status}}}","query":[]
                }}
                """));
            await Assert.That(completed.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
            var options = completed.RootElement.GetProperty("protocoloptions");
            await Assert.That(options.GetProperty("status").GetString()).IsEqualTo(status);
            await Assert.That(options.GetProperty("query").GetArrayLength()).IsEqualTo(0);
            await Assert.That(options.TryGetProperty("method", out _)).IsFalse();
        }
        foreach (var options in new[] { "{}", """{"query":null}""" })
        {
            var completed = RegistryDomainRules.CompleteMessageMetadata(RegistryJson.Parse($$"""
                {"protocol":"{{protocol}}","protocoloptions":{{options}}}
                """));
            await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetRawText()).IsEqualTo(options);
        }
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    public async Task HttpSelectorsCompareContentTypeHeadersWithoutRewritingValues(string protocol)
    {
        var completed = RegistryDomainRules.CompleteMessageMetadata(RegistryJson.Parse($$$"""
            {"protocol":"{{{protocol}}}","datacontenttype":"text/plain; charset=utf-8",
             "protocoloptions":{"headers":[{"name":"cOnTeNt-TyPe","value":"TEXT/PLAIN; CHARSET=UTF-8"}]}}
            """));
        await Assert.That(completed.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
        await Assert.That(completed.RootElement.GetProperty("datacontenttype").GetString()).IsEqualTo("text/plain; charset=utf-8");
        await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty("headers")[0]
            .GetProperty("value").GetString()).IsEqualTo("TEXT/PLAIN; CHARSET=UTF-8");
        foreach (var value in new[] { "application/json", "text/plain; charset=us-ascii", "not a media type" })
        {
            await Rejects($$$"""
                {"protocol":"{{{protocol}}}","datacontenttype":"text/plain; charset=utf-8",
                 "protocoloptions":{"headers":[{"name":"Content-Type","value":"{{{value}}}"}]}}
                """, "/protocoloptions/headers/0/value");
        }
    }

    [Test]
    [Arguments(RegistryModelKind.Message)]
    [Arguments(RegistryModelKind.Endpoint)]
    public async Task HttpGroupConstraintsMatchOnlyTheSameSelectorVersion(RegistryModelKind kind)
    {
        var group = BuiltInRegistryModels.Compile(kind).Groups[
            kind == RegistryModelKind.Message ? "messagegroups" : "endpoints"];
        var resource = group.Resources["messages"];
        await Assert.That(RegistryDomainRules.HasMessageGroupContract(group, resource)).IsTrue();
        var protocols = new[] { "HTTP", "HTTP/1.1", "HTTP/2", "HTTP/3" };
        foreach (var parentProtocol in protocols)
        {
            var parent = RegistryJson.Parse($$"""{"protocol":"{{parentProtocol}}"}""");
            foreach (var childProtocol in protocols)
            {
                var child = RegistryJson.Parse($$"""{"protocol":"{{childProtocol.ToLowerInvariant()}}"}""");
                Action validate = () => RegistryDomainRules.ValidateMessageGroupConstraints(
                    child.RootElement, group, resource, parent.RootElement);
                if (parentProtocol == childProtocol)
                {
                    await Assert.That(validate).ThrowsNothing();
                    await Assert.That(child.RootElement.GetProperty("protocol").GetString()).IsEqualTo(childProtocol.ToLowerInvariant());
                    await Assert.That(parent.RootElement.GetProperty("protocol").GetString()).IsEqualTo(parentProtocol);
                }
                else
                {
                    var error = await Assert.That(validate).Throws<RegistryException>();
                    await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
                    await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocol");
                }
            }
            var unbound = RegistryJson.Parse("{}");
            RegistryDomainRules.ValidateMessageGroupConstraints(unbound.RootElement, group, resource, parent.RootElement);
            await Assert.That(unbound.RootElement.TryGetProperty("protocol", out _)).IsFalse();
        }
    }

    [Test]
    [Arguments("HTTP/1.0")]
    [Arguments("HTTP/1.1")]
    [Arguments("HTTP/2")]
    [Arguments("HTTP/2.0")]
    [Arguments("hTtP/2")]
    [Arguments("HTTP/3")]
    [Arguments("HTTP/4")]
    public async Task HttpMessageSelectorsMustNotIncludeAVersion(string protocol)
    {
        await Rejects($$$"""{"protocol":"{{{protocol}}}","protocoloptions":{}}""", "/protocol");
    }

    [Test]
    [Arguments("[]", "/envelopeoptions")]
    [Arguments("true", "/envelopeoptions")]
    [Arguments("\"structured\"", "/envelopeoptions")]
    [Arguments("1", "/envelopeoptions")]
    [Arguments("""{"mode":true}""", "/envelopeoptions/mode")]
    [Arguments("""{"mode":1}""", "/envelopeoptions/mode")]
    [Arguments("""{"mode":[]}""", "/envelopeoptions/mode")]
    [Arguments("""{"mode":{}}""", "/envelopeoptions/mode")]
    [Arguments("""{"mode":""}""", "/envelopeoptions/mode")]
    [Arguments("""{"mode":"STRUCTURED"}""", "/envelopeoptions/mode")]
    [Arguments("""{"mode":"custom"}""", "/envelopeoptions/mode")]
    [Arguments("""{"format":true}""", "/envelopeoptions/format")]
    [Arguments("""{"format":1}""", "/envelopeoptions/format")]
    [Arguments("""{"format":[]}""", "/envelopeoptions/format")]
    [Arguments("""{"format":{}}""", "/envelopeoptions/format")]
    [Arguments("""{"type":{"value":"example.created"}}""", "/envelopeoptions/type")]
    public async Task CloudEventsOptionsCannotBypassKnownNativeShapes(string options, string path)
    {
        var metadata = RegistryJson.Parse($$"""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},"envelopeoptions":{{options}}}
            """);
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(metadata)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo(path);
        var custom = RegistryJson.Parse($$"""
            {"envelope":"Custom/1","envelopemetadata":{},"envelopeoptions":{{options}}}
            """);
        var completed = RegistryDomainRules.CompleteMessageMetadata(custom);
        await Assert.That(JsonNode.DeepEquals(
            JsonNode.Parse(completed.RootElement.GetProperty("envelopeoptions").GetRawText()), JsonNode.Parse(options))).IsTrue();
    }

    [Test]
    [Arguments("{}")]
    [Arguments("null")]
    [Arguments("""{"mode":"binary"}""")]
    [Arguments("""{"mode":"structured","format":"application/cloudevents+json"}""")]
    [Arguments("""{"mode":null,"format":null}""")]
    [Arguments("""{"custom":{"mode":true,"format":42}}""")]
    public async Task CloudEventsOptionsRetainOptionalityAndOpaqueExtensions(string options)
    {
        var metadata = RegistryJson.Parse($$"""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},"envelopeoptions":{{options}}}
            """);
        var completed = RegistryDomainRules.CompleteMessageMetadata(metadata);
        await Assert.That(JsonNode.DeepEquals(
            JsonNode.Parse(completed.RootElement.GetProperty("envelopeoptions").GetRawText()), JsonNode.Parse(options))).IsTrue();
        var custom = RegistryJson.Parse($$"""
            {"envelope":"Custom/1","envelopemetadata":{},"envelopeoptions":{{options}}}
            """);
        await Assert.That(JsonNode.DeepEquals(
            JsonNode.Parse(RegistryDomainRules.CompleteMessageMetadata(custom).RootElement.GetProperty("envelopeoptions").GetRawText()),
            JsonNode.Parse(options))).IsTrue();
    }

    [Test]
    [Arguments("application/cloudevents+json", "application/cloudevents+json", true)]
    [Arguments("application/cloudevents+json", "APPLICATION/CLOUDEVENTS+JSON", true)]
    [Arguments("application/cloudevents+json", "application/json", false)]
    [Arguments("application/cloudevents+json", "application/cloudevents+xml", false)]
    [Arguments("not a media type", "application/cloudevents+json", false)]
    public async Task StructuredEnvelopeFormatMustAgreeWithTheOuterRepresentation(
        string format, string representation, bool valid)
    {
        var metadata = RegistryJson.Parse(new JsonObject
        {
            ["envelope"] = "CloudEvents/1.0",
            ["envelopeoptions"] = new JsonObject { ["mode"] = "structured", ["format"] = format },
            ["envelopemetadata"] = new JsonObject
            {
                ["datacontenttype"] = new JsonObject { ["value"] = "application/json" }
            },
            ["datacontenttype"] = representation
        }.ToJsonString());
        if (valid)
        {
            var completed = RegistryDomainRules.CompleteMessageMetadata(metadata);
            await Assert.That(completed.RootElement.GetProperty("envelopeoptions").GetProperty("format").GetString()).IsEqualTo(format);
            await Assert.That(completed.RootElement.GetProperty("envelopemetadata").GetProperty("datacontenttype").GetProperty("value").GetString())
                .IsEqualTo("application/json");
        }
        else
        {
            var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(metadata)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo("/envelopeoptions/format");
        }
    }

    [Test]
    [Arguments("envelope", "\"\"", false)]
    [Arguments("envelope", "1", false)]
    [Arguments("envelope", "\"/1\"", false)]
    [Arguments("envelope", "\"Custom/\"", false)]
    [Arguments("envelope", "\"Custom\"", false)]
    [Arguments("envelope", "\"custom/9\"", true)]
    [Arguments("protocol", "\"\"", false)]
    [Arguments("protocol", "false", false)]
    [Arguments("protocol", "\"/1\"", false)]
    [Arguments("protocol", "\"Custom/\"", false)]
    [Arguments("protocol", "\"Custom\"", true)]
    [Arguments("protocol", "\"mqtt/3.1.1\"", true)]
    public async Task GroupSelectorsValidateKindsAndVersionPartsWithoutRewriting(
        string field, string value, bool valid)
    {
        var metadata = RegistryJson.Parse(new JsonObject { [field] = JsonNode.Parse(value) }.ToJsonString());
        if (valid)
        {
            RegistryDomainRules.ValidateMessageGroupMetadata(metadata.RootElement);
            await Assert.That(metadata.RootElement.GetProperty(field).GetRawText()).IsEqualTo(value);
        }
        else
        {
            var error = await Assert.That(() => RegistryDomainRules.ValidateMessageGroupMetadata(metadata.RootElement))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo("/" + field);
        }
    }

    [Test]
    [Arguments("description")]
    [Arguments("specurl")]
    [Arguments("type")]
    [Arguments("required")]
    [Arguments("ordinary")]
    public async Task HttpQueryParameterNamesCannotBypassTemplateValidation(string name)
    {
        RegistryJson Metadata(string value) => RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = "HTTP",
            ["protocoloptions"] = new JsonObject
            {
                ["query"] = new JsonArray(new JsonObject { ["name"] = name, ["value"] = value })
            }
        }.ToJsonString());
        foreach (var invalid in new[] { "{+device}", "{device*}", "{device.part}", "{device" })
        {
            var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(Metadata(invalid)))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocoloptions/query/0/value");
        }
        const string valid = "orders/{device}";
        var parameter = RegistryDomainRules.CompleteMessageMetadata(Metadata(valid))
            .RootElement.GetProperty("protocoloptions").GetProperty("query")[0];
        await Assert.That(parameter.GetProperty("name").GetString()).IsEqualTo(name);
        await Assert.That(parameter.GetProperty("value").GetString()).IsEqualTo(valid);
    }

    [Test]
    [Arguments("MQTT/3.1.1")]
    [Arguments("mqtt/5.0")]
    [Arguments("HTTP")]
    [Arguments("CustomTransport")]
    [Arguments("CustomTransport/9")]
    public async Task MessageProtocolSelectorVersionRulesPreserveSupportedAndCustomNames(string protocol)
    {
        var metadata = RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject()
        }.ToJsonString());
        var completed = RegistryDomainRules.CompleteMessageMetadata(metadata);
        await Assert.That(completed.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
        await Assert.That(() => RegistryDomainRules.ValidateMessageGroupMetadata(metadata.RootElement)).ThrowsNothing();
    }

    [Test]
    [Arguments("MQTT")]
    [Arguments("amqp")]
    public async Task EndpointSelectorsRequireThePredefinedVersion(string protocol)
    {
        var endpoint = RegistryJson.Parse($$$"""{"usage":["producer"],"protocol":"{{{protocol}}}","protocoloptions":{}}""");
        var error = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(endpoint.RootElement)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocol");
    }

    [Test]
    [Arguments("MQTT")]
    [Arguments("mqtt")]
    [Arguments("AMQP")]
    [Arguments("amqp")]
    public async Task MessageAndGroupSelectorsRequireThePredefinedVersion(string protocol)
    {
        var metadata = RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject()
        }.ToJsonString());
        var messageError = await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(metadata.RootElement))
            .Throws<RegistryException>();
        await Assert.That(messageError!.Diagnostic.Path).IsEqualTo("/protocol");
        var groupError = await Assert.That(() => RegistryDomainRules.ValidateMessageGroupMetadata(metadata.RootElement))
            .Throws<RegistryException>();
        await Assert.That(groupError!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(groupError.Diagnostic.Path).IsEqualTo("/protocol");
    }

    [Test]
    [Arguments("0", true)]
    [Arguments("1", true)]
    [Arguments("1.0", true)]
    [Arguments("1e2", true)]
    [Arguments("1.5", false)]
    [Arguments("1e-1", false)]
    [Arguments("\"1\"", false)]
    [Arguments("true", false)]
    [Arguments("[]", false)]
    [Arguments("{}", false)]
    [Arguments("null", false)]
    public async Task KafkaPartitionRetainsNativeIntegerSemanticsWithoutCoercion(string value, bool valid)
    {
        var metadata = RegistryJson.Parse("""{"protocol":"Kafka","protocoloptions":{"partition":""" + value + "}}");
        if (valid)
        {
            var completed = RegistryDomainRules.CompleteMessageMetadata(metadata);
            await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty("partition").GetRawText())
                .IsEqualTo(value);
        }
        else
        {
            var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(metadata)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocoloptions/partition");
        }
    }

    [Test]
    [Arguments("HTTP", "path", "/orders/{device}")]
    [Arguments("MQTT/3.1.1", "topic_name", "orders/{device}")]
    [Arguments("MQTT/5.0", "topic_name", "orders/{device}")]
    [Arguments("MQTT/5.0", "response_topic", "replies/{device}")]
    [Arguments("MQTT/5.0", "content_type", "application/json")]
    [Arguments("KAFKA", "topic", "orders/{device}")]
    [Arguments("Kafka", "key", "{device}")]
    [Arguments("NATS", "subject", "orders.{device}")]
    [Arguments("NATS", "reply-to", "replies.{device}")]
    public async Task NativeProtocolTextFieldsRejectNonStringShapesAndPreserveTemplates(
        string protocol, string field, string valid)
    {
        RegistryJson Metadata(string value) => RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject { [field] = JsonNode.Parse(value) }
        }.ToJsonString());
        foreach (var invalid in new[] { "0", "true", "[]", "{}", """{"value":"orders"}""" })
        {
            var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(Metadata(invalid)))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocoloptions/" + field);
        }
        var completed = RegistryDomainRules.CompleteMessageMetadata(Metadata(JsonValue.Create(valid)!.ToJsonString()));
        await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty(field).GetString()).IsEqualTo(valid);
        var optionalNull = RegistryDomainRules.CompleteMessageMetadata(Metadata("null"));
        await Assert.That(optionalNull.RootElement.GetProperty("protocoloptions").GetProperty(field).GetRawText()).IsEqualTo("null");
        var absent = RegistryDomainRules.CompleteMessageMetadata(RegistryJson.Parse(new JsonObject
        {
            ["protocol"] = protocol,
            ["protocoloptions"] = new JsonObject()
        }.ToJsonString()));
        await Assert.That(absent.RootElement.GetProperty("protocoloptions").TryGetProperty(field, out _)).IsFalse();
    }

    [Test]
    [Arguments("{}", "/protocoloptions/query")]
    [Arguments("""{"q":"x"}""", "/protocoloptions/query")]
    [Arguments("true", "/protocoloptions/query")]
    [Arguments("1", "/protocoloptions/query")]
    [Arguments("\"query\"", "/protocoloptions/query")]
    [Arguments("[null]", "/protocoloptions/query/0")]
    [Arguments("""["q"]""", "/protocoloptions/query/0")]
    [Arguments("[[]]", "/protocoloptions/query/0")]
    [Arguments("[1]", "/protocoloptions/query/0")]
    [Arguments("""[{"name":"a","value":"b"},true]""", "/protocoloptions/query/1")]
    [Arguments("""[{"value":"orders"}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":null}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":""}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":1}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":["q"]}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":"{+q}"}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":"{q"}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":"{q.part}"}]""", "/protocoloptions/query/0/name")]
    [Arguments("""[{"name":"q","value":1}]""", "/protocoloptions/query/0/value")]
    [Arguments("""[{"name":"q","value":true}]""", "/protocoloptions/query/0/value")]
    [Arguments("""[{"name":"q","value":{}}]""", "/protocoloptions/query/0/value")]
    [Arguments("""[{"name":"q","value":"{q*}"}]""", "/protocoloptions/query/0/value")]
    [Arguments("""[{"name":"a","value":"b"},{"name":"c","value":"{+d}"}]""", "/protocoloptions/query/1/value")]
    [Arguments("""[{"name":"q","required":"true"}]""", "/protocoloptions/query/0/required")]
    [Arguments("""[{"name":"q","required":0}]""", "/protocoloptions/query/0/required")]
    [Arguments("""[{"name":"q","required":[]}]""", "/protocoloptions/query/0/required")]
    [Arguments("""[{"name":"q","required":null}]""", "/protocoloptions/query/0/required")]
    [Arguments("""[{"name":"q","value":null}]""", "/protocoloptions/query/0/value")]
    [Arguments("""[{"name":"q","description":""}]""", "/protocoloptions/query/0/description")]
    [Arguments("""[{"name":"q","description":1}]""", "/protocoloptions/query/0/description")]
    public async Task HttpQueryRequiresNameValueObjectsWithExactMemberDiagnostics(string query, string errorPath)
    {
        var metadata = RegistryJson.Parse("""{"protocol":"HTTP","protocoloptions":{"query":""" + query + "}}");
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(metadata)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo(errorPath);
    }

    [Test]
    [Arguments("[]", "[]")]
    [Arguments("""[{"name":"q","value":""},{"name":"q","value":"orders/{device}","required":true}]""",
        """[{"name":"q","value":"","required":false},{"name":"q","value":"orders/{device}","required":true}]""")]
    [Arguments("""[{"name":"{field}","value":"{device}","description":"Device filter"}]""",
        """[{"name":"{field}","value":"{device}","description":"Device filter","required":false}]""")]
    public async Task HttpQueryPreservesRepeatedNamesTemplatesAndCompletesRequiredFlags(string query, string expected)
    {
        var metadata = RegistryJson.Parse("""{"protocol":"HTTP","protocoloptions":{"query":""" + query + "}}");
        var completed = RegistryDomainRules.CompleteMessageMetadata(metadata);
        await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty("query").GetRawText()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("true", true)]
    [Arguments("false", true)]
    [Arguments("null", false)]
    [Arguments("0", false)]
    [Arguments("1", false)]
    [Arguments("\"true\"", false)]
    [Arguments("{}", false)]
    [Arguments("[]", false)]
    [Arguments("""{"value":true}""", false)]
    public async Task MqttRetainMustBeANativeBooleanForBothProtocolVersions(string value, bool valid)
    {
        foreach (var protocol in new[] { "MQTT/3.1.1", "MQTT/5.0", "mqtt/5.0" })
        {
            var absent = RegistryDomainRules.CompleteMessageMetadata(RegistryJson.Parse(new JsonObject
            {
                ["protocol"] = protocol,
                ["protocoloptions"] = new JsonObject()
            }.ToJsonString()));
            await Assert.That(absent.RootElement.GetProperty("protocoloptions").TryGetProperty("retain", out _)).IsFalse();
            var input = RegistryJson.Parse(new JsonObject
            {
                ["protocol"] = protocol,
                ["protocoloptions"] = new JsonObject { ["retain"] = JsonNode.Parse(value) }
            }.ToJsonString());
            if (valid)
            {
                var completed = RegistryDomainRules.CompleteMessageMetadata(input);
                await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty("retain").GetBoolean())
                    .IsEqualTo(value == "true");
                await Assert.That(completed.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
            }
            else
            {
                var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input)).Throws<RegistryException>();
                await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
                await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocoloptions/retain");
            }
        }
    }

    [Test]
    [Arguments("[]", "/protocoloptions/header")]
    [Arguments("true", "/protocoloptions/header")]
    [Arguments("\"header\"", "/protocoloptions/header")]
    [Arguments("{}", "")]
    [Arguments("""{"durable":true,"first-acquirer":false}""", "")]
    [Arguments("""{"durable":false,"first-acquirer":true}""", "")]
    [Arguments("""{"durable":"true"}""", "/protocoloptions/header/durable")]
    [Arguments("""{"first-acquirer":1}""", "/protocoloptions/header/first-acquirer")]
    [Arguments("""{"durable":{"value":true}}""", "/protocoloptions/header/durable")]
    [Arguments("""{"first-acquirer":null}""", "/protocoloptions/header/first-acquirer")]
    public async Task AmqpHeaderRetainsItsObjectAndNativeBooleanScalarShapes(string header, string errorPath)
    {
        var input = RegistryJson.Parse("""{"protocol":"AMQP/1.0","protocoloptions":{"header":""" + header + "}}");
        if (errorPath.Length != 0)
        {
            var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo(errorPath);
        }
        else
        {
            var completed = RegistryDomainRules.CompleteMessageMetadata(input);
            await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty("header").GetRawText())
                .IsEqualTo(header);
        }
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"dataschemauri":null}""")]
    public async Task AbsentAndClearedSchemaUriDoNotRequireAFormat(string metadata)
    {
        var input = RegistryJson.Parse(metadata);
        var completed = RegistryDomainRules.CompleteMessageMetadata(input);
        await Assert.That(completed.RootElement.TryGetProperty("dataschemaformat", out _)).IsFalse();
        await Assert.That(completed.RootElement.GetRawText()).IsEqualTo(input.RootElement.GetRawText());
    }

    [Test]
    [Arguments("bad uri")]
    [Arguments("schemas/%")]
    [Arguments("schemas/%xz")]
    [Arguments("https://schemas.example\\event")]
    [Arguments("https://[invalid/event")]
    [Arguments("schemas/\nevent")]
    public async Task MessageSchemaUriDomainChecksRejectMalformedReferencesBeforeSelection(string reference)
    {
        var input = RegistryJson.Parse(new JsonObject
        {
            ["dataschemaformat"] = "JSONSchema/draft-07",
            ["dataschemauri"] = reference
        }.ToJsonString());
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo("/dataschemauri");
    }

    [Test]
    [Arguments("")]
    [Arguments("../schemas/event.json#/$defs/Event")]
    [Arguments("#/$defs/Event")]
    [Arguments("/schemas/event")]
    [Arguments("urn:example:event")]
    [Arguments("https://schemas.example/event?q=value#Event")]
    [Arguments("schemas/%E2%82%AC")]
    public async Task MessageSchemaUriDomainChecksPreserveRelativeAbsoluteAndEmptyReferences(string reference)
    {
        var input = RegistryJson.Parse(new JsonObject
        {
            ["dataschemaformat"] = "JSONSchema/draft-07",
            ["dataschemauri"] = reference
        }.ToJsonString());
        var completed = RegistryDomainRules.CompleteMessageMetadata(input);
        await Assert.That(completed.RootElement.GetProperty("dataschemauri").GetString()).IsEqualTo(reference);
    }

    [Test]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},"envelopemetadata":{"datacontenttype":{"value":"TEXT/PLAIN; CHARSET=UTF-8"}}}""")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"TEXT/PLAIN; CHARSET=UTF-8"}]}}""")]
    [Arguments("""{"protocol":"NATS","protocoloptions":{"headers":[{"name":"Content-Type","value":"TEXT/PLAIN; CHARSET=UTF-8"}]}}""")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"content-type":{"value":"TEXT/PLAIN; CHARSET=UTF-8"}}}}""")]
    [Arguments("""{"protocol":"MQTT/5.0","protocoloptions":{"content_type":"TEXT/PLAIN; CHARSET=UTF-8"}}""")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"headers":[{"name":"content-type","value":"TEXT/PLAIN; CHARSET=UTF-8"}]}}""")]
    public async Task CharsetComparisonAppliesToEachMessageContentTypeDeclaration(string metadata)
    {
        var node = JsonNode.Parse(metadata)!.AsObject();
        node["datacontenttype"] = "text/plain; charset=utf-8";
        var input = RegistryJson.Parse(node.ToJsonString());
        var completed = RegistryDomainRules.CompleteMessageMetadata(input);
        await Assert.That(completed.RootElement.GetProperty("datacontenttype").GetString()).IsEqualTo("text/plain; charset=utf-8");
        node["datacontenttype"] = "text/plain; charset=us-ascii";
        var invalid = RegistryJson.Parse(node.ToJsonString());
        var error = await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(invalid.RootElement)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
    }

    [Test]
    [Arguments("text/plain; charset=utf-8", "TEXT/Plain; CHARSET=UTF-8", true)]
    [Arguments("text/plain; charset=utf-8", "text/plain; charset=\"UTF-8\"", true)]
    [Arguments("text/plain; charset=\"uTf-8\"", "text/plain; charset=utf-8", true)]
    [Arguments("text/plain; charset=utf-8; profile=Case", "TEXT/PLAIN; PROFILE=Case; CHARSET=UTF-8", true)]
    [Arguments("text/plain; charset=utf-8", "text/plain; charset=us-ascii", false)]
    [Arguments("text/plain; charset=us-ascii", "text/plain; charset=\"u\u017F-ascii\"", false)]
    [Arguments("text/plain; charset=utf-8; profile=Case", "text/plain; charset=UTF-8; profile=case", false)]
    [Arguments("text/plain; charset=utf-8", "text/plain", false)]
    [Arguments("multipart/mixed; boundary=Case", "multipart/mixed; boundary=case", false)]
    [Arguments("text/plain; charset=utf-8; charset=us-ascii", "text/plain; charset=US-ASCII; charset=UTF-8", true)]
    public async Task ContentTypeCharsetComparisonPreservesOtherParameterSemantics(
        string topLevel, string header, bool valid)
    {
        var input = RegistryJson.Parse(new JsonObject
        {
            ["datacontenttype"] = topLevel,
            ["protocol"] = "HTTP",
            ["protocoloptions"] = new JsonObject
            {
                ["headers"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Content-Type",
                    ["value"] = header
                })
            }
        }.ToJsonString());
        if (!valid)
        {
            var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(input)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocoloptions/headers/0/value");
            return;
        }
        var completed = RegistryDomainRules.CompleteMessageMetadata(input);
        await Assert.That(completed.RootElement.GetProperty("datacontenttype").GetString()).IsEqualTo(topLevel);
        await Assert.That(completed.RootElement.GetProperty("protocoloptions").GetProperty("headers")[0].GetProperty("value").GetString())
            .IsEqualTo(header);
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("AMQP/1.0")]
    [Arguments("MQTT/3.1.1")]
    [Arguments("MQTT/5.0")]
    [Arguments("KAFKA")]
    [Arguments("NATS")]
    public async Task MessageProtocolRulesRequireAnObjectAcrossBindings(string protocol)
    {
        await Rejects($$$"""{"protocol":"{{{protocol}}}"}""", "/protocoloptions");
        var valid = RegistryJson.Parse($$$"""{"protocol":"{{{protocol}}}","protocoloptions":{}}""");
        await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(valid.RootElement)).ThrowsNothing();
    }

    [Test]
    public async Task MessageEnvelopeRulesRequireMetadataWithoutRequiringAnEnvelope()
    {
        await Rejects("""{"envelope":"CloudEvents/1.0"}""", "/envelopemetadata");
        var envelope = RegistryJson.Parse("""{"envelope":"CloudEvents/1.0","envelopemetadata":{}}""");
        await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(envelope.RootElement)).ThrowsNothing();
        var payloadOnly = RegistryJson.Parse("""{"dataschemaformat":"JSONSchema/draft-07","dataschema":{"type":"object"}}""");
        await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(payloadOnly.RootElement)).ThrowsNothing();
    }

    [Test]
    [Arguments("""{"dataschema":{}}""", "/dataschemaformat")]
    [Arguments("""{"dataschemauri":"https://schemas.example/a.json"}""", "/dataschemaformat")]
    [Arguments("""{"dataschemaformat":"JSONSchema/draft-07","dataschema":{},"dataschemauri":"https://schemas.example/a.json"}""", "/dataschemauri")]
    [Arguments("""
        {"envelope":"CloudEvents/1.0","envelopemetadata":{"dataschema":{"value":"https://schemas.example/b.json"}},
         "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}
        """, "/envelopemetadata/dataschema/value")]
    public Task MessageSchemaRulesDiagnoseEachIndependentConstraint(string metadata, string path) => Rejects(metadata, path);

    [Test]
    [Arguments("{}")]
    [Arguments("""{"dataschemaformat":"JSONSchema/draft-07","dataschema":{"type":"object"}}""")]
    [Arguments("""{"dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}""")]
    [Arguments("""
        {"envelope":"CloudEvents/1.0","envelopemetadata":{"dataschema":{"value":"https://schemas.example/a.json"}},
         "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}
        """)]
    public async Task MessageSchemaRulesAcceptNearestValidDeclarations(string metadata)
    {
        var value = RegistryJson.Parse(metadata);
        await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(value.RootElement)).ThrowsNothing();
    }

    [Test]
    [Arguments("""{"protocol":"","protocoloptions":{}}""", "/protocol")]
    [Arguments("""{"envelope":"","envelopemetadata":{}}""", "/envelope")]
    [Arguments("""{"dataschemaformat":""}""", "/dataschemaformat")]
    [Arguments("""{"envelope":"/1.0","envelopemetadata":{}}""", "/envelope")]
    [Arguments("""{"dataschemaformat":"JSONSchema"}""", "/dataschemaformat")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"description":""}}}""", "/envelopemetadata/subject/description")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"x-name","description":"","value":"x"}]}}""", "/protocoloptions/headers/0/description")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"application-properties":{"count":{"description":"","value":"one"}}}}""", "/protocoloptions/application-properties/count/description")]
    [Arguments("""{"protocol":3,"protocoloptions":{}}""", "/protocol")]
    [Arguments("[]", "")]
    public Task MessageStringsEnforceOnlyDeclaredDomainConstraints(string metadata, string path) => Rejects(metadata, path);

    [Test]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"method":"two words"}}""", "/protocoloptions/method")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"bad name","value":"x"}]}}""", "/protocoloptions/headers/0/name")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"key":"a","key_base64":"YQ=="}}""", "/protocoloptions/key_base64")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"key":"a","key_binary":"YQ=="}}""", "/protocoloptions/key_binary")]
    [Arguments("""{"protocol":"MQTT/5.0","protocoloptions":{"correlation_data":"a","correlation_data_binary":"YQ=="}}""", "/protocoloptions/correlation_data_binary")]
    [Arguments("""{"protocol":"MQTT/5.0","protocoloptions":{"user_properties":[{"name":"t","type":"string"}]}}""", "/protocoloptions/user_properties/0/type")]
    [Arguments("""{"protocol":"MQTT/5.0","protocoloptions":{"user_properties":[{"name":"t","value":"{a.b}"}]}}""", "/protocoloptions/user_properties/0/value")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"headers":{"a":{"name":"a"}}}}""", "/protocoloptions/headers")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"correlation-id":{"type":"uuid"}}}}""", "/protocoloptions/properties/correlation-id/type")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"correlation-id":{"type":"binary","value":"AQ="}}}}""", "/protocoloptions/properties/correlation-id/value")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"correlation-id":{"type":"binary","value":"AR=="}}}}""", "/protocoloptions/properties/correlation-id/value")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"application-properties":{"a":{"type":"url","value":"urn:example:asset"}}}}""", "/protocoloptions/application-properties/a/value")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"application-properties":{"a":{"type":"uri","value":"/items/{id}"}}}}""", "/protocoloptions/application-properties/a/value")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"type":"stringtemplate","value":"{x.y}"}}}""", "/envelopemetadata/subject/value")]
    [Arguments("""{"protocol":"NATS","protocoloptions":{"subject":"{+topic}"}}""", "/protocoloptions/subject")]
    [Arguments("""{"protocol":"NATS","protocoloptions":{"subject":"{topic.part}"}}""", "/protocoloptions/subject")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"source":{"type":"uritemplate","value":"{topic*}"}}}""", "/envelopemetadata/source/value")]
    public Task MessageProtocolAndTemplateRulesReturnExactPaths(string metadata, string path) => Rejects(metadata, path);

    [Test]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"method":"MY-METHOD","headers":[{"name":"X-{name}","value":"{value}"}]}}""")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"key":"device-{id}"}}""")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"key_binary":"YQ=="}}""")]
    [Arguments("""{"protocol":"MQTT/5.0","protocoloptions":{"correlation_data":"hello {id}"}}""")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"message-id":{"type":"stringtemplate","value":"id {id}"},"correlation-id":{"type":"binary","value":"AQ=="},"user-id":{"type":"string","value":"abc"}}}}""")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"correlation-id":{"type":"string","value":"opaque"}}}}""")]
    [Arguments("""{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"correlation-id":{"type":"stringtemplate","value":"id-{id}"}}}}""")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"type":"string","value":"{x.y}"}}}""")]
    [Arguments("""{"protocol":"NATS","protocoloptions":{"subject":"orders.{tenant}.created"}}""")]
    [Arguments("""{"envelope":"CloudEvents/1.0","envelopemetadata":{"source":{"type":"uritemplate","value":"/systems/{id}"}}}""")]
    public async Task MessageProtocolAndTemplateRulesAcceptPermittedConstraints(string metadata)
    {
        var input = RegistryJson.Parse(metadata);
        await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(input.RootElement)).ThrowsNothing();
    }

    [Test]
    [Arguments("""{"datacontenttype":"not a media type"}""", "/datacontenttype")]
    [Arguments("""{"datacontenttype":"text/plain; missing"}""", "/datacontenttype")]
    [Arguments("""{"datacontenttype":"application/json","protocol":"HTTP","protocoloptions":{"headers":[{"name":"content-type","value":"application/xml"}]}}""", "/protocoloptions/headers/0/value")]
    [Arguments("""{"datacontenttype":"application/json","protocol":"AMQP/1.0","protocoloptions":{"properties":{"content-type":{"value":"application/xml"}}}}""", "/protocoloptions/properties/content-type/value")]
    [Arguments("""{"datacontenttype":"application/json","protocol":"MQTT/5.0","protocoloptions":{"content_type":"application/xml"}}""", "/protocoloptions/content_type")]
    [Arguments("""{"datacontenttype":"application/json","protocol":"NATS","protocoloptions":{"headers":[{"name":"Content-Type","value":"application/xml"}]}}""", "/protocoloptions/headers/0/value")]
    [Arguments("""{"datacontenttype":"application/json","protocol":"KAFKA","protocoloptions":{"headers":[{"name":"content-type","value":"application/xml"}]}}""", "/protocoloptions/headers/0/value")]
    public Task MessageMediaTypeFailuresIdentifyTheirDeclaration(string metadata, string path) => Rejects(metadata, path);

    [Test]
    public async Task EndpointMetadataSeparatesEnvelopeConstraintsFromProtocolExecution()
    {
        var invalid = RegistryJson.Parse("""
            {"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary","format":"application/json"}}
            """);
        var failure = await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(invalid.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a domain diagnostic.");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/envelopeoptions/format");
        var valid = RegistryJson.Parse("""
            {"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"structured","format":"application/json"},
             "protocol":"MQTT/5.0","protocoloptions":{"topic":"a/#","topicfilter":"a/+"}}
            """);
        await Assert.That(() => RegistryDomainRules.ValidateEndpointMetadata(valid.RootElement)).ThrowsNothing();
    }

    [Test]
    [Arguments("""{"envelope":""}""", "/envelope")]
    [Arguments("""{"protocol":""}""", "/protocol")]
    public async Task MessageGroupSelectorsHaveDirectDomainDiagnostics(string metadata, string path)
    {
        var input = RegistryJson.Parse(metadata);
        var failure = await Assert.That(() => RegistryDomainRules.ValidateMessageGroupMetadata(input.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a domain diagnostic.");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task MessageSchemaReferenceUsesExplicitHostIdentityWithoutAcquiringTargets()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents);
        var calls = 0;
        string Self(RegistryPath path, RegistryResourceDefinition schema)
        {
            calls++;
            if (path.EscapedPath != "/schemagroups/g/schemas/s" || !schema.HasDocument)
            {
                throw new InvalidOperationException("Unexpected schema projection.");
            }
            return "https://registry.example/catalog/schemagroups/g/schemas/s$details";
        }

        var wrongType = RegistryJson.Parse("""{"dataschemaxid":"/messagegroups/g/messages/m"}""");
        var kindFailure = await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(wrongType.RootElement, model, Self))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a schema kind diagnostic.");
        await Assert.That(kindFailure.Diagnostic.Path).IsEqualTo("/dataschemaxid");
        await Assert.That(calls).IsEqualTo(0);

        var dangling = RegistryJson.Parse("""{"dataschemaxid":"/schemagroups/g/schemas/s"}""");
        await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(dangling.RootElement, model, Self)).ThrowsNothing();
        await Assert.That(calls).IsEqualTo(0);

        var mismatched = RegistryJson.Parse("""{"dataschemaxid":"/schemagroups/g/schemas/s","dataschemauri":"https://other.example/s"}""");
        var identityFailure = await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(mismatched.RootElement, model, Self))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a schema identity diagnostic.");
        await Assert.That(identityFailure.Diagnostic.Path).IsEqualTo("/dataschemauri");
        await Assert.That(calls).IsEqualTo(1);

        var valid = RegistryJson.Parse("""{"dataschemaxid":"/schemagroups/g/schemas/s","dataschemauri":"https://registry.example/catalog/schemagroups/g/schemas/s$details"}""");
        await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(valid.RootElement, model, Self)).ThrowsNothing();
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task MessageSchemaReferenceTypeCheckDoesNotResolveOrCompareTheDocumentUri()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents);
        var message = RegistryJson.Parse("""
            {"dataschemaxid":"/schemagroups/not-created/schemas/future",
             "dataschemauri":"https://other.example/schema#Thing"}
            """);

        await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReferenceType(message.RootElement, model))
            .ThrowsNothing();
        var projections = 0;
        var failure = await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(
                message.RootElement, model, (_, _) =>
                {
                    projections++;
                    return "https://registry.example/schemas/future$details";
                }))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a URI identity diagnostic.");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/dataschemauri");
        await Assert.That(projections).IsEqualTo(1);
        await Assert.That(message.RootElement.GetProperty("dataschemaxid").GetString())
            .IsEqualTo("/schemagroups/not-created/schemas/future");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReferenceType(
                message.RootElement, model, cancellation.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"dataschemaxid":null}""")]
    [Arguments("""{"dataschemauri":"https://other.example/schema"}""")]
    public async Task MessageSchemaReferenceTypeCheckAllowsAnAbsentReference(string metadata)
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents);
        var message = RegistryJson.Parse(metadata);

        await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReferenceType(message.RootElement, model))
            .ThrowsNothing();
    }

    [Test]
    public async Task MessageSchemaXidRequiresExactSelfIncludingTheAbsenceOfAFragment()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents);
        const string self = "https://registry.example/catalog/schemagroups/g/schemas/s$details";
        var selectedObject = RegistryJson.Parse("""
            {"dataschemaxid":"/schemagroups/g/schemas/s",
             "dataschemauri":"https://registry.example/catalog/schemagroups/g/schemas/s$details#Metrics"}
            """);

        var mismatch = await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(
            selectedObject.RootElement, model, (_, _) => self)).Throws<RegistryException>();
        await Assert.That(mismatch!.Diagnostic.Path).IsEqualTo("/dataschemauri");
        var uriOnly = RegistryJson.Parse("""{"dataschemauri":"https://registry.example/catalog/schemagroups/g/schemas/s$details#Metrics"}""");
        await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(
            uriOnly.RootElement, model, (_, _) => throw new InvalidOperationException("A URI alone needs no XID lookup."))).ThrowsNothing();

        var wrongDocument = RegistryJson.Parse("""
            {"dataschemaxid":"/schemagroups/g/schemas/s",
             "dataschemauri":"https://registry.example/catalog/schemagroups/other/schemas/s$details#Metrics"}
            """);
        var failure = await Assert.That(() => RegistryDomainRules.ValidateMessageSchemaReference(
                wrongDocument.RootElement, model, (_, _) => self))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected an owner-identity diagnostic.");

        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/dataschemauri");
    }

    [Test]
    [Arguments(RegistryModelKind.Message, """{"protocol":"HTTP"}""", """{"protocol":"http"}""", true)]
    [Arguments(RegistryModelKind.Message, """{"protocol":"HTTP"}""", "{}", true)]
    [Arguments(RegistryModelKind.Message, """{"protocol":"HTTP"}""", """{"protocol":"NATS"}""", false)]
    [Arguments(RegistryModelKind.Message, """{"envelope":"myspec/1.0"}""", """{"envelope":"myspec/1.0.1"}""", false)]
    [Arguments(RegistryModelKind.Endpoint, """{"envelope":"myspec"}""", """{"envelope":"MySpec/1.0"}""", true)]
    [Arguments(RegistryModelKind.Endpoint, """{"envelope":"myspec/1.0"}""", """{"envelope":"myspec/1.0.1"}""", true)]
    [Arguments(RegistryModelKind.Endpoint, """{"envelope":"myspec/1.0"}""", """{"envelope":"myspec/1.01"}""", false)]
    [Arguments(RegistryModelKind.Endpoint, """{"envelope":"myspec/1.0"}""", """{"envelope":"myspec"}""", false)]
    [Arguments(RegistryModelKind.Endpoint, """{"protocol":"AMQP"}""", """{"protocol":"amqp/1.0"}""", false)]
    [Arguments(RegistryModelKind.Endpoint, """{"protocol":"MQTT"}""", """{"protocol":"MQTT/5.0"}""", false)]
    public async Task DomainGroupRelationsRespectSelectorAndPrecisionBoundaries(
        RegistryModelKind kind, string groupMetadata, string messageMetadata, bool valid)
    {
        var model = BuiltInRegistryModels.Compile(kind);
        var group = model.Groups[kind == RegistryModelKind.Message ? "messagegroups" : "endpoints"];
        var resource = group.Resources["messages"];
        await Assert.That(RegistryDomainRules.HasMessageGroupContract(group, resource)).IsTrue();
        var parent = RegistryJson.Parse(groupMetadata);
        var message = RegistryJson.Parse(messageMetadata);
        Action validate = () => RegistryDomainRules.ValidateMessageGroupConstraints(message.RootElement, group, resource, parent.RootElement);
        if (valid)
        {
            await Assert.That(validate).ThrowsNothing();
        }
        else
        {
            var failure = await Assert.That(validate).Throws<RegistryException>()
                ?? throw new InvalidOperationException("Expected a group contract diagnostic.");
            await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
            await Assert.That(failure.Diagnostic.Path).IsEqualTo(parent.RootElement.TryGetProperty("protocol", out _) ? "/protocol" : "/envelope");
        }
    }

    [Test]
    public async Task OrdinaryGroupAndResourceNamesDoNotOptIntoDomainContracts()
    {
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"messagegroups":{"singular":"messagegroup","resources":{"messages":{"singular":"message","hasdocument":false}}}}}
            """));
        var group = model.Groups["messagegroups"];
        var resource = group.Resources["messages"];
        await Assert.That(RegistryDomainRules.HasMessageGroupContract(group, resource)).IsFalse();
        await Assert.That(() => RegistryDomainRules.ValidateMessageGroupConstraints(
            RegistryJson.Parse("""{"protocol":"NATS"}""").RootElement, group, resource,
            RegistryJson.Parse("""{"protocol":"HTTP"}""").RootElement)).ThrowsNothing();
    }

    [Test]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"X-Json","value":"{\"a\":1}"}]}}""")]
    [Arguments("""
        {"datacontenttype":"application/example; first=one; second=\"two three\"",
         "protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"APPLICATION/EXAMPLE; SECOND=\"two three\"; FIRST=one"}]}}
        """)]
    [Arguments("""
        {"envelope":"CloudEvents/1.0","envelopemetadata":{"dataschema":{"value":"https://schemas.example/{name}"}},
         "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}
        """)]
    public async Task ContextFreeRulesPreserveLiteralTextAndUnresolvedTemplates(string metadata)
    {
        var input = RegistryJson.Parse(metadata);
        await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(input.RootElement)).ThrowsNothing();
    }

    [Test]
    public async Task DomainValidationCancellationPrecedesMetadataAndHostProjection()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.CloudEvents);
        var group = model.Groups["messagegroups"];
        var resource = group.Resources["messages"];
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var token = cancellation.Token;
        var input = RegistryJson.Parse("{}");
        var calls = 0;
        string Self(RegistryPath _, RegistryResourceDefinition __)
        {
            calls++;
            return "https://registry.example/schema";
        }
        Action[] actions =
        [
            () => RegistryDomainRules.ValidateMessageMetadata(input.RootElement, token),
            () => RegistryDomainRules.ValidateMessageGroupMetadata(input.RootElement, token),
            () => RegistryDomainRules.ValidateEndpointMetadata(input.RootElement, token),
            () => RegistryDomainRules.ValidateMessageSchemaReference(input.RootElement, model, Self, token),
            () => RegistryDomainRules.ValidateMessageGroupConstraints(input.RootElement, group, resource, input.RootElement, token)
        ];
        foreach (var action in actions)
        {
            await Assert.That(action).Throws<OperationCanceledException>();
        }
        await Assert.That(calls).IsEqualTo(0);
    }

    private static async Task Rejects(string metadata, string path)
    {
        var value = RegistryJson.Parse(metadata);
        var failure = await Assert.That(() => RegistryDomainRules.ValidateMessageMetadata(value.RootElement))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a domain diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }
}
