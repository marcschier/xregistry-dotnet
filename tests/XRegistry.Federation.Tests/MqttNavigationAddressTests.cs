// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttNavigationAddressTests
{
    [Test]
    [Arguments("mqtts://broker.example/a/read/gs/read/gs/g", FederationErrorCode.Ambiguous)]
    [Arguments("mqtts://broker.example/a/delete/gs/read/gs/g", FederationErrorCode.PolicyDenied)]
    [Arguments("mqtts://broker.example/a/model/replace", FederationErrorCode.PolicyDenied)]
    [Arguments("mqtts://broker.example/a/options/gs/g", FederationErrorCode.PolicyDenied)]
    [Arguments("mqtts://other.example/a/read/gs/g", FederationErrorCode.PolicyDenied)]
    [Arguments("mqtts://broker.example:8884/a/read/gs/g", FederationErrorCode.PolicyDenied)]
    [Arguments("mqtts://broker.example/A/read/gs/g", FederationErrorCode.PolicyDenied)]
    public async Task NavigationMustIdentifyOneAuthorizedRegistryBeforeContact(string address, FederationErrorCode code)
    {
        var decisions = 0;
        MqttRegistryReader Reader(string topic) => new(new Uri("mqtts://broker.example:8883"), topic, "reply/topic")
        {
            AuthorizeRead = (_, _, _) => { decisions++; return false; }
        };
        await Check.Error(() => MqttRegistryReader.ReadNavigationAsync(address, [Reader("a"), Reader("a/read/gs")]).AsTask(), code);
        await Assert.That(decisions).IsZero();
    }

    [Test]
    [Arguments("a/model/read", "a/model/read")]
    [Arguments("a/read/gs", "a/read/gs")]
    [Arguments("a/document/read/gs/g/rs/x/versions/v%2531", "a/document/read/gs/g/rs/x/versions/v%31")]
    public async Task NavigationAuthorizesBothExactTopicsOnTheConfiguredBrokerBeforeConnecting(string suffix, string topic)
    {
        var broker = new Uri("mqtts://broker.example");
        var decisions = new List<(Uri, string, string)>();
        var reader = new MqttRegistryReader(broker, "a", "reply/topic")
        {
            AuthorizeRead = (endpoint, request, response) =>
            {
                decisions.Add((endpoint, request, response));
                return false;
            }
        };
        await Check.Error(() => MqttRegistryReader.ReadNavigationAsync("mqtts://broker.example:8883/" + suffix,
            [reader]).AsTask(), FederationErrorCode.PolicyDenied);
        await Assert.That(decisions.Single()).IsEqualTo((broker, topic, "reply/topic"));
    }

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
