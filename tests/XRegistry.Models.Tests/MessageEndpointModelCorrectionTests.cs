// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;

namespace XRegistry.Models.Tests;

public class MessageEndpointModelCorrectionTests
{
    [Test]
    public async Task BaseMessageUsesTheCanonicalSpecificationNameAndPreservesItsTarget()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
        var attributes = model.Groups["messagegroups"].Resources["messages"].Attributes;
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"basemessage":"/messagegroups/g/messages/base"}"""), attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });

        await Assert.That(result.Metadata.RootElement.GetProperty("basemessage").GetString()).IsEqualTo("/messagegroups/g/messages/base");
        await Assert.That(attributes["basemessage"].Target).IsEqualTo("/messagegroups/messages[/versions]");
        await Assert.That(attributes.ContainsKey("basemessageuri")).IsFalse();
    }

    [Test]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"status":"204"}}""", "status", JsonValueKind.String, "204")]
    [Arguments("""{"protocol":"HTTP","protocoloptions":{"query":[{"name":"foo","value":"bar"}]}}""", "query", JsonValueKind.Array, "[{\"name\":\"foo\",\"value\":\"bar\"}]")]
    [Arguments("""{"protocol":"NATS","protocoloptions":{"subject":"orders","reply-to":"replies"}}""", "reply-to", JsonValueKind.String, "replies")]
    public async Task CompiledProtocolDeclarationsMatchTheNormativeFieldNamesAndShapes(
        string input, string field, JsonValueKind kind, string expected)
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse(input),
            model.Groups["messagegroups"].Resources["messages"].Attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });
        var actual = result.Metadata.RootElement.GetProperty("protocoloptions").GetProperty(field);

        await Assert.That(actual.ValueKind).IsEqualTo(kind);
        await Assert.That(kind == JsonValueKind.String ? actual.GetString() : actual.GetRawText()).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{"foo":"bar"}""", "/protocoloptions/query")]
    [Arguments("{}", "/protocoloptions/query")]
    [Arguments("\"foo=bar\"", "/protocoloptions/query")]
    [Arguments("[null]", "/protocoloptions/query/0")]
    public async Task CompiledHttpQueryDeclarationsRejectMapsScalarsAndNullItems(string query, string path)
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
        var failure = await Assert.That(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"protocol":"HTTP","protocoloptions":{"query":""" + query + "}}"),
            model.Groups["messagegroups"].Resources["messages"].Attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected a typed HTTP query diagnostic.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    public async Task QueryItemShapeIsCheckedAtTheMessageDeclarationBoundary()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
        var validated = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"protocol":"HTTP","protocoloptions":{"query":["text"]}}"""),
            model.Groups["messagegroups"].Resources["messages"].Attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });
        var error = await Assert.That(() => RegistryDomainRules.CompleteMessageMetadata(validated.Metadata)).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Path).IsEqualTo("/protocoloptions/query/0");
    }

    [Test]
    public async Task AmqpSubjectRequiredDeclarationDefaultsToFalseRatherThanCloudEventsRules()
    {
        var metadata = RegistryDomainRules.CompleteMessageMetadata(RegistryJson.Parse(
            """{"protocol":"AMQP/1.0","protocoloptions":{"properties":{"subject":{"value":"orders"}}}}"""))
            .RootElement.GetProperty("protocoloptions").GetProperty("properties");

        await Assert.That(metadata.GetProperty("subject").GetProperty("required").GetBoolean()).IsFalse();
        await Assert.That(metadata.GetProperty("subject").GetProperty("value").GetString()).IsEqualTo("orders");
    }

    [Test]
    public async Task EndpointMessageGroupsReferencesNameGroupsRatherThanMessages()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Endpoint);
        var attributes = model.Groups["endpoints"].Attributes;
        await Assert.That(attributes["messagegroups"].Item!.Target).IsEqualTo("/messagegroups");
        var result = RegistryMetadataValidator.Validate(RegistryJson.Parse("""{"messagegroups":["/messagegroups/orders"]}"""),
            attributes, new() { Mode = RegistryMetadataMode.ClientInput, Model = model });
        await Assert.That(result.Metadata.RootElement.GetProperty("messagegroups")[0].GetString()).IsEqualTo("/messagegroups/orders");
        await Assert.That(result.Obligations.Count).IsEqualTo(1);
        await Assert.That(result.Obligations[0].Kind).IsEqualTo("target");
    }

    [Test]
    public async Task MediaEndpointMessageGroupReferencesUseCorrectedGroupType()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var attributes = model.Groups["endpoints"].Attributes;
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"messagegroups":["/messagegroups/orders"]}"""), attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });

        await Assert.That(attributes["messagegroups"].Item!.Target).IsEqualTo("/messagegroups");
        await Assert.That(result.Metadata.RootElement.GetProperty("messagegroups")[0].GetString())
            .IsEqualTo("/messagegroups/orders");
        await Assert.That(result.Obligations.Count).IsEqualTo(1);
        await Assert.That(result.Obligations[0].Kind).IsEqualTo("target");
        await Assert.That(result.Obligations[0].Path).IsEqualTo("/messagegroups/0");
    }

    [Test]
    public async Task MediaEndpointMessageGroupReferencesRejectMessageResources()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var attributes = model.Groups["endpoints"].Attributes;
        var failure = await Assert.That(() => RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"messagegroups":["/messagegroups/orders/messages/created"]}"""), attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an invalid Message Group target diagnostic.");

        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/messagegroups/0");
    }

    [Test]
    public async Task MediaEndpointMessageGroupReferencesPreserveExternalUris()
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var attributes = model.Groups["endpoints"].Attributes;
        var result = RegistryMetadataValidator.Validate(
            RegistryJson.Parse("""{"messagegroups":["https://registry.example/messagegroups/orders"]}"""), attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });

        await Assert.That(result.Metadata.RootElement.GetProperty("messagegroups")[0].GetString())
            .IsEqualTo("https://registry.example/messagegroups/orders");
        await Assert.That(result.Obligations.Any(static obligation => obligation.Kind == "target")).IsFalse();
    }

    [Test]
    public async Task MediaEndpointGroupTargetPreservesSourceAndCapturedModel()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Media);
        using var stream = typeof(BuiltInRegistryModels).Assembly.GetManifestResourceStream(
            "XRegistry.Models.BuiltIn.media-endpoints-endpoint-source.json")
            ?? throw new InvalidOperationException("The Media Endpoint source snapshot is missing.");
        using var snapshot = JsonDocument.Parse(stream);
        using var historicalStream = typeof(BuiltInRegistryModels).Assembly.GetManifestResourceStream(
            "XRegistry.Models.BuiltIn.media-endpoints-endpoint-source-legacy.json")
            ?? throw new InvalidOperationException("The historical Media Endpoint source snapshot is missing.");
        using var historicalSnapshot = JsonDocument.Parse(historicalStream);
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var captured = RegistryModel.CompileCaptured(model.Source, model.ResolvedSource,
            new() { SourceUri = new Uri("https://xregistry.invalid/spec/workingdrafts/models/media-endpoints/model.json") });

        await Assert.That(model.Source.RootElement.GetRawText()).IsEqualTo(source.RootElement.GetRawText());
        await Assert.That(snapshot.RootElement.GetProperty("groups").GetProperty("endpoints")
            .GetProperty("attributes").GetProperty("messagegroups").GetProperty("item")
            .GetProperty("target").GetString()).IsEqualTo("/messagegroups");
        await Assert.That(historicalSnapshot.RootElement.GetProperty("groups").GetProperty("endpoints")
            .GetProperty("attributes").GetProperty("messagegroups").GetProperty("item")
            .GetProperty("target").GetString()).IsEqualTo("/messagegroups/messages");
        await Assert.That(model.ResolvedSource.RootElement.GetProperty("groups").GetProperty("endpoints")
            .GetProperty("attributes").GetProperty("messagegroups").GetProperty("item")
            .GetProperty("target").GetString()).IsEqualTo("/messagegroups");
        await Assert.That(captured.Groups["endpoints"].Attributes["messagegroups"].Item!.Target)
            .IsEqualTo("/messagegroups");
        await Assert.That(captured.Groups["endpoints"].Annotations.ModelVersion).IsEqualTo("1.0-rc4");
    }

    [Test]
    [Arguments("HTTP", "method", "POST")]
    [Arguments("http", "status", "201")]
    [Arguments("hTtP", "method", "PUT")]
    public async Task CanonicalHttpSelectorAdmitsTypedProtocolOptions(string protocol, string field, string value)
    {
        var metadata = RegistryJson.Parse(
            "{\"protocol\":" + JsonSerializer.Serialize(protocol, ModelsTestJsonContext.Default.String) +
            ",\"protocoloptions\":{\"headers\":[{\"name\":\"content-type\",\"value\":\"application/json\"}],\"query\":[{\"name\":\"tenant\",\"value\":\"north\"}],\"path\":\"/orders/{orderid}\",\"" +
            field + "\":" + JsonSerializer.Serialize(value, ModelsTestJsonContext.Default.String) + "}}");
        var authoredOptions = metadata.RootElement.GetProperty("protocoloptions").GetRawText();
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
        var result = RegistryMetadataValidator.Validate(metadata,
            model.Groups["messagegroups"].Resources["messages"].Attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });

        await Assert.That(result.Metadata.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);
        await Assert.That(result.Metadata.RootElement.GetProperty("protocoloptions").GetRawText())
            .IsEqualTo(authoredOptions);
        await Assert.That(result.Metadata.RootElement.GetProperty("protocoloptions")
            .GetProperty("path").GetString()).IsEqualTo("/orders/{orderid}");
        await Assert.That(result.Metadata.RootElement.GetProperty("protocoloptions")
            .GetProperty(field).GetString()).IsEqualTo(value);
    }

    [Test]
    [Arguments("HTTP")]
    [Arguments("http")]
    public async Task CanonicalHttpSelectorRejectsInvalidTypedPath(string protocol)
    {
        var metadata = RegistryJson.Parse(
            "{\"protocol\":" + JsonSerializer.Serialize(protocol, ModelsTestJsonContext.Default.String) +
            ",\"protocoloptions\":{\"headers\":[],\"query\":[{\"name\":\"tenant\",\"value\":\"north\"}],\"path\":17,\"method\":\"POST\"}}");
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);

        var failure = await Assert.That(() => RegistryMetadataValidator.Validate(metadata,
            model.Groups["messagegroups"].Resources["messages"].Attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an invalid typed Message HTTP path diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/path");
    }

    [Test]
    [Arguments("HTTP/1.1")]
    [Arguments("HTTP/2")]
    [Arguments("hTtP/2")]
    [Arguments("HTTP/3")]
    public async Task BuiltInMessageModelDoesNotInventOptionsForVersionedCustomSelectors(string protocol)
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Message);
        var attributes = model.Groups["messagegroups"].Resources["messages"].Attributes;
        var selector = JsonSerializer.Serialize(protocol, ModelsTestJsonContext.Default.String);
        var admitted = RegistryMetadataValidator.Validate(RegistryJson.Parse(
            """{"protocol":""" + selector + "}"), attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model });
        await Assert.That(admitted.Metadata.RootElement.GetProperty("protocol").GetString()).IsEqualTo(protocol);

        var failure = await Assert.That(() => RegistryMetadataValidator.Validate(RegistryJson.Parse(
            """{"protocol":""" + selector + ""","protocoloptions":{"path":17}}"""), attributes,
            new() { Mode = RegistryMetadataMode.ClientInput, Model = model })).Throws<RegistryException>()
            ?? throw new InvalidOperationException("Expected an undeclared protocol option diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("unknown_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions");
    }
}
