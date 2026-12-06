// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class MqttConnectHandshakeTests
{
    [Test]
    public async Task ConnectionNegotiatesExactLimitsAndAdvertisesTheInboundPacketBound()
    {
        using var broker = new BrokerStream(Convert.FromHexString("200E00000B270000020021000313001E"));
        var limits = await MqttConnectHandshake.OpenAsync(broker, "xreg1", 60, 4096, 1024, CancellationToken.None);
        await Assert.That(limits.MaximumPacketBytes).IsEqualTo(512U);
        await Assert.That(limits.ReceiveMaximum).IsEqualTo((ushort)3);
        await Assert.That(limits.KeepAliveSeconds).IsEqualTo((ushort)30);
        await Assert.That(Convert.ToHexString(broker.Written.ToArray())).IsEqualTo(
            "101A00044D5154540502003C08210001270000100000057872656731");
    }

    [Test]
    [Arguments("", "Unavailable")]
    [Arguments("2003008700", "PolicyDenied")]
    [Arguments("2003009C00", "Unavailable")]
    [Arguments("2003010000", "InvalidPackage")]
    [Arguments("2003000100", "InvalidPackage")]
    [Arguments("20050000022400", "UnsupportedOperation")]
    [Arguments("2006000003210000", "InvalidPackage")]
    [Arguments("20080000052700000000", "InvalidPackage")]
    [Arguments("200700000424012401", "InvalidPackage")]
    public async Task InvalidOrUnsupportedBrokerRepliesCannotEstablishAConnection(string wire, string expected)
    {
        using var broker = new BrokerStream(Convert.FromHexString(wire));
        var error = await Assert.That(async () => await MqttConnectHandshake.OpenAsync(broker, "xreg1", 60,
            4096, 4096, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(error!.Code.ToString()).IsEqualTo(expected);
    }

    [Test]
    public async Task TooSmallOutboundBudgetDoesNotWriteConnect()
    {
        using var broker = new BrokerStream([]);
        var error = await Assert.That(async () => await MqttConnectHandshake.OpenAsync(broker, "xreg1", 60,
            4096, 27, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(broker.Written).IsEmpty();
    }

    private sealed class BrokerStream(byte[] reply) : MemoryStream(reply, writable: false)
    {
        internal List<byte> Written { get; } = [];

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Written.AddRange(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
    }
}
