// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttPubAckPacketTests
{
    [Test]
    [Arguments("40021234", 0x00, true)]
    [Arguments("4003123410", 0x10, true)]
    [Arguments("400412348700", 0x87, false)]
    [Arguments("4007123497031F0000", 0x97, false)]
    public async Task BrokerAcceptanceAndRejectionRemainTransportOutcomes(string wire, int reason, bool accepted)
    {
        var frame = Convert.FromHexString(wire);
        var ack = MqttPubAckPacket.Decode(frame, 0x1234, frame.Length, maxUserProperties: 0);
        await Assert.That(ack.PacketIdentifier).IsEqualTo((ushort)0x1234);
        await Assert.That(ack.ReasonCode).IsEqualTo((byte)reason);
        await Assert.That(ack.Accepted).IsEqualTo(accepted);
        var error = await Assert.That(() => MqttPublishPacket.Decode(frame, frame.Length, maxUserProperties: 0))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("41021234")]
    [Arguments("40021235")]
    [Arguments("40020000")]
    [Arguments("4003123411")]
    [Arguments("400412348701")]
    [Arguments("400A123487061F00001F0000")]
    public async Task MalformedOrUnrelatedAckCannotAcknowledgeAReply(string wire)
    {
        var error = await Assert.That(() => MqttPubAckPacket.Decode(Convert.FromHexString(wire), 0x1234, 1024, 16))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task EncodedAckUsesIncomingPacketIdAndDiagnosticPropertiesAreBounded()
    {
        var response = MqttPubAckPacket.EncodeSuccess(0x1234);
        await Assert.That(Convert.ToHexString(response)).IsEqualTo("40021234");
        var withUserProperty = Convert.FromHexString("4009123400052600000000");
        var error = await Assert.That(() => MqttPubAckPacket.Decode(withUserProperty, 0x1234, 1024, 0))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(MqttPubAckPacket.Decode(withUserProperty, 0x1234, 1024, 1).Accepted).IsTrue();
    }
}
