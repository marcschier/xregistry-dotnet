// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttSubscribePacketTests
{
    [Test]
    public async Task SubscriptionUsesLiteralUtf8TopicAndHonorsTheExactPacketBound()
    {
        var frame = MqttSubscribePacket.Encode("caf\u00e9", 0x1234, maxPacketBytes: 13);
        await Assert.That(Convert.ToHexString(frame)).IsEqualTo("820B1234000005636166C3A921");
        var failure = await Assert.That(() => MqttSubscribePacket.Encode("caf\u00e9", 0x1234, maxPacketBytes: 12))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("a/+")]
    [Arguments("a/#")]
    [Arguments("$share/consumers/a")]
    public async Task SubscriptionDoesNotExpandAConfiguredTopicIntoAFilter(string topic)
    {
        await Assert.That(() => MqttSubscribePacket.Encode(topic, 1, 4096)).Throws<ArgumentException>();
    }

    [Test]
    public async Task SubscriptionDoesNotActivateUntilBrokerGrantsQosOne()
    {
        // Two empty protocol-string diagnostic properties are permitted with a one-property budget.
        var frame = Convert.FromHexString("9009123405260000000001");
        var capped = await Assert.That(() => MqttSubscribePacket.RequireAcknowledgment(frame, 0x1234, frame.Length, 0))
            .Throws<FederationException>();
        await Assert.That(capped!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        MqttSubscribePacket.RequireAcknowledgment(frame, 0x1234, frame.Length, 1);
        MqttSubscribePacket.RequireAcknowledgment(Convert.FromHexString("900412340001"), 0x1234, 6, 0);
    }

    [Test]
    [Arguments("900412350001", "InvalidPackage")]
    [Arguments("900412340000", "UnsupportedOperation")]
    [Arguments("900412340087", "PolicyDenied")]
    [Arguments("900412340002", "InvalidPackage")]
    [Arguments("90051234000101", "InvalidPackage")]
    [Arguments("9003123400", "InvalidPackage")]
    [Arguments("910412340001", "InvalidPackage")]
    public async Task RejectedOrUnrelatedAckDoesNotActivateSubscription(string hex, string expected)
    {
        var failure = await Assert.That(() =>
            MqttSubscribePacket.RequireAcknowledgment(Convert.FromHexString(hex), 0x1234, 4096, 16))
            .Throws<FederationException>();
        await Assert.That(failure!.Code.ToString()).IsEqualTo(expected);
    }
}
