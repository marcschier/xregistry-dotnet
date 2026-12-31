// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class CatalogDeclarationValidationTests
{
    [Test]
    public async Task BindingDiscriminatorRetainsExactAdvertisementAndExtensionSpelling()
    {
        const string advertisement = """{"binding":"FutureBinding","endpoint":"urn:example:registry","parameters":{"future":true}}""";
        var description = Parse($$"""{"federationprofiles":[{{advertisement}}]}""");
        var selected = description.Select(new(["FutureBinding"]));
        await Assert.That(selected.Name).IsEqualTo("FutureBinding");
        await Assert.That(description.Data.GetProperty("federationprofiles")[0].GetRawText()).IsEqualTo(advertisement);
        await Check.Error(() => description.Select(new(["futurebinding"])), FederationErrorCode.UnsupportedBinding);
    }

    [Test]
    [Arguments("""{"name":"http","endpoint":"https://registry.example/root"}""")]
    [Arguments("""{"binding":"http","name":"http","endpoint":"https://registry.example/root"}""")]
    [Arguments("""{"endpoint":"https://registry.example/root"}""")]
    public async Task LegacyNameIsNotAnAliasForTheRequiredBindingDiscriminator(string advertisement)
    {
        await Check.Error(() => Parse($$"""{"federationprofiles":[{{advertisement}}]}"""),
            FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("http", "https://registry.example/root", """{"future":true}""")]
    [Arguments("git", "https://git.example/repo", """{"revision":"refs/heads/main","future":true}""")]
    [Arguments("oci", "oci://host/team/repo", """{"reference":"stable","future":true}""")]
    [Arguments("file", "file:///catalog", """{"layout":"document-tree","future":true}""")]
    public async Task UnknownSelectedParametersStillFailWithoutDroppingThemOrFallingBack(string name, string endpoint, string parameters)
    {
        var description = Description(name, endpoint, parameters);
        await Assert.That(description.Advertisements[0].Parameters.GetProperty("future").GetBoolean()).IsTrue();
        await Check.Error(() => description.Select(new(["http", "git", "oci", "file"])),
            FederationErrorCode.UnsupportedOperation);
        await Check.Error(description.Advertisements[0].ValidateBinding, FederationErrorCode.UnsupportedOperation);
        var explicitAlternative = description.Select(new(["http", "git", "oci", "file"], originalIndex: 1));
        await Assert.That(explicitAlternative.OriginalIndex).IsEqualTo(1);
        await Assert.That(explicitAlternative.Endpoint).IsEqualTo("https://fallback.example/root");
        await Assert.That(description.Advertisements[0].Parameters.GetRawText()).IsEqualTo(parameters);
    }

    [Test]
    [Arguments("mqtts://broker.example", "{}", FederationErrorCode.InvalidPackage)]
    [Arguments("mqtts://broker.example", """{"future":true}""", FederationErrorCode.UnsupportedOperation)]
    [Arguments("mqtts://broker.example", """{"requesttopic":"factory/read"}""", FederationErrorCode.UnsupportedOperation)]
    [Arguments("mqtts://broker.example", """{"topicbase":"factory/+"}""", FederationErrorCode.InvalidPackage)]
    [Arguments("mqtts://broker.example", """{"topicbase":"factory/#"}""", FederationErrorCode.InvalidPackage)]
    [Arguments("mqtts://broker.example", """{"topicbase":"factory//line"}""", FederationErrorCode.InvalidPackage)]
    [Arguments("mqtts://broker.example", """{"topicbase":"./factory"}""", FederationErrorCode.InvalidPackage)]
    [Arguments("mqtts://broker.example", """{"topicbase":"factory/.."}""", FederationErrorCode.InvalidPackage)]
    [Arguments("mqtts://broker.example", """{"topicbase":"factory/\u0000"}""", FederationErrorCode.InvalidPackage)]
    public async Task SelectedMqttAdvertisementRejectsInvalidDeclarationsWithoutFallingBack(
        string endpoint, string parameters, FederationErrorCode error)
    {
        var description = Description("mqtt", endpoint, parameters);
        await Check.Error(() => description.Select(new(["mqtt", "http"])), error);
        await Assert.That(description.Select(new(["http"])).OriginalIndex).IsEqualTo(1);
    }

    [Test]
    [Arguments("mqtts://broker.example")]
    [Arguments("mqtts://[2001:db8::1]:8883")]
    [Arguments("mqtts://broker.example:65535")]
    public async Task SelectedMqttAdvertisementRetainsTheExactTopic(string endpoint)
    {
        var selected = Description("mqtt", endpoint, """{"topicbase":"Factory/%2F/\u00E9"}""").Select(new(["mqtt"]));
        await Assert.That(selected.Parameters.GetProperty("topicbase").GetString()).IsEqualTo("Factory/%2F/\u00E9");
        await Assert.That(selected.Endpoint).IsEqualTo(endpoint);
    }

    [Test]
    public async Task MqttTopicBaseReservesTheCapabilitiesSuffixInUtf8Bytes()
    {
        const string suffix = "/capabilities/read";
        var topic = new string('\u00e9', (ushort.MaxValue - suffix.Length) / 2) + "x";
        await Assert.That(Encoding.UTF8.GetByteCount(topic + suffix)).IsEqualTo((int)ushort.MaxValue);
        CatalogDescription WithBase(string value) =>
            Description("mqtt", "mqtts://broker.example", $$"""{"topicbase":"{{value}}"}""");
        var selected = WithBase(topic).Select(new(["mqtt"]));
        await Assert.That(selected.Parameters.GetProperty("topicbase").GetString()).IsEqualTo(topic);
        await Check.Error(() => WithBase(topic + "x").Select(new(["mqtt", "http"])), FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("http", "https://registry.example/root?")]
    [Arguments("http", "https://registry.example/root#fragment")]
    [Arguments("http", "urn:registry")]
    [Arguments("oci", "oci://host/team/../repo")]
    [Arguments("oci", "oci://host/team/%72epo")]
    [Arguments("oci", "oci://host/team/name:tag")]
    [Arguments("oci", "urn:x")]
    [Arguments("git", "http://git.example/repo")]
    [Arguments("file", "https://host/directory")]
    [Arguments("opcua", "opc.tcp://host:4840/#")]
    [Arguments("opcua", "ftp://host/registry")]
    [Arguments("opcua", "xregistry-unregistered://host/")]
    [Arguments("opcua", "urn:example:application")]
    [Arguments("opcua", "1")]
    [Arguments("mqtt", "mqtt://broker.example")]
    [Arguments("mqtt", "mqtts://broker.example/")]
    [Arguments("mqtt", "mqtts://broker.example:0")]
    [Arguments("mqtt", "mqtts://broker.example:65536")]
    [Arguments("mqtt", "mqtts://user@broker.example")]
    public async Task InvalidBuiltInEndpointsFailBeforeFilteringOrCallingPolicy(string binding, string endpoint)
    {
        var calls = 0;
        await Check.Error(() => Description(binding, endpoint, """{"future":true}""").Select(
            new(["http"], originalIndex: 1, accessPolicy: _ =>
            {
                calls++;
                return AdvertisementAccess.Allow;
            })), FederationErrorCode.InvalidPackage);
        await Assert.That(calls).IsEqualTo(0);
    }

    [Test]
    [Arguments("""{"registrytypes":["schema"]}""")]
    [Arguments("""{"federationprofiles":[{"binding":"future","endpoint":"/relative"}]}""")]
    [Arguments("""{"federationprofiles":[{"binding":"future","endpoint":"https://user@registry.example/root"}]}""")]
    [Arguments("""{"federationprofiles":[{"binding":"future","endpoint":"https://@registry.example/root"}]}""")]
    [Arguments("""{"xregurl":"https://@registry.example/root"}""")]
    [Arguments("""{"federationprofiles":[{"binding":"mqtt","endpoint":"mqtts://broker.example:65536","parameters":{"topicbase":"factory/read"}}]}""")]
    public async Task MalformedCommonDataFailsBeforeSelectionPolicy(string json)
    {
        var policyCalls = 0;
        await Check.Error(() => Parse(json).Select(new(["http"], accessPolicy: _ =>
        {
            policyCalls++;
            return AdvertisementAccess.Allow;
        })), FederationErrorCode.InvalidPackage);
        await Assert.That(policyCalls).IsEqualTo(0);
    }

    [Test]
    public async Task WebsiteAndDescriptiveLinksDoNotBecomeAdvertisements()
    {
        var description = Parse("""
            {"weburl":"https://registry.example/root","authority":"urn:example:authority",
             "relationships":[{"type":"depends-on","target":"/categories/missing/registries/missing"}]}
            """);
        await Assert.That(description.Advertisements.Count).IsEqualTo(0);
        await Check.Error(() => description.Select(new(["http", "git", "oci", "file"])), FederationErrorCode.UnsupportedBinding);
    }

    [Test]
    public async Task ValidDeclarationDoesNotOverrideCallerPolicy()
    {
        var description = Description("file", "file:///catalog", """{"layout":"document-tree"}""");
        await Check.Error(() => description.Select(new(["file", "http"], accessPolicy: _ => AdvertisementAccess.Deny)),
            FederationErrorCode.PolicyDenied);
        await Assert.That(description.Advertisements[0].Parameters.GetProperty("layout").GetString()).IsEqualTo("document-tree");
    }

    [Test]
    public async Task SharedValidationKeepsCallerCancellation()
    {
        await Assert.That(() => CatalogDescription.Parse("{}"u8.ToArray(), cancellationToken: new CancellationToken(canceled: true)))
            .Throws<OperationCanceledException>();
    }

    private static CatalogDescription Description(string name, string endpoint, string parameters) =>
        Parse(new JsonObject
        {
            ["federationprofiles"] = new JsonArray(
                new JsonObject { ["binding"] = name, ["endpoint"] = endpoint, ["parameters"] = JsonNode.Parse(parameters) },
                new JsonObject { ["binding"] = "http", ["endpoint"] = "https://fallback.example/root", ["priority"] = 9 })
        }.ToJsonString());

    private static CatalogDescription Parse(string json) => CatalogDescription.Parse(Encoding.UTF8.GetBytes(json));
}
