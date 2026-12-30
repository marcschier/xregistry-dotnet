// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttNavigationAddressTests
{
    [Test]
    [Arguments("%21..", "!..", "%21..")]
    [Arguments("a/b%252F", "a/b%2F", "a/b%252F")]
    [Arguments("caf%c3%a9", "caf\u00e9", "caf%C3%A9")]
    public async Task BrokerTopicAndCoreTargetAreDecodedIndependently(string segment, string topic, string canonical)
    {
        const string broker = "mqtts://broker.example.test:8884";
        const string target = "/gs/%67/rs/r/versions/v%31";
        var parsed = MqttNavigationAddress.Parse(broker + "/" + segment + "/document/read/gs/%2567/rs/r/versions/v%2531", topic);
        await Assert.That(parsed.Broker.OriginalString).IsEqualTo(broker);
        await Assert.That(parsed.RequestTopic).IsEqualTo(topic);
        await Assert.That(parsed.Read.AuthoredTarget).IsEqualTo(target);
        await Assert.That(parsed.Read.Target.VersionId!.Value).IsEqualTo("v1");
        await Assert.That(parsed.Read.DocumentView).IsTrue();
        await Assert.That(MqttNavigationAddress.Encode(parsed.Broker, topic, parsed.Read))
            .IsEqualTo(broker + "/" + canonical + "/document/read/gs/%2567/rs/r/versions/v%2531");
    }

    [Test]
    [Arguments("mqtt://broker.example.test/a/")]
    [Arguments("mqtts://user@broker.example.test/a/")]
    [Arguments("mqtts://broker.example.test/a")]
    [Arguments("mqtts://broker.example.test//")]
    [Arguments("mqtts://broker.example.test/../")]
    [Arguments("mqtts://broker.example.test/%2E/")]
    [Arguments("mqtts://broker.example.test/%61/")]
    [Arguments("mqtts://broker.example.test/a%2B/")]
    [Arguments("mqtts://broker.example.test/a%00/")]
    [Arguments("mqtts://broker.example.test/a%FF/")]
    [Arguments("mqtts://broker.example.test/a%2fb/read/")]
    [Arguments("mqtts://broker.example.test/%2e/read/")]
    [Arguments("mqtts://broker.example.test/%61/read/")]
    [Arguments("mqtts://broker.example.test/a/read/gs/%FF")]
    [Arguments("mqtts://broker.example.test/a/delete/gs/g")]
    [Arguments("mqtts://broker.example.test/a/#local")]
    [Arguments("mqtts://broker.example.test/a/?view=metadata")]
    [Arguments("mqtts://broker.example.test/a/?view=document&surface=model")]
    [Arguments("mqtts://broker.example.test/a/?surface=model&surface=model")]
    [Arguments("mqtts://broker.example.test/a/gs/g?surface=model")]
    [Arguments("mqtts://broker.example.test/a/gs/g?view=document")]
    [Arguments("mqtts://broker.example.test/a/gs/g/rs/r$details")]
    public async Task InvalidAddressesAreRejectedWithoutFollowingThem(string address)
    {
        await Assert.That(() => MqttNavigationAddress.Parse(address)).Throws<RegistryException>();
    }

    [Test]
    public async Task OnlyTheConfiguredActionLevelAuthorizesNavigation()
    {
        const string address = "mqtts://broker.example.test/a/read/gs/read";
        await Assert.That(MqttNavigationAddress.Parse(address).Read.Target.GroupId!.Value).IsEqualTo("read");
        await Assert.That(() => MqttNavigationAddress.Parse("mqtts://broker.example.test/a/delete/gs/read/gs/g", "a"))
            .Throws<RegistryException>();
    }

    [Test]
    public async Task ServiceNavigationUsesTheRegistryRootAndAnExplicitSurface()
    {
        const string address = "mqtts://broker.example.test/a/modelsource/read";
        var parsed = MqttNavigationAddress.Parse(address);
        await Assert.That(parsed.Read.Target.Kind).IsEqualTo(RegistryPathKind.Registry);
        await Assert.That(parsed.Read.Surface).IsEqualTo("modelsource");
        await Assert.That(MqttNavigationAddress.Encode(parsed.Broker, parsed.RequestTopic, parsed.Read)).IsEqualTo(address);
    }
}
