// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

internal static class MqttTestPacket
{
    internal static MqttPublishPacket Request(MqttPublishProperties envelope, ReadOnlySpan<byte> input, ushort id = 17)
    {
        var (topic, payload) = MqttNativeRequest.Encode(envelope.Topic, input, new());
        return new(envelope with { Topic = topic }, id, false, payload);
    }
}

public sealed class MqttEnvelopeTests
{
    private static readonly MqttPublishProperties s_request = new("plant/line/read/", 1, false, "client/reply",
        new byte[16], 60, "application/json", 1, [new("__protVer", "1.0")]);

    [Test]
    [Arguments("opaque", "200", "not_found")]
    [Arguments("empty", "200", "not_found")]
    [Arguments("outside", null, null)]
    [Arguments("denied", null, null)]
    [Arguments("correlation", null, null)]
    [Arguments("duplicate", "400", null)]
    [Arguments("forbidden", "400", null)]
    [Arguments("missing", "400", null)]
    [Arguments("version", "505", null)]
    [Arguments("content", "415", null)]
    [Arguments("malformed", "400", null)]
    [Arguments("repeated", "200", "bad_request")]
    [Arguments("router", "200", "bad_request")]
    [Arguments("unknown", "200", "unsupported_operation")]
    [Arguments("no-target", "200", "malformed_xid")]
    public async Task RoutedRequestsValidateInProtocolOrder(string scenario, string? status, string? code)
    {
        var request = scenario switch
        {
            "empty" => s_request with { ContentType = null, PayloadFormatIndicator = null },
            "outside" => s_request with { Topic = "plant/line2/read/" },
            "correlation" => s_request with { CorrelationData = new byte[15] },
            "duplicate" => s_request with { UserProperties = [new("__protVer", "2"), new("__protVer", "1.0")] },
            "forbidden" => s_request with { UserProperties = [new("__protVer", "2"), new("xregtxid", "private")] },
            "missing" => s_request with { ContentType = null, UserProperties = [new("__protVer", "2")] },
            "version" => s_request with { ContentType = "x", UserProperties = [new("__protVer", "2")] },
            "content" => s_request with { PayloadFormatIndicator = 0 },
            "router" or "unknown" => s_request with { Topic = "plant/line/process/" },
            "no-target" => s_request with { Topic = "plant/line/read" },
            _ => s_request
        };
        var body = scenario switch
        {
            "empty" => "",
            "malformed" or "version" or "content" => "{",
            "repeated" => """{"flags":{"doc":true,"doc":true}}""",
            "router" => """{"operation":"read","target":"/"}""",
            _ => "{}"
        };
        var source = new MissingSource();
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(
            new(request, 42, false, Encoding.UTF8.GetBytes(body)), "plant/line", 4, 10, 1024, new(), new(),
            (_, _) => ValueTask.FromResult(scenario != "denied"), source, _ => "local", default);
        await Assert.That(source.Calls).IsEqualTo(code == "not_found" ? 1 : 0);
        if (status is null)
        {
            await Assert.That(exchange.Reply).IsNull();
            return;
        }
        var packet = MqttPublishPacket.Decode(exchange.Reply!, 1024, 2);
        await Assert.That(packet.Properties.UserProperties.Single(static item => item.Key == "__stat").Value).IsEqualTo(status);
        await Assert.That(packet.Properties.CorrelationData.Span.SequenceEqual(request.CorrelationData.Span)).IsTrue();
        if (code is null)
        {
            await Assert.That(packet.Payload.IsEmpty).IsTrue();
            await Assert.That(packet.Properties.UserProperties.Count).IsEqualTo(1);
            await Assert.That(packet.Properties.ContentType).IsNull();
            await Assert.That(packet.Properties.PayloadFormatIndicator).IsNull();
        }
        else
        {
            await Assert.That(RegistryJson.Parse(packet.Payload.Span).RootElement.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo(code);
        }
    }

    [Test]
    [Arguments("200", "1.0", "tx", true)]
    [Arguments("200", "2", null, false)]
    [Arguments("200", "1.0", "", false)]
    [Arguments("204", "2", null, true)]
    [Arguments("408", null, null, true)]
    [Arguments("415", null, "tx", false)]
    [Arguments("201", null, null, false)]
    [Arguments("２０４", null, null, false)]
    public async Task ReplyStatusControlsVersionContentAndTransaction(string status, string? version, string? transaction,
        bool expected)
    {
        var users = new List<KeyValuePair<string, string>> { new("__stat", status) };
        if (version is not null) { users.Add(new("__protVer", version)); }
        if (transaction is not null) { users.Add(new("xregtxid", transaction)); }
        var reply = s_request with
        {
            Topic = "client/reply",
            ResponseTopic = null,
            MessageExpiryInterval = null,
            ContentType = status == "200" ? "application/json" : null,
            PayloadFormatIndicator = status == "200" ? (byte)1 : null,
            UserProperties = users
        };
        bool Accepted() => MqttEnvelope.TryValidateReply(reply, "client/reply", new byte[16], status == "200" ? 1 : 0, out _);
        await Assert.That(Accepted()).IsEqualTo(expected);
        if (transaction is not null && expected)
        {
            users.Add(new("xregtxid", transaction));
            await Assert.That(Accepted()).IsFalse();
            users.RemoveAt(users.Count - 1);
        }
        users.Add(new("__stat", status));
        await Assert.That(Accepted()).IsFalse();
    }

    [Test]
    public async Task ReplyTransactionMustMatchTheErrorTransaction()
    {
        var properties = s_request with
        {
            Topic = "client/reply",
            ResponseTopic = null,
            UserProperties = [new("__protVer", "1.0"), new("__stat", "200"), new("xregtxid", "request-A")]
        };
        var packet = new MqttPublishPacket(properties, 1, false, """{"error":{"code":"not_found","txid":"request-a"}}"""u8.ToArray());
        var matching = new MqttPublishPacket(properties, 1, false, """{"error":{"code":"not_found","txid":"request-A"}}"""u8.ToArray());
        await Assert.That(() => MqttEnvelope.ValidateTransaction(matching, new())).ThrowsNothing();
        var mismatch = await Assert.That(() => MqttEnvelope.ValidateTransaction(packet, new())).Throws<RegistryException>();
        await Assert.That(mismatch!.Diagnostic.Path).IsEqualTo("/error/txid");
    }

    [Test]
    public async Task EmptyPayloadOmitsContentButKeepsProtocolVersion()
    {
        var (frame, id) = MqttPublishPacket.EncodeRequest(s_request.Topic, "client/reply", 1, 60, [], 1024);
        var packet = MqttPublishPacket.Decode(frame, 1024, 1);
        await Assert.That(packet.Properties.ContentType).IsNull();
        await Assert.That(packet.Properties.PayloadFormatIndicator).IsNull();
        await Assert.That(packet.Properties.UserProperties.Single()).IsEqualTo(new KeyValuePair<string, string>("__protVer", "1.0"));
        await Assert.That(id[6] >> 4).IsEqualTo(4);
        await Assert.That(id[8] >> 6).IsEqualTo(2);
    }

    private sealed class MissingSource : IFederationReadSource
    {
        public NativeRegistryContext Context { get; } = new("mqtt", "mqtts://example.test");
        public RegistryModel? Model => null;
        public System.Text.Json.JsonElement Capabilities => default;
        public int Calls { get; private set; }
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new FederationException(FederationErrorCode.NotFound, "Missing");
        }
    }
}
