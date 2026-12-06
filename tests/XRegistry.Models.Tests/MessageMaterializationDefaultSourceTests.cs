// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class MessageMaterializationDefaultSourceTests
{
    [Test]
    public async Task ModelDefaultEnvelopeProvidesTheSourceForImpliedDeclarations()
    {
        var definition = new MessageDefinition(
            RegistryJson.Parse("""{"envelopemetadata":{}}"""),
            new Uri("https://registry.example/message"),
            model: ModelWithDefaults(("envelope", "CloudEvents/1.0")));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("envelope").GetString()).IsEqualTo("CloudEvents/1.0");
        await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("specversion").GetProperty("value").GetString())
            .IsEqualTo("1.0");
        await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("id").GetProperty("required").GetBoolean())
            .IsTrue();
        await Assert.That(result.PropertySources["/envelope"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/specversion/value"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/id/required"]).IsEqualTo(definition);
    }

    [Test]
    public async Task ModelDefaultSchemaUriProvidesTheSourceForTheInferredEnvelopeSchema()
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},
             "dataschemaformat":"JSONSchema/draft-07"}
            """), new Uri("https://registry.example/message"),
            model: ModelWithDefaults(("dataschemauri", "https://schemas.example/default")));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Constraints.DataSchemaUri).IsEqualTo("https://schemas.example/default");
        await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("dataschema").GetProperty("value").GetString())
            .IsEqualTo("https://schemas.example/default");
        await Assert.That(result.PropertySources["/dataschemauri"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/dataschema/value"]).IsEqualTo(definition);
        await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "message_schema_uri")).IsFalse();
    }

    [Test]
    public async Task ModelDefaultSchemaFormatProvidesTheSourceForTheInferredContentType()
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},
             "dataschemauri":"https://schemas.example/schema"}
            """), new Uri("https://registry.example/message"),
            model: ModelWithDefaults(("dataschemaformat", "JSONSchema/draft-07")));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("dataschemaformat").GetString()).IsEqualTo("JSONSchema/draft-07");
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        await Assert.That(result.PropertySources["/dataschemaformat"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/datacontenttype/value"]).IsEqualTo(definition);
        await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "message_payload_content_type")).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelDefaultCustomFormatUsesOnlyAnExplicitCallerMapping(bool provideMapping)
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{}}
            """), new Uri("https://registry.example/message"),
            model: ModelWithDefaults(("dataschemaformat", "Custom/1")));
        var calls = 0;
        Func<string, string?>? mapping = provideMapping ? format =>
        {
            calls++;
            if (format != "Custom/1")
            {
                throw new InvalidOperationException("The mapper received an unexpected schema format.");
            }
            return "application/x-example";
        }
        : null;

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition,
            options: new() { PayloadContentTypeResolver = mapping });

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(calls).IsEqualTo(provideMapping ? 1 : 0);
        await Assert.That(result.PropertySources["/dataschemaformat"]).IsEqualTo(definition);
        if (provideMapping)
        {
            await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/x-example");
            await Assert.That(result.PropertySources["/envelopemetadata/datacontenttype/value"]).IsEqualTo(definition);
            await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "message_payload_content_type")).IsFalse();
        }
        else
        {
            await Assert.That(result.Constraints.PayloadContentType).IsNull();
            await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "message_payload_content_type")).IsTrue();
        }
    }

    [Test]
    public async Task AnAuthoredContentTypeDoesNotInvokeTheModelDefaultFormatMapper()
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0",
             "envelopemetadata":{"datacontenttype":{"value":"application/x-authored"}}}
            """), new Uri("https://registry.example/message"),
            model: ModelWithDefaults(("dataschemaformat", "Custom/1")));
        var calls = 0;

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition, options: new()
        {
            PayloadContentTypeResolver = _ =>
            {
                calls++;
                return "application/x-unexpected";
            }
        });

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(calls).IsEqualTo(0);
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/x-authored");
        await Assert.That(result.PropertySources["/dataschemaformat"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/datacontenttype/value"]).IsEqualTo(definition);
    }

    [Test]
    public async Task ModelDefaultsAndInheritedSchemaKeepTheirSeparateSourceContexts()
    {
        var baseline = new MessageDefinition(RegistryJson.Parse("""
            {"envelopemetadata":{},"dataschemauri":"https://base.example/schema"}
            """), new Uri("https://base.example/message"));
        var definition = new MessageDefinition(
            RegistryJson.Parse("""{"basemessage":"https://base.example/message"}"""),
            new Uri("https://derived.example/message"),
            model: ModelWithDefaults(("envelope", "CloudEvents/1.0"), ("dataschemaformat", "JSONSchema/draft-07")));
        var calls = 0;

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition, (request, _) =>
        {
            calls++;
            if (request.TargetUri.AbsoluteUri != "https://base.example/message")
            {
                throw new InvalidOperationException("The materializer requested an unexpected definition.");
            }
            return ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline));
        });

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("dataschema").GetProperty("value").GetString())
            .IsEqualTo("https://base.example/schema");
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        await Assert.That(result.PropertySources["/envelopemetadata"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/envelopemetadata/specversion/value"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/dataschema/value"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/envelopemetadata/datacontenttype/value"]).IsEqualTo(definition);
    }

    [Test]
    public async Task InheritedAuthoredValuesOverrideModelDefaultsAndRetainTheirSources()
    {
        var baseline = new MessageDefinition(RegistryJson.Parse("""
            {"envelope":"CloudEvents/1.0","envelopemetadata":{},
             "dataschemaformat":"JSONSchema/draft-07","dataschemauri":"https://base.example/schema"}
            """), new Uri("https://base.example/message"));
        var definition = new MessageDefinition(
            RegistryJson.Parse("""{"basemessage":"https://base.example/message"}"""),
            new Uri("https://derived.example/message"),
            model: ModelWithDefaults(("envelope", "CloudEvents/1.0"), ("dataschemaformat", "Avro/1.9.0"),
                ("dataschemauri", "https://defaults.example/schema")));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition,
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("dataschemaformat").GetString()).IsEqualTo("JSONSchema/draft-07");
        await Assert.That(result.Constraints.DataSchemaUri).IsEqualTo("https://base.example/schema");
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        await Assert.That(result.PropertySources["/envelopemetadata/specversion/value"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/envelopemetadata/dataschema/value"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/envelopemetadata/datacontenttype/value"]).IsEqualTo(baseline);
    }

    [Test]
    public async Task ModelDefaultsReplaceInheritedNullsUsingTheCurrentDefinitionContext()
    {
        var baseline = new MessageDefinition(RegistryJson.Parse("""
            {"envelope":null,"envelopemetadata":{},"dataschemaformat":null,"dataschemauri":null}
            """), new Uri("https://base.example/message"));
        var definition = new MessageDefinition(
            RegistryJson.Parse("""{"basemessage":"https://base.example/message"}"""),
            new Uri("https://derived.example/message"),
            model: ModelWithDefaults(("envelope", "CloudEvents/1.0"), ("dataschemaformat", "JSONSchema/draft-07"),
                ("dataschemauri", "../schema")));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition,
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("envelope").GetString()).IsEqualTo("CloudEvents/1.0");
        await Assert.That(result.Metadata.RootElement.GetProperty("dataschemaformat").GetString()).IsEqualTo("JSONSchema/draft-07");
        await Assert.That(result.Constraints.DataSchemaUri).IsEqualTo("../schema");
        await Assert.That(result.Constraints.EnvelopeMetadata.GetProperty("dataschema").GetProperty("value").GetString())
            .IsEqualTo("../schema");
        await Assert.That(result.Constraints.PayloadContentType).IsEqualTo("application/json");
        await Assert.That(result.PropertySources["/envelope"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/dataschemaformat"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/dataschemauri"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/specversion/value"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/dataschema/value"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/envelopemetadata/datacontenttype/value"]).IsEqualTo(definition);
    }

    [Test]
    public async Task RequiredNullWithoutADefaultIsRejected()
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var source = JsonNode.Parse(packaged.RootElement.GetRawText())!.AsObject();
        source["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!["protocol"]!["required"] = true;
        var model = RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()));
        var definition = new MessageDefinition(RegistryJson.Parse("""{"protocol":null}"""),
            new Uri("https://registry.example/message"), model: model);

        var error = await Assert.That(async () => await MessageDefinitionMaterializer.MaterializeAsync(definition))
            .Throws<RegistryException>();

        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(error.Diagnostic.Path).IsEqualTo("/protocol");
    }

    [Test]
    public async Task OptionalNullWithoutADefaultRemainsAnOverlayValue()
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""{"description":null}"""),
            new Uri("https://registry.example/message"));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);

        await Assert.That(result.IsComplete).IsTrue();
        await Assert.That(result.Metadata.RootElement.GetProperty("description").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(result.PropertySources["/description"]).IsEqualTo(definition);
    }

    [Test]
    public async Task IncompleteChainsDoNotApplyModelDefaultsToNulls()
    {
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"basemessage":"https://base.example/message","envelope":null}
            """), new Uri("https://registry.example/message"),
            model: ModelWithDefaults(("envelope", "CloudEvents/1.0")));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition);

        await Assert.That(result.IsComplete).IsFalse();
        await Assert.That(result.UnresolvedStatus).IsEqualTo(MessageDefinitionSourceStatus.SourceNotConfigured);
        await Assert.That(result.Metadata.RootElement.GetProperty("envelope").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(result.PropertySources["/envelope"]).IsEqualTo(definition);
    }

    [Test]
    public async Task NestedModelDefaultsUseTheAuthoredDefinitionAndOmittedNullsHaveNoSource()
    {
        var baseline = new MessageDefinition(RegistryJson.Parse("""
            {"protocol":"AMQP/1.0","protocoloptions":{"header":{"priority":null,"ttl":null}}}
            """), new Uri("https://base.example/message"));
        var definition = new MessageDefinition(
            RegistryJson.Parse("""{"basemessage":"https://base.example/message"}"""),
            new Uri("https://derived.example/message"));

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition,
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));

        await Assert.That(result.IsComplete).IsTrue();
        var header = result.Metadata.RootElement.GetProperty("protocoloptions").GetProperty("header");
        await Assert.That(header.GetProperty("priority").GetInt32()).IsEqualTo(4);
        await Assert.That(header.GetProperty("durable").GetBoolean()).IsFalse();
        await Assert.That(header.GetProperty("first-acquirer").GetBoolean()).IsFalse();
        await Assert.That(header.GetProperty("delivery-count").GetInt32()).IsEqualTo(0);
        await Assert.That(header.TryGetProperty("ttl", out _)).IsFalse();
        await Assert.That(result.PropertySources["/protocol"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/protocoloptions"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/protocoloptions/header"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/protocoloptions/header/priority"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/protocoloptions/header/durable"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/protocoloptions/header/first-acquirer"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/protocoloptions/header/delivery-count"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources.ContainsKey("/protocoloptions/header/ttl")).IsFalse();
    }

    [Test]
    public async Task PropertySourcesHoldExactlyOneEntryForEachMetadataPointer()
    {
        var baseline = new MessageDefinition(RegistryJson.Parse("""
            {"protocol":"AMQP/1.0","protocoloptions":{"header":{"priority":null,"ttl":null}},"description":null,
             "extension":{"items":[1,{"nested":null}],"a/b~c":true}}
            """), new Uri("https://base.example/message"));
        var definition = new MessageDefinition(RegistryJson.Parse("""
            {"basemessage":"https://base.example/message","extension":{"child":"local"}}
            """), new Uri("https://derived.example/message"), model: MessageMaterializationTests.ExtensionModel());

        var result = await MessageDefinitionMaterializer.MaterializeAsync(definition,
            (_, _) => ValueTask.FromResult(MessageDefinitionSourceResult.Found(baseline)));

        await Assert.That(result.IsComplete).IsTrue();
        var pointers = new HashSet<string>(StringComparer.Ordinal);
        CollectPointers(result.Metadata.RootElement, "", pointers);
        var keys = result.PropertySources.Keys.ToHashSet(StringComparer.Ordinal);
        await Assert.That(pointers.Contains("/protocoloptions/header/delivery-count")).IsTrue();
        await Assert.That(pointers.Contains("/protocoloptions/header/ttl")).IsFalse();
        await Assert.That(pointers.Contains("/extension/items/1/nested")).IsTrue();
        await Assert.That(pointers.Contains("/extension/a~1b~0c")).IsTrue();
        await Assert.That(pointers.Except(keys).ToArray()).IsEmpty();
        await Assert.That(keys.Except(pointers).ToArray()).IsEmpty();
        await Assert.That(result.PropertySources["/description"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/extension/child"]).IsEqualTo(definition);
        await Assert.That(result.PropertySources["/extension/items/1/nested"]).IsEqualTo(baseline);
        await Assert.That(result.PropertySources["/extension/a~1b~0c"]).IsEqualTo(baseline);
    }

    private static void CollectPointers(JsonElement value, string path, HashSet<string> pointers)
    {
        pointers.Add(path);
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                var name = property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                CollectPointers(property.Value, path + "/" + name, pointers);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                CollectPointers(item, path + "/" + index.ToString(CultureInfo.InvariantCulture), pointers);
                index++;
            }
        }
    }

    private static RegistryModel ModelWithDefaults(params (string Name, string Value)[] defaults)
    {
        using var packaged = BuiltInRegistryModels.LoadSource(RegistryModelKind.Message);
        var source = JsonNode.Parse(packaged.RootElement.GetRawText())!.AsObject();
        var attributes = source["groups"]!["messagegroups"]!["resources"]!["messages"]!["attributes"]!;
        foreach (var (name, value) in defaults)
        {
            attributes[name]!["required"] = true;
            attributes[name]!["default"] = value;
        }
        return RegistryModel.Compile(RegistryJson.Parse(source.ToJsonString()));
    }
}
