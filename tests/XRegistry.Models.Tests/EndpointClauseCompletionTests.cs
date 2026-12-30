// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Models.Tests;

public class EndpointClauseCompletionTests
{
    [Test]
    public async Task EndpointSelectorsAndChannelKeepExactStringsWithoutInventingAClosedVocabulary()
    {
        foreach (var field in new[] { "protocol", "envelope", "channel" })
        {
            foreach (var value in new[] { "null", "true", "42", "[]", "{}", "\"\"" })
            {
                var input = RegistryJson.Parse($$"""{"usage":["producer"],"{{field}}":{{value}}}""");
                var failure = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
                    ?? throw new InvalidOperationException("Expected a selector or channel declaration diagnostic.");
                await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
                await Assert.That(failure.Diagnostic.Path).IsEqualTo("/" + field);
            }
        }
        foreach (var field in new[] { "protocol", "envelope" })
        {
            foreach (var value in new[] { "/1", "Vendor/" })
            {
                var input = RegistryJson.Parse($$"""{"usage":["producer"],"{{field}}":"{{value}}"}""");
                var failure = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
                    ?? throw new InvalidOperationException("Expected a nonempty selector component diagnostic.");
                await Assert.That(failure.Diagnostic.Path).IsEqualTo("/" + field);
            }
            foreach (var value in new[] { "Vendor", "Vendor/1.0", "vEnDoR/release-candidate/opaque" })
            {
                var input = RegistryJson.Parse($$"""{"usage":["producer"],"{{field}}":"{{value}}"}""");
                var result = EndpointDefinition.Materialize(input);
                await Assert.That(result.Resolved.RootElement.GetProperty(field).GetString()).IsEqualTo(value);
                await Assert.That(result.Authored.RootElement.GetProperty(field).GetString()).IsEqualTo(value);
            }
        }
        foreach (var value in new[] { "queue 1", "pipeline/stage~1", "a,b|c" })
        {
            var input = RegistryJson.Parse($$"""{"usage":["producer"],"channel":"{{value}}"}""");
            var result = EndpointDefinition.Materialize(input);
            await Assert.That(result.Resolved.RootElement.GetProperty("channel").GetString()).IsEqualTo(value);
            await Assert.That(result.Authored.RootElement.GetProperty("channel").GetString()).IsEqualTo(value);
        }
        var absent = EndpointDefinition.Materialize(RegistryJson.Parse("""{"usage":["producer"]}"""));
        foreach (var field in new[] { "protocol", "envelope", "channel", "envelopeoptions" })
        {
            await Assert.That(absent.Resolved.RootElement.TryGetProperty(field, out _)).IsFalse();
        }
    }

    [Test]
    public async Task DeploymentDefaultsDoNotCoerceNativeKindsOrRewriteDeclarations()
    {
        foreach (var protocol in new[] { "HTTP", "AMQP/1.0", "MQTT/5.0", "NATS", "KAFKA", "Vendor/1" })
        {
            foreach (var value in new[] { "true", "false" })
            {
                var input = RegistryJson.Parse($$$"""
                    {"usage":["producer"],"protocol":"{{{protocol}}}","protocoloptions":{"deployed":{{{value}}}}}
                    """);
                var before = input.RootElement.GetRawText();
                var definition = EndpointDefinition.Materialize(input);
                await Assert.That(definition.IsDeployed).IsEqualTo(value == "true");
                await Assert.That(definition.GetProtocolOption("deployed").GetRawText()).IsEqualTo(value);
                await Assert.That(definition.Resolved.RootElement.GetRawText()).IsEqualTo(before);
                await Assert.That(input.RootElement.GetRawText()).IsEqualTo(before);
            }
            foreach (var value in new[] { "null", "0", "\"true\"", "\"False\"", "[]", "{}" })
            {
                var input = RegistryJson.Parse($$$"""
                    {"usage":["producer"],"protocol":"{{{protocol}}}","protocoloptions":{"deployed":{{{value}}}}}
                    """);
                var failure = await Assert.That(() => EndpointDefinition.Materialize(input)).Throws<RegistryException>()
                    ?? throw new InvalidOperationException("Expected a deployment kind diagnostic.");
                await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
                await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/deployed");
            }
            foreach (var options in new[] { "", ",\"protocoloptions\":{}" })
            {
                var input = RegistryJson.Parse($$"""{"usage":["producer"],"protocol":"{{protocol}}"{{options}}}""");
                var before = input.RootElement.GetRawText();
                var definition = EndpointDefinition.Materialize(input);
                await Assert.That(definition.IsDeployed).IsTrue();
                await Assert.That(definition.Resolved.RootElement.GetRawText()).IsEqualTo(before);
                await Assert.That(input.RootElement.GetRawText()).IsEqualTo(before);
            }
        }
    }

    [Test]
    [Arguments("type")]
    [Arguments("mechanism")]
    [Arguments("resourceuri")]
    [Arguments("authorityuri")]
    public async Task AuthoredAuthorizationStringMembersCannotBecomeOpaqueNullValues(string field)
    {
        var input = RegistryJson.Parse($$$"""
            {"usage":["producer"],"protocol":"HTTP","protocoloptions":{"authorization":[{"{{{field}}}":null}]}}
            """);
        var failure = await Assert.That(() => EndpointDefinition.ValidateAuthored(input))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected the declared authorization string kind.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo("/protocoloptions/authorization/0/" + field);
    }

    [Test]
    [Arguments("""{"usage":["producer"],"envelopeoptions":[]}""", "/envelopeoptions")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"Binary"}}""", "/envelopeoptions/mode")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":1}}""", "/envelopeoptions/mode")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"structured","format":false}}""", "/envelopeoptions/format")]
    public async Task AuthoredEnvelopeOptionsEnforceCommonShapeAndModeWithoutAModel(string json, string path)
    {
        var failure = await Assert.That(() => EndpointDefinition.ValidateAuthored(RegistryJson.Parse(json)))
            .Throws<RegistryException>() ?? throw new InvalidOperationException("Expected a common Endpoint envelope diagnostic.");
        await Assert.That(failure.Diagnostic.Code).IsEqualTo("invalid_attribute");
        await Assert.That(failure.Diagnostic.Path).IsEqualTo(path);
    }

    [Test]
    [Arguments("""{"usage":["producer"]}""")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0"}""")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{}}""")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"binary"}}""")]
    [Arguments("""{"usage":["producer"],"envelope":"CloudEvents/1.0","envelopeoptions":{"mode":"structured","format":"application/cloudevents+json"}}""")]
    [Arguments("""{"usage":["producer"],"envelope":"vendor/1","envelopeoptions":{"custom":"{+literal}"}}""")]
    public async Task CommonEnvelopeValidationPreservesOptionalAndExtensionDeclarations(string json)
    {
        var metadata = RegistryJson.Parse(json);
        var before = metadata.RootElement.GetRawText();
        await Assert.That(() => EndpointDefinition.ValidateAuthored(metadata)).ThrowsNothing();
        await Assert.That(metadata.RootElement.GetRawText()).IsEqualTo(before);
    }
}
