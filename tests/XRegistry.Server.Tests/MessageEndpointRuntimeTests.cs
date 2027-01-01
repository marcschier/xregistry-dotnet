// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Validation;
using static XRegistry.Server.Tests.EngineTests;
using static XRegistry.Server.Tests.LifecycleTests;

namespace XRegistry.Server.Tests;

public class MessageEndpointRuntimeTests
{
    [Test]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e")]
    [Arguments(RegistryModelKind.CloudEvents, "/messagegroups/g")]
    [Arguments(RegistryModelKind.CloudEvents, "/endpoints/e")]
    public async Task PresetsRetainUnknownGroupExtensionsButRejectDisabledFeaturesAndClosedVersionNames(
        RegistryModelKind kind, string path)
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "extensions",
            PublicRoot = new("https://registry.example/catalog"),
            Model = BuiltInRegistryModels.Compile(kind),
            IsExtensionDisabled = static (_, pointer) => pointer == "/disabledfeature"
        };
        var engine = new RegistryEngine(options, store, new PermitPolicy());
        var input = path == "/endpoints/e"
            ? """{"usage":["producer"],"vendor":{"disabledfeature":"opaque"},"messages":{"m":{"name":"first"}}}"""
            : """{"vendor":{"disabledfeature":"opaque"},"messages":{"m":{"name":"first"}}}""";
        await Send(engine, RegistryAction.Replace, path, input);
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        using var before = await store.ReadSnapshotAsync();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path,
            """{"disabledfeature":true,"messages":{"m":{"name":"changed"}}}"""), "invalid_attribute");
        await ExpectCode(() => Send(engine, RegistryAction.Patch, path + "/messages/m",
            """{"vendor":"not admitted"}"""), "unknown_attribute");
        using var after = await store.ReadSnapshotAsync();
        await Assert.That(after.Generation).IsEqualTo(before.Generation);
        var reopened = new RegistryEngine(options, store, new PermitPolicy());
        var group = (await Send(reopened, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(group.GetProperty("vendor").GetProperty("disabledfeature").GetString()).IsEqualTo("opaque");
        await Assert.That(group.TryGetProperty("disabledfeature", out _)).IsFalse();
        var message = (await Send(reopened, RegistryAction.Read, path + "/messages/m")).Metadata!.RootElement;
        await Assert.That(message.GetProperty("name").GetString()).IsEqualTo("first");
        await Assert.That((await reopened.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    [Arguments("binary", false)]
    [Arguments("binary", true)]
    [Arguments("structured", false)]
    [Arguments("structured", true)]
    public async Task PublishingRequiresTheAuthorizedSchemaObjectAndItsDependencies(string mode, bool template)
    {
        const string document = "https://registry.example/schemas/count.json";
        const string dependency = "https://registry.example/schemas/number.json";
        const string selector = "#/$defs/Count";
        var message = JsonNode.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"source":{"value":"urn:device"},"type":{"value":"reading"}},
             "dataschemaformat":"jSoNsChEmA/draft/2020-12","dataschemauri":"../schemas/count.json#/$defs/Count"}
            """)!;
        if (template)
        {
            message["envelopemetadata"]!["dataschema"] = new JsonObject { ["value"] = document + "#/$defs/{object}" };
        }
        var wireType = mode == "binary" ? "application/json" : "application/cloudevents+json";
        message["datacontenttype"] = wireType;
        var envelopeOptions = new JsonObject { ["mode"] = mode };
        if (mode == "structured") { envelopeOptions["format"] = wireType; }
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse(new JsonObject
        {
            ["usage"] = new JsonArray("producer"), ["protocol"] = "HTTP", ["envelope"] = "CloudEvents/1.0",
            ["envelopeoptions"] = envelopeOptions, ["messages"] = new JsonObject { ["reading"] = message }
        }.ToJsonString()));
        var selected = endpoint.SelectMessage("reading");
        var materialized = await MessageDefinitionMaterializer.MaterializeAsync(new(selected.Metadata,
            new Uri("https://registry.example/messages/reading")));
        var supplied = RegistryJson.Parse("""{"/envelopemetadata/id":"event-1"}""");
        if (template)
        {
            var unresolved = await Assert.That(() => MessagePropertyBinding.Create(materialized, supplied, cloudEventsMode: mode))
                .Throws<RegistryException>();
            await Assert.That(unresolved!.Diagnostic.Code).IsEqualTo("undefined_template_variable");
            var wrong = await Assert.That(() => MessagePropertyBinding.Create(materialized, supplied,
                RegistryJson.Parse("""{"object":"Other"}"""), cloudEventsMode: mode)).Throws<RegistryException>();
            await Assert.That(wrong!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        }
        var binding = MessagePropertyBinding.Create(materialized, supplied, RegistryJson.Parse("""{"object":"Count"}"""),
            cloudEventsMode: mode);
        await Assert.That(binding.Values.RootElement.GetProperty("/envelopemetadata/dataschema").GetString())
            .IsEqualTo(document + selector);
        await Assert.That(binding.Values.RootElement.TryGetProperty("/envelopemetadata/datacontenttype", out var dataType))
            .IsEqualTo(mode == "binary");
        if (mode == "binary") { await Assert.That(dataType.GetString()).IsEqualTo("application/json"); }
        byte[] schema = """{"$defs":{"Other":{"type":"string"},"Count":{"$ref":"number.json#/$defs/Positive"}}}"""u8.ToArray();
        byte[] numbers = """{"$defs":{"Positive":{"type":"integer","minimum":1}}}"""u8.ToArray();
        var authorized = false;
        var requested = new List<string>();
        async ValueTask<bool> Validate(MessagePropertyBinding current, ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            var uri = current.Values.RootElement.GetProperty("/envelopemetadata/dataschema").GetString()!;
            if (uri != document + selector) { return false; }
            var decision = await SchemaObjectSelector.SelectAsync(current.Constraints.DataSchemaFormat!, schema, uri, new()
            {
                DocumentReference = document,
                Validation = new()
                {
                    DocumentUri = new Uri(document),
                    ResolveReference = (name, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        requested.Add(name);
                        return ValueTask.FromResult<ReadOnlyMemory<byte>?>(authorized && name == dependency ? numbers : null);
                    }
                }
            }, token);
            if (decision.Selection is not { JsonPointer: "/$defs/Count" } selectedObject ||
                !selectedObject.Json!.Value.GetProperty("$ref").ValueEquals("number.json#/$defs/Positive") ||
                !selectedObject.References.TryGetValue(dependency, out var imported)) { return false; }
            var constraint = RegistryJson.Parse(imported.Span).RootElement.GetProperty("$defs").GetProperty("Positive");
            var data = RegistryJson.Parse(payload.Span).RootElement;
            return constraint.GetProperty("type").ValueEquals("integer") && data.ValueKind == System.Text.Json.JsonValueKind.Number &&
                data.TryGetInt32(out var number) && number >= constraint.GetProperty("minimum").GetInt32();
        }
        ValueTask Publish(string data, string? media) => endpoint.ValidatePublicationAsync("reading", binding,
            System.Text.Encoding.UTF8.GetBytes(data), media, Validate);
        await Assert.That(async () => await Publish("1", null)).Throws<RegistryException>();
        await Assert.That(requested).IsEmpty();
        var denied = await Assert.That(async () => await Publish("1", wireType)).Throws<RegistryException>();
        await Assert.That(denied!.Diagnostic.Path).IsEqualTo("/dataschema");
        authorized = true;
        foreach (var invalid in new[] { "0", "\"1\"" })
        {
            var failure = await Assert.That(async () => await Publish(invalid, wireType)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Path).IsEqualTo("/dataschema");
        }
        await Publish("1", wireType);
        await Assert.That(requested.SequenceEqual(Enumerable.Repeat(dependency, 4))).IsTrue();
    }

    [Test]
    [Arguments("aVrO/1.11.0", "#events.Count", SchemaTypeKind.AvroRecord)]
    [Arguments("JsonStructure/draft-04", "#/definitions/Count", SchemaTypeKind.JsonStructure)]
    [Arguments("xSd/1.0", "#/xs:schema/xs:element", SchemaTypeKind.XmlSchemaElement)]
    public async Task EventSchemaSelectionUsesTheExactFormatAndAuthorizedDocument(
        string format, string fragment, SchemaTypeKind kind)
    {
        const string document = "https://registry.example/schemas/events";
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse($$$$"""
            {"usage":["producer"],"protocol":"HTTP","messages":{"count":{
              "envelope":"CloudEvents/1.0","envelopemetadata":{"source":{"value":"urn:source"},"type":{"value":"count"}},
              "dataschemaformat":"{{{{format}}}}","dataschemauri":"../schemas/events{{{{fragment}}}}"}}}
            """));
        var entry = endpoint.SelectMessage("count");
        var definition = await MessageDefinitionMaterializer.MaterializeAsync(new(entry.Metadata,
            new Uri("https://registry.example/messages/count")));
        var binding = MessagePropertyBinding.Create(definition, RegistryJson.Parse("""{"/envelopemetadata/id":"one"}"""),
            cloudEventsMode: "binary");
        var (schema, valid) = kind switch
        {
            SchemaTypeKind.AvroRecord => ("""{"name":"Count","namespace":"events","type":"record","fields":[]}""", ""),
            SchemaTypeKind.JsonStructure => ("""
                {"$schema":"https://json-structure.org/meta/core/v0/#","$id":"https://registry.example/schemas/events",
                 "name":"Events","$root":"/definitions/Other","definitions":{"Other":{"type":"string"},"Count":{"type":"int64"}}}
                """, "42"),
            SchemaTypeKind.XmlSchemaElement => ("""
                <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Count" type="xs:int"/></xs:schema>
                """, "<Count>42</Count>"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var bytes = System.Text.Encoding.UTF8.GetBytes(schema);
        var authorized = false;
        var selections = 0;
        async ValueTask<bool> Check(MessagePropertyBinding current, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            var uri = current.Values.RootElement.GetProperty("/envelopemetadata/dataschema").GetString()!;
            if (!authorized || uri != document + fragment) { return false; }
            var decision = await SchemaObjectSelector.SelectAsync(current.Constraints.DataSchemaFormat!, bytes, uri,
                new() { DocumentReference = document }, token);
            if (decision.Selection is not { } selection || selection.Kind != kind) { return false; }
            selections++;
            return kind switch
            {
                SchemaTypeKind.AvroRecord => selection.TypeName == "events.Count" &&
                    selection.Json!.Value.GetProperty("fields").GetArrayLength() == 0 && data.IsEmpty,
                SchemaTypeKind.JsonStructure => selection.JsonPointer == "/definitions/Count" &&
                    selection.Json!.Value.GetProperty("type").ValueEquals("int64") &&
                    RegistryJson.Parse(data.Span).RootElement.TryGetInt64(out _),
                SchemaTypeKind.XmlSchemaElement => MatchesCount(selection.Xml!, data),
                _ => false
            };
        }
        static bool MatchesCount(System.Xml.Linq.XElement declaration, ReadOnlyMemory<byte> data)
        {
            var element = System.Xml.Linq.XElement.Parse(System.Text.Encoding.UTF8.GetString(data.Span));
            return element.Name == declaration.Attribute("name")!.Value && declaration.Attribute("type")!.Value == "xs:int" &&
                int.TryParse(element.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _);
        }
        ValueTask Publish(string value) => endpoint.ValidatePublicationAsync("count", binding,
            System.Text.Encoding.UTF8.GetBytes(value), null, Check);
        await Assert.That(async () => await Publish(valid)).Throws<RegistryException>();
        await Assert.That(selections).IsZero();
        authorized = true;
        await Publish(valid);
        var wrong = kind == SchemaTypeKind.XmlSchemaElement ? "<Count>1.5</Count>" : "1.5";
        await Assert.That(async () => await Publish(wrong)).Throws<RegistryException>();
        await Assert.That(selections).IsEqualTo(2);
    }

    [Test]
    [Arguments("Protobuf/3", "#Count", SchemaObjectSelectionStatus.Selected)]
    [Arguments("pRoToBuF/3", "#Count", SchemaObjectSelectionStatus.Selected)]
    [Arguments("Protobuf/3", "", SchemaObjectSelectionStatus.Invalid)]
    [Arguments("Protobuf/3", "#Missing", SchemaObjectSelectionStatus.NotFound)]
    [Arguments("Protobuf/99", "#Count", SchemaObjectSelectionStatus.Unsupported)]
    [Arguments("Vendor/1", "#Count", SchemaObjectSelectionStatus.Unsupported)]
    public async Task PublicationSelectsAConcreteSchemaFromTheDeclaringBaseBeforeAcceptingPayload(
        string format, string selector, SchemaObjectSelectionStatus expected)
    {
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["producer"],"protocol":"HTTP","messages":{"count":{"basemessage":"https://registry.example/base/definition"}}}
            """));
        var candidate = endpoint.SelectMessage("count");
        var original = new MessageDefinition(candidate.Metadata, new Uri("https://publisher.example/messages/count"));
        var baseline = new MessageDefinition(RegistryJson.Parse(new JsonObject
        {
            ["envelope"] = "CloudEvents/1.0",
            ["envelopemetadata"] = JsonNode.Parse("""{"source":{"value":"urn:example:device"},"type":{"value":"count"}}"""),
            ["dataschemaformat"] = format,
            ["dataschemauri"] = "events.proto" + selector
        }.ToJsonString()), new Uri("https://registry.example/base/definition"));
        var result = await MessageDefinitionMaterializer.MaterializeAsync(original,
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));
        var binding = MessagePropertyBinding.Create(result, RegistryJson.Parse("""{"/envelopemetadata/id":"event-1"}"""),
            cloudEventsMode: "binary");
        const string documentUri = "https://registry.example/base/events.proto";
        var schema = "syntax='proto3'; message Count {}"u8.ToArray();
        SchemaObjectSelectionResult? decision = null;
        async ValueTask<bool> Validate(MessagePropertyBinding message, ReadOnlyMemory<byte> payload, CancellationToken token)
        {
            var uri = message.Values.RootElement.GetProperty("/envelopemetadata/dataschema").GetString()!;
            decision = await SchemaObjectSelector.SelectAsync(message.Constraints.DataSchemaFormat!, schema, uri,
                new() { DocumentReference = documentUri }, token);
            return decision.Selection?.TypeName == "Count" && payload.IsEmpty;
        }
        await Assert.That(binding.Values.RootElement.GetProperty("/envelopemetadata/dataschema").GetString())
            .IsEqualTo(documentUri + selector);
        await Assert.That(binding.Definition.PropertySources["/dataschemauri"]).IsSameReferenceAs(baseline);
        ValueTask Publish() => endpoint.ValidatePublicationAsync("count", binding, ReadOnlyMemory<byte>.Empty, null, Validate);
        if (expected == SchemaObjectSelectionStatus.Selected)
        {
            await Publish();
            await Assert.That(decision!.Selection!.Document.Span.SequenceEqual(schema)).IsTrue();
            await Assert.That(decision.Selection.SchemaUri).IsEqualTo(documentUri + selector);
        }
        else
        {
            var error = await Assert.That(async () => await Publish()).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Path).IsEqualTo("/dataschema");
            await Assert.That(decision!.Selection).IsNull();
        }
        await Assert.That(decision.Status).IsEqualTo(expected);
    }

    [Test]
    public async Task MultiplexedMqttVersionsRemainSeparatelyAddressableAtOneBroker()
    {
        var engine = CreateDomain(RegistryModelKind.Endpoint);
        const string broker = "mqtts://broker.example:8883";
        foreach (var (id, protocol) in new[] { ("legacy", "MQTT/3.1.1"), ("current", "MQTT/5.0") })
        {
            await Send(engine, RegistryAction.Replace, "/endpoints/" + id, $$$$"""
                {"usage":["producer"],"protocol":"{{{{protocol}}}}","channel":"devices",
                 "protocoloptions":{"endpoints":[{"uri":"{{{{broker}}}}"}],"topic":"devices/status"}}
                """);
        }
        var entries = (await Send(engine, RegistryAction.Read, "/endpoints")).Metadata!.RootElement;
        await Assert.That(entries.EnumerateObject().Count()).IsEqualTo(2);
        foreach (var (id, protocol) in new[] { ("legacy", "MQTT/3.1.1"), ("current", "MQTT/5.0") })
        {
            var entry = entries.GetProperty(id);
            await Assert.That(entry.GetProperty("xid").GetString()).IsEqualTo("/endpoints/" + id);
            await Assert.That(entry.GetProperty("protocol").GetString()).IsEqualTo(protocol);
            await Assert.That(entry.GetProperty("protocoloptions").GetProperty("endpoints")[0].GetProperty("uri").GetString())
                .IsEqualTo(broker);
        }
    }

    [Test]
    [Arguments("HTTP", "subscriber,producer,consumer")]
    [Arguments("KAFKA", "subscriber,consumer")]
    public async Task RelatedEndpointRolesUseDistinctEntriesAndOneChannel(string protocol, string roles)
    {
        var engine = CreateDomain(RegistryModelKind.Endpoint);
        foreach (var role in roles.Split(','))
        {
            await Send(engine, RegistryAction.Replace, "/endpoints/" + role, $$"""
                {"usage":["{{role}}"],"protocol":"{{protocol}}","channel":"orders"}
                """);
        }
        await Send(engine, RegistryAction.Replace, "/endpoints/unrelated",
            """{"usage":["producer"],"channel":"invoices"}""");
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/endpoints/combined",
            $$"""{"usage":["subscriber","consumer"],"protocol":"{{protocol}}","channel":"orders"}"""), "invalid_attribute");
        var entries = (await Send(engine, RegistryAction.Read, "/endpoints")).Metadata!.RootElement;
        var related = entries.EnumerateObject().Where(item => item.Value.GetProperty("channel").ValueEquals("orders")).ToArray();
        await Assert.That(related.Select(item => item.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(roles.Split(',').Order(StringComparer.Ordinal))).IsTrue();
        foreach (var item in related)
        {
            await Assert.That(item.Value.GetProperty("usage").EnumerateArray().Single().GetString()).IsEqualTo(item.Name);
            await Assert.That(item.Value.GetProperty("protocol").GetString()).IsEqualTo(protocol);
        }
    }

    [Test]
    public async Task BreakingEventChangeUsesANewMessageIdAndDeprecatesTheOriginal()
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        const string path = "/messagegroups/orders/messages/";
        foreach (var id in new[] { "created.v1", "created.v2" })
        {
            var body = new JsonObject
            {
                ["envelope"] = "CloudEvents/1.0",
                ["envelopemetadata"] = new JsonObject { ["type"] = new JsonObject { ["value"] = id } }
            };
            await Send(engine, RegistryAction.Replace, path + id, body.ToJsonString());
        }
        const string replacement = "https://registry.example/catalog" + path + "created.v2";
        await Send(engine, RegistryAction.Patch, path + "created.v1/meta",
            new JsonObject { ["deprecated"] = new JsonObject { ["alternative"] = replacement } }.ToJsonString());
        var oldMeta = (await Send(engine, RegistryAction.Read, path + "created.v1/meta")).Metadata!.RootElement;
        await Assert.That(oldMeta.GetProperty("deprecated").GetProperty("alternative").GetString()).IsEqualTo(replacement);
        foreach (var id in new[] { "created.v1", "created.v2" })
        {
            var entry = (await Send(engine, RegistryAction.Read, path + id)).Metadata!.RootElement;
            await Assert.That(entry.GetProperty("messageid").GetString()).IsEqualTo(id);
            await Assert.That(entry.GetProperty("envelopemetadata").GetProperty("type").GetProperty("value").GetString())
                .IsEqualTo(id);
        }
    }

    [Test]
    [Arguments(RegistryModelKind.Message)]
    [Arguments(RegistryModelKind.Endpoint)]
    [Arguments(RegistryModelKind.CloudEvents)]
    public async Task MessageDefinitionsCannotBePublishedWithoutAnOwningGroup(RegistryModelKind kind)
    {
        var engine = CreateDomain(kind);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messages/m", """{"name":"orphan"}"""), "unknown_group_type");
        await Assert.That(await engine.ReadEventBatchesAsync(Writer())).IsEmpty();
    }

    [Test]
    public async Task MqttUserPropertyPlaceholdersSurviveMessagePublication()
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        const string path = "/messagegroups/g/messages/m";
        await Send(engine, RegistryAction.Replace, path, """
            {"protocol":"MQTT/5.0","protocoloptions":{"user_properties":[{"name":"site","value":"line-{id}"}]}}
            """);
        var retained = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        var property = retained.GetProperty("protocoloptions").GetProperty("user_properties").EnumerateArray().Single();
        await Assert.That(property.GetProperty("name").GetString()).IsEqualTo("site");
        await Assert.That(property.GetProperty("value").GetString()).IsEqualTo("line-{id}");
    }

    [Test]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g/messages/m")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e/messages/m")]
    [Arguments(RegistryModelKind.CloudEvents, "/messagegroups/g/messages/m")]
    [Arguments(RegistryModelKind.CloudEvents, "/endpoints/e/messages/m")]
    public async Task PackagedMessageOwnersRetainOnlyTheLatestVersion(RegistryModelKind kind, string path)
    {
        var engine = CreateDomain(kind);
        if (path.StartsWith("/endpoints/", StringComparison.Ordinal))
        {
            await Send(engine, RegistryAction.Replace, "/endpoints/e", """{"usage":["subscriber"]}""");
        }
        await Send(engine, RegistryAction.Replace, path + "/versions/first", """{"name":"Previous"}""");
        await Send(engine, RegistryAction.Replace, path + "/versions/second", """{"name":"Current"}""");
        var versions = (await Send(engine, RegistryAction.Read, path + "/versions")).Metadata!.RootElement;
        await Assert.That(versions.EnumerateObject().Single().Name).IsEqualTo("second");
        var current = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement;
        await Assert.That(current.GetProperty("name").GetString()).IsEqualTo("Current");
        await Assert.That(current.GetProperty("versionid").GetString()).IsEqualTo("second");
        await ExpectCode(() => Send(engine, RegistryAction.Read, path + "/versions/first"), "not_found");
    }

    [Test]
    public async Task SubscriberProductLabelIsOptionalAndDoesNotReplaceTheRole()
    {
        var engine = CreateDomain(RegistryModelKind.Endpoint);
        await Send(engine, RegistryAction.Replace, "/endpoints/labeled",
            """{"usage":["subscriber"],"labels":{"product":"ExampleSubscriptions"}}""");
        await Send(engine, RegistryAction.Replace, "/endpoints/plain", """{"usage":["subscriber"]}""");
        var entries = (await Send(engine, RegistryAction.Read, "/endpoints")).Metadata!.RootElement;
        var selected = entries.EnumerateObject().Single(item => item.Value.TryGetProperty("labels", out var labels) &&
            labels.TryGetProperty("product", out var product) && product.ValueEquals("ExampleSubscriptions"));
        await Assert.That(selected.Name).IsEqualTo("labeled");
        foreach (var id in new[] { "labeled", "plain" })
        {
            await Assert.That(entries.GetProperty(id).GetProperty("usage")[0].GetString()).IsEqualTo("subscriber");
        }
    }

    [Test]
    [Arguments(false, false, false)]
    [Arguments(false, false, true)]
    [Arguments(false, true, false)]
    [Arguments(false, true, true)]
    [Arguments(true, false, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    public async Task MessageEnvelopeProtocolAndPayloadCanBeDeclaredIndependently(
        bool envelope, bool protocol, bool payload)
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        var metadata = new JsonObject();
        if (envelope)
        {
            metadata["envelope"] = "CloudEvents/1.0";
            metadata["envelopemetadata"] = new JsonObject();
        }
        if (protocol)
        {
            metadata["protocol"] = "HTTP";
            metadata["protocoloptions"] = new JsonObject();
        }
        if (payload)
        {
            metadata["dataschemaformat"] = "JSONSchema/draft-07";
            metadata["dataschema"] = new JsonObject { ["type"] = "object" };
        }

        var created = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", metadata.ToJsonString());
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        var retained = created.Metadata!.RootElement;
        await Assert.That(retained.TryGetProperty("envelope", out _)).IsEqualTo(envelope);
        await Assert.That(retained.TryGetProperty("envelopemetadata", out _)).IsEqualTo(envelope);
        await Assert.That(retained.TryGetProperty("protocol", out _)).IsEqualTo(protocol);
        await Assert.That(retained.TryGetProperty("protocoloptions", out _)).IsEqualTo(protocol);
        await Assert.That(retained.TryGetProperty("dataschemaformat", out _)).IsEqualTo(payload);
        await Assert.That(retained.TryGetProperty("dataschema", out _)).IsEqualTo(payload);
    }

    [Test]
    public async Task MessageConditionalOptionsAlreadyHaveObjectShape()
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"protocol":"HTTP","protocoloptions":[]}"""), "invalid_attribute");
        var unchanged = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(unchanged.GetProperty("messagegroupscount").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("AMQP/1.0")]
    [Arguments("MQTT/3.1.1")]
    [Arguments("MQTT/5.0")]
    [Arguments("KAFKA")]
    [Arguments("NATS")]
    public async Task MessageProtocolSelectionRequiresOptionsBeforePublishing(string protocol)
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            $$$"""{"protocol":"{{{protocol}}}"}"""), "invalid_attribute");
        var unchanged = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(unchanged.GetProperty("messagegroupscount").GetInt32()).IsEqualTo(0);
        await Assert.That(unchanged.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);

        var created = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            $$$"""{"protocol":"{{{protocol}}}","protocoloptions":{}}""");
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(created.Metadata!.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
        await Assert.That(created.Metadata.RootElement.GetProperty("protocoloptions").GetRawText()).IsEqualTo("{}");
    }

    [Test]
    public async Task MessageEnvelopeSelectionRequiresMetadataBeforePublishing()
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"envelope":"CloudEvents/1.0"}"""), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var valid = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"envelope":"CloudEvents/1.0","envelopemetadata":{}}""");
        await Assert.That(valid.Metadata!.RootElement.GetProperty("envelopemetadata").GetRawText()).IsEqualTo("{}");

        var custom = Create("""
            {"groups":{"messagegroups":{"singular":"messagegroup","resources":{"messages":{
              "singular":"message","hasdocument":false,"attributes":{"envelope":{"type":"string"},"protocol":{"type":"string"}}
            }}}}}
            """);
        var ordinary = await Send(custom, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"envelope":"CloudEvents/1.0","protocol":"HTTP"}""");
        await Assert.That(ordinary.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(ordinary.Metadata!.RootElement.TryGetProperty("envelopemetadata", out _)).IsFalse();
        await Assert.That(ordinary.Metadata.RootElement.TryGetProperty("protocoloptions", out _)).IsFalse();
    }

    [Test]
    [Arguments("""{"dataschema":{"type":"object"}}""", """{"dataschemaformat":"JSONSchema/draft-07","dataschema":{"type":"object"}}""")]
    [Arguments("""{"dataschemauri":"https://schemas.example/a.json"}""", """{"dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}""")]
    [Arguments("""{"dataschemaformat":"JSONSchema/draft-07","dataschema":{},"dataschemauri":"https://schemas.example/a.json"}""",
        """{"dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}""")]
    public async Task MessageSchemaDeclarationsAreValidatedAtomically(string invalid, string valid)
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", invalid), "invalid_attribute");
        await AssertEmptyMessageRegistry(engine);
        var created = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", valid);
        await Assert.That(created.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(created.Metadata!.RootElement.GetProperty("dataschemaformat").GetString()).IsEqualTo("JSONSchema/draft-07");

        var before = (await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m",
            """{"dataschemaformat":null}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
    }

    [Test]
    public async Task EnvelopeSchemaDeclarationsMustAgreeWithMessageSchemaUri()
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"dataschema":{"value":"https://schemas.example/b.json"}},
             "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}
            """), "invalid_attribute");
        await AssertEmptyMessageRegistry(engine);
        var accepted = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"envelope":"CloudEvents/1.0","envelopemetadata":{"dataschema":{"value":"https://schemas.example/a.json"}},
             "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://schemas.example/a.json"}
            """);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("envelopemetadata").GetProperty("dataschema")
            .GetProperty("value").GetString()).IsEqualTo("https://schemas.example/a.json");
    }

    [Test]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g", """{"envelope":""}""", """{"envelope":"CloudEvents/1.0"}""", "envelope", "CloudEvents/1.0")]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g", """{"protocol":""}""", """{"protocol":"MQTT/5.0"}""", "protocol", "MQTT/5.0")]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g/messages/m", """{"dataschemaformat":""}""", """{"dataschemaformat":"JSONSchema/draft-07"}""", "dataschemaformat", "JSONSchema/draft-07")]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g/messages/m", """{"dataschemaformat":"JSONSchema"}""", """{"dataschemaformat":"JSONSchema/draft-07"}""", "dataschemaformat", "JSONSchema/draft-07")]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g/messages/m", """{"dataschemaformat":"/R2"}""", """{"dataschemaformat":"VendorSchema/R2"}""", "dataschemaformat", "VendorSchema/R2")]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g/messages/m", """{"dataschemaformat":"VendorSchema/"}""", """{"dataschemaformat":"VendorSchema/R2"}""", "dataschemaformat", "VendorSchema/R2")]
    [Arguments(RegistryModelKind.Message, "/messagegroups/g/messages/m",
        """{"envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"description":""}}}""",
        """{"envelope":"CloudEvents/1.0","envelopemetadata":{"subject":{"description":" "}}}""", "envelopemetadata/subject/description", " ")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e", """{"usage":["producer"],"channel":""}""",
        """{"usage":["producer"],"channel":" "}""", "channel", " ")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e", """{"usage":["producer"],"envelope":""}""",
        """{"usage":["producer"],"envelope":"CloudEvents"}""", "envelope", "CloudEvents")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e", """{"usage":["producer"],"protocol":""}""",
        """{"usage":["producer"],"protocol":"HTTP"}""", "protocol", "HTTP")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"type":""}]}}""",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"type":"APIKey"}]}}""", "protocoloptions/authorization/0/type", "APIKey")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"type":"SASL","mechanism":""}]}}""",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"type":"SASL","mechanism":"PLAIN"}]}}""", "protocoloptions/authorization/0/mechanism", "PLAIN")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"resourceuri":""}]}}""",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"resourceuri":"scope"}]}}""", "protocoloptions/authorization/0/resourceuri", "scope")]
    [Arguments(RegistryModelKind.Endpoint, "/endpoints/e",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"authorityuri":""}]}}""",
        """{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"authorityuri":"auth"}]}}""", "protocoloptions/authorization/0/authorityuri", "auth")]
    public async Task DomainStringConstraintsRejectOnlyOwnedFields(
        RegistryModelKind kind, string path, string invalid, string valid, string field, string expected)
    {
        var engine = CreateDomain(kind);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, path, invalid), "invalid_attribute");
        var empty = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(empty.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        var accepted = await Send(engine, RegistryAction.Replace, path, valid);
        var value = accepted.Metadata!.RootElement;
        foreach (var component in field.Split('/'))
        {
            value = value.ValueKind == System.Text.Json.JsonValueKind.Array
                ? value[int.Parse(component, System.Globalization.CultureInfo.InvariantCulture)] : value.GetProperty(component);
        }
        await Assert.That(value.GetString()).IsEqualTo(expected);
    }

    [Test]
    public async Task DomainStringsLeaveOrdinaryCustomModelsAndInlineSchemasUntouched()
    {
        var custom = Create("""
            {"groups":{"messagegroups":{"singular":"messagegroup","attributes":{"envelope":{"type":"string"},"protocol":{"type":"string"}},
              "resources":{"messages":{"singular":"message","hasdocument":false,
                "attributes":{"dataschemaformat":{"type":"string"},"dataschema":{"type":"any"}}}}},
              "endpoints":{"singular":"endpoint","attributes":{"channel":{"type":"string"},"envelope":{"type":"string"},"protocol":{"type":"string"}}}}}
            """);
        var group = await Send(custom, RegistryAction.Replace, "/messagegroups/g", """{"envelope":"","protocol":""}""");
        await Assert.That(group.Metadata!.RootElement.GetProperty("envelope").GetString()).IsEqualTo("");
        var endpoint = await Send(custom, RegistryAction.Replace, "/endpoints/e", """{"channel":"","envelope":"","protocol":""}""");
        await Assert.That(endpoint.Metadata!.RootElement.GetProperty("channel").GetString()).IsEqualTo("");

        var engine = CreateDomain(RegistryModelKind.Message);
        var message = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"description":"","dataschemaformat":"JSONSchema/draft-07",
             "dataschema":{"description":"","properties":{"protocol":{"const":""}}}}
            """);
        await Assert.That(message.Metadata!.RootElement.GetProperty("description").GetString()).IsEqualTo("");
        await Assert.That(message.Metadata.RootElement.GetProperty("dataschema").GetRawText())
            .IsEqualTo("""{"description":"","properties":{"protocol":{"const":""}}}""");
    }

    [Test]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"method":"two words"}}""",
        """{"protocol":"HTTP","protocoloptions":{"method":"MY-METHOD"}}""")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"bad name","value":"x"}]}}""",
        """{"protocol":"HTTP","protocoloptions":{"headers":[{"name":"X-Name","value":"x"}]}}""")]
    [Arguments("""{"protocol":"KAFKA","protocoloptions":{"key":"a","key_binary":"YQ=="}}""",
        """{"protocol":"KAFKA","protocoloptions":{"key_binary":"YQ=="}}""")]
    [Arguments("""{"protocol":"MQTT/5.0","protocoloptions":{"correlation_data":"id","correlation_data_binary":"YQ=="}}""",
        """{"protocol":"MQTT/5.0","protocoloptions":{"correlation_data":"order {id}"}}""")]
    public async Task MessageProtocolConstraintsHaveNearestValidCounterparts(string invalid, string valid)
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", invalid), "invalid_attribute");
        await AssertEmptyMessageRegistry(engine);
        var accepted = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", valid);
        await Assert.That(accepted.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("protocol").GetString())
            .IsEqualTo(RegistryJson.Parse(valid).RootElement.GetProperty("protocol").GetString());
    }

    [Test]
    [Arguments("{+topic}")]
    [Arguments("{topic.part}")]
    [Arguments("{topic*}")]
    [Arguments("{topic:2}")]
    public async Task MessageTemplatesRequireLevelOneWithoutRestrictingCore(string invalid)
    {
        var metadata = $$$"""{"protocol":"NATS","protocoloptions":{"subject":"{{{invalid}}}"}}""";
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", metadata), "invalid_attribute");
        await AssertEmptyMessageRegistry(engine);
        var accepted = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"protocol":"NATS","protocoloptions":{"subject":"orders.{tenant}.created"}}""");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("protocoloptions").GetProperty("subject").GetString())
            .IsEqualTo("orders.{tenant}.created");
    }

    [Test]
    [Arguments("""{"datacontenttype":"not a media type"}""")]
    [Arguments("""{"datacontenttype":"*/*"}""")]
    [Arguments("""{"datacontenttype":"text/*"}""")]
    [Arguments("""{"datacontenttype":"application/json","protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"application/xml"}]}}""")]
    [Arguments("""{"datacontenttype":"application/example; profile=A","protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"APPLICATION/EXAMPLE; PROFILE=a"}]}}""")]
    [Arguments("""{"datacontenttype":"application/json","envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},"envelopemetadata":{"datacontenttype":{"value":"application/xml"}}}""")]
    public async Task MessageContentTypesRespectSyntaxAndDuplicateSemantics(string invalid)
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", invalid), "invalid_attribute");
        await AssertEmptyMessageRegistry(engine);
        var valid = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"datacontenttype":"text/plain; charset=utf-8","envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"},
             "envelopemetadata":{"datacontenttype":{"value":"TEXT/Plain; CharSet=\"utf-8\""}},
             "protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"Text/Plain; CHARSET=utf-8"}]}}
            """);
        await Assert.That(valid.Metadata!.RootElement.GetProperty("datacontenttype").GetString()).IsEqualTo("text/plain; charset=utf-8");
    }

    [Test]
    public async Task StructuredEnvelopeAndPayloadTypesRemainDistinct()
    {
        var engine = CreateDomain(RegistryModelKind.Message);
        var value = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"datacontenttype":"application/cloudevents+json","envelope":"CloudEvents/1.0",
             "envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"},
             "envelopemetadata":{"datacontenttype":{"value":"application/json"}},
             "protocol":"HTTP","protocoloptions":{"headers":[{"name":"Content-Type","value":"application/cloudevents+json"}]}}
            """);
        await Assert.That(value.Metadata!.RootElement.GetProperty("datacontenttype").GetString()).IsEqualTo("application/cloudevents+json");
        await Assert.That(value.Metadata.RootElement.GetProperty("envelopemetadata").GetProperty("datacontenttype").GetProperty("value").GetString())
            .IsEqualTo("application/json");
    }

    [Test]
    public async Task EndpointEnvelopeOptionsRespectBinaryFormatConstraint()
    {
        var engine = CreateDomain(RegistryModelKind.Endpoint);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/endpoints/e", """
            {"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary","format":"application/json"}}
            """), "invalid_attribute");
        var empty = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(empty.GetProperty("endpointscount").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
        await Send(engine, RegistryAction.Replace, "/endpoints/e",
            """{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"}}""");
        var before = (await Send(engine, RegistryAction.Read, "/endpoints/e")).Metadata!.RootElement.GetRawText();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/endpoints/e",
            """{"envelopeoptions":{"mode":"binary","format":"application/json"}}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/endpoints/e")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var valid = await Send(engine, RegistryAction.Patch, "/endpoints/e",
            """{"envelopeoptions":{"mode":"structured","format":"application/json"}}""");
        await Assert.That(valid.Metadata!.RootElement.GetProperty("envelopeoptions").GetProperty("format").GetString()).IsEqualTo("application/json");
    }

    [Test]
    [Arguments("""{"usage":["producer"],"protocol":"HTTP","protocoloptions":{"endpoints":[{"uri":"ftp://example.test"}]}}""")]
    [Arguments("""{"usage":["consumer"],"protocol":"AMQP/1.0","protocoloptions":{"endpoints":[{"uri":"https://example.test"}]}}""")]
    [Arguments("""{"usage":["producer"],"protocol":"MQTT/3.1.1","protocoloptions":{"topic":"a/#","topicfilter":"a/+"}}""")]
    [Arguments("""{"usage":["producer"],"protocol":"MQTT/5.0","protocoloptions":{"topic":"a/#","topicfilter":"a/+","sharedsubscriptiongroup":"$share/a"}}""")]
    [Arguments("""{"usage":["consumer"],"protocol":"KAFKA","protocoloptions":{"autooffsetreset":"earliest"}}""")]
    [Arguments("""{"usage":["producer"],"protocol":"NATS","protocoloptions":{"subject":"a.*","subjectfilter":"a.>","queuegroup":"q"}}""")]
    public async Task EndpointApplicationProtocolSemanticsRemainClientOwned(string metadata)
    {
        var engine = CreateDomain(RegistryModelKind.Endpoint);
        var accepted = await Send(engine, RegistryAction.Replace, "/endpoints/e", metadata);
        await Assert.That(accepted.Kind).IsEqualTo(RegistryResultKind.Created);
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("protocol").GetString())
            .IsEqualTo(RegistryJson.Parse(metadata).RootElement.GetProperty("protocol").GetString());
    }

    [Test]
    [Arguments("/messagegroups/g/messages/not-schema")]
    [Arguments("/schemagroups/g")]
    [Arguments("/schemagroups/g/schemas/s/versions/1")]
    [Arguments("/schemagroups/g/schemas/s/meta")]
    public async Task MessageSchemaReferencesRequireSchemaResources(string xid)
    {
        var engine = CreateDomain(RegistryModelKind.CloudEvents);
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            $$$"""{"dataschemaxid":"{{{xid}}}"}"""), "invalid_attribute");
        await AssertEmptyMessageRegistry(engine);
        var accepted = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            """{"dataschemaxid":"/schemagroups/not-created/schemas/future"}""");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("dataschemaxid").GetString())
            .IsEqualTo("/schemagroups/not-created/schemas/future");
    }

    [Test]
    public async Task MessageSchemaReferencesPreserveLocalResourceIdentity()
    {
        var engine = CreateDomain(RegistryModelKind.CloudEvents);
        var schema = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/s$details",
            """{"format":"JSONSchema/draft-07","schema":{"type":"object"}}""");
        var self = schema.Metadata!.RootElement.GetProperty("self").GetString()!;
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        await ExpectCode(() => Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """
            {"dataschemaxid":"/schemagroups/g/schemas/s","dataschemaformat":"JSONSchema/draft-07",
             "dataschemauri":"https://unrelated.example/s"}
            """), "invalid_attribute");
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        var accepted = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m",
            $$$"""{"dataschemaxid":"/schemagroups/g/schemas/s","dataschemaformat":"JSONSchema/draft-07","dataschemauri":"{{{self}}}"}""");
        await Assert.That(accepted.Metadata!.RootElement.GetProperty("dataschemauri").GetString()).IsEqualTo(self);
        var before = (await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText();
        await ExpectCode(() => Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m",
            """{"dataschemauri":"https://unrelated.example/other"}"""), "invalid_attribute");
        await Assert.That((await Send(engine, RegistryAction.Read, "/messagegroups/g/messages/m")).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
    }

    [Test]
    public async Task LocalSchemaSelfRejectsAddedFragmentsAtomicallyAcrossRestart()
    {
        var store = new InMemoryRegistryPersistence();
        var engine = CreateDomain(RegistryModelKind.CloudEvents, store);
        var schema = await Send(engine, RegistryAction.Replace, "/schemagroups/g/schemas/s$details",
            """{"format":"JSONSchema/draft-07","schema":{"definitions":{"Event":{"type":"object"}}}}""");
        var self = schema.Metadata!.RootElement.GetProperty("self").GetString()!;
        const string path = "/messagegroups/g/messages/m";
        string Metadata(string reference) => new System.Text.Json.Nodes.JsonObject
        {
            ["dataschemaxid"] = "/schemagroups/g/schemas/s",
            ["dataschemaformat"] = "JSONSchema/draft-07",
            ["dataschemauri"] = reference
        }.ToJsonString();
        var selected = self + "#/definitions/Event";
        var created = await Send(engine, RegistryAction.Replace, path, Metadata(self));
        await Assert.That(created.Metadata!.RootElement.GetProperty("dataschemauri").GetString()).IsEqualTo(self);
        var before = (await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText();
        var events = (await engine.ReadEventBatchesAsync(Writer())).Count;
        foreach (var reference in new[] { selected, self + "#", self + "?other=1#/definitions/Event", "https://other.example/s#/definitions/Event" })
        {
            await ExpectCode(() => Send(engine, RegistryAction.Patch, path, Metadata(reference)), "invalid_attribute");
            await Assert.That((await Send(engine, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
            await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(events);
        }
        var restarted = CreateDomain(RegistryModelKind.CloudEvents, store);
        await Assert.That((await Send(restarted, RegistryAction.Read, path)).Metadata!.RootElement.GetRawText()).IsEqualTo(before);
        var uriOnly = await Send(restarted, RegistryAction.Patch, path,
            $$"""{"dataschemaxid":null,"dataschemauri":"{{selected}}"}""");
        await Assert.That(uriOnly.Metadata!.RootElement.GetProperty("dataschemauri").GetString()).IsEqualTo(selected);
    }

    [Test]
    public async Task DomainValidationRunsAfterReadonlyInputHasBeenIgnored()
    {
        var engine = Create("""
            {"groups":{"messagegroups":{"singular":"messagegroup","resources":{"messages":{
              "singular":"message","hasdocument":false,
              "modelcompatiblewith":"https://xregistry.io/xreg/domains/message/specs/model.json",
              "attributes":{"dataschemaformat":{"type":"string","readonly":true,"required":true,"default":"JSONSchema/draft-07"}}
            }}}}}
            """);
        var created = await Send(engine, RegistryAction.Replace, "/messagegroups/g/messages/m", """{"dataschemaformat":""}""");
        await Assert.That(created.Metadata!.RootElement.GetProperty("dataschemaformat").GetString()).IsEqualTo("JSONSchema/draft-07");
        var patched = await Send(engine, RegistryAction.Patch, "/messagegroups/g/messages/m", """{"dataschemaformat":null}""");
        await Assert.That(patched.Metadata!.RootElement.GetProperty("dataschemaformat").GetString()).IsEqualTo("JSONSchema/draft-07");
    }

    private static async Task AssertEmptyMessageRegistry(RegistryEngine engine)
    {
        var root = (await Send(engine, RegistryAction.Read, "/")).Metadata!.RootElement;
        await Assert.That(root.GetProperty("messagegroupscount").GetInt32()).IsEqualTo(0);
        await Assert.That(root.GetProperty("epoch").GetInt32()).IsEqualTo(0);
        await Assert.That((await engine.ReadEventBatchesAsync(Writer())).Count).IsEqualTo(0);
    }

    internal static RegistryEngine CreateDomain(RegistryModelKind kind, IRegistryPersistence? persistence = null,
        IRegistryAuthorizationPolicy? policy = null) =>
        new(new RegistryEngineOptions
        {
            RegistryId = "message-endpoint-runtime",
            PublicRoot = new Uri("https://registry.example/catalog"),
            Model = BuiltInRegistryModels.Compile(kind),
            AllowAnonymousReads = true
        }, persistence ?? new InMemoryRegistryPersistence(), policy ?? new PermitPolicy());
}
