// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public class MqttEnvelopeTests
{
    private static readonly byte[] s_correlation = Convert.FromHexString("00112233445546778899AABBCCDDEEFF");
    private const string RequestTopic = "registry/request";
    private const string ReplyTopic = "client/reply";

    [Test]
    [Arguments("valid", MqttEnvelopeDisposition.Admitted)]
    [Arguments("qos", MqttEnvelopeDisposition.Discard)]
    [Arguments("retained", MqttEnvelopeDisposition.Discard)]
    [Arguments("chunk", MqttEnvelopeDisposition.Discard)]
    [Arguments("same-topic", MqttEnvelopeDisposition.Discard)]
    [Arguments("wrong-length", MqttEnvelopeDisposition.Discard)]
    [Arguments("version", MqttEnvelopeDisposition.Invalid)]
    [Arguments("variant", MqttEnvelopeDisposition.Invalid)]
    [Arguments("expiry", MqttEnvelopeDisposition.Invalid)]
    [Arguments("missing-expiry", MqttEnvelopeDisposition.Invalid)]
    [Arguments("max-expiry", MqttEnvelopeDisposition.Admitted)]
    [Arguments("content-type", MqttEnvelopeDisposition.Invalid)]
    [Arguments("missing-content-type", MqttEnvelopeDisposition.Invalid)]
    [Arguments("missing-payload-format", MqttEnvelopeDisposition.Invalid)]
    [Arguments("payload-format", MqttEnvelopeDisposition.Invalid)]
    [Arguments("duplicate", MqttEnvelopeDisposition.Invalid)]
    [Arguments("request-status", MqttEnvelopeDisposition.Invalid)]
    [Arguments("unknown-property", MqttEnvelopeDisposition.Admitted)]
    [Arguments("diagnostic", MqttEnvelopeDisposition.Invalid)]
    internal async Task RequestsSeparateSilentDiscardFromInvalidEnvelopes(string scenario, MqttEnvelopeDisposition expected)
    {
        var request = Request();
        request = scenario switch
        {
            "qos" => request with { QualityOfService = 0 },
            "retained" => request with { Retain = true },
            "chunk" => request with { UserProperties = [.. request.UserProperties, new("mrpc-chunk", "1")] },
            "same-topic" => request with { ResponseTopic = RequestTopic },
            "wrong-length" => request with { CorrelationData = s_correlation.AsMemory(0, 15) },
            "version" => request with { CorrelationData = MutateCorrelation(6, 0x56) },
            "variant" => request with { CorrelationData = MutateCorrelation(8, 0x08) },
            "expiry" => request with { MessageExpiryInterval = 0 },
            "missing-expiry" => request with { MessageExpiryInterval = null },
            "max-expiry" => request with { MessageExpiryInterval = uint.MaxValue },
            "content-type" => request with { ContentType = "text/plain" },
            "missing-content-type" => request with { ContentType = null },
            "missing-payload-format" => request with { PayloadFormatIndicator = null },
            "payload-format" => request with { PayloadFormatIndicator = 0 },
            "duplicate" => request with { UserProperties = [.. request.UserProperties, new("mrpc-version", "mrpc/1.0")] },
            "request-status" => request with { UserProperties = [.. request.UserProperties, new("mrpc-status", "200")] },
            "unknown-property" => request with { UserProperties = [.. request.UserProperties, new("mrpc-future", "ignored")] },
            "diagnostic" => request with { UserProperties = [.. request.UserProperties, new("mrpc-status-message", "")] },
            _ => request
        };
        await Assert.That(MqttEnvelope.ValidateRequest(request, RequestTopic)).IsEqualTo(expected);
    }

    [Test]
    public async Task RepliesRequireTheExactDeliveryAndTreatEmptyStatusesAsEnvelopeOutcomes()
    {
        var publish = Request() with
        {
            Topic = ReplyTopic,
            ResponseTopic = null,
            UserProperties = [new("mrpc-version", "mrpc/1.0"), new("mrpc-status", "200")]
        };
        await Assert.That(MqttEnvelope.TryValidateReply(publish, ReplyTopic, s_correlation, 1, out var outcome)).IsTrue();
        await Assert.That(outcome).IsEqualTo("200");
        await Assert.That(MqttEnvelope.TryValidateReply(publish with { Topic = "client/Reply" },
            ReplyTopic, s_correlation, 1, out _)).IsFalse();
        await Assert.That(MqttEnvelope.TryValidateReply(publish, ReplyTopic,
            MutateCorrelation(0, 0xff), 1, out _)).IsFalse();
        await Assert.That(MqttEnvelope.TryValidateReply(publish, ReplyTopic, s_correlation, 0, out _)).IsFalse();

        var noContent = publish with
        {
            ContentType = null,
            PayloadFormatIndicator = null,
            UserProperties = [new("mrpc-version", "mrpc/1.0"), new("mrpc-status", "204")]
        };
        await Assert.That(MqttEnvelope.TryValidateReply(noContent, ReplyTopic, s_correlation, 0, out var status)).IsTrue();
        await Assert.That(status).IsEqualTo("204");
        await Assert.That(MqttEnvelope.TryValidateReply(noContent with
        {
            UserProperties = [.. noContent.UserProperties, new("mrpc-application-error", "true")]
        }, ReplyTopic, s_correlation, 0, out _)).IsFalse();
    }

    [Test]
    [Arguments("max-expiry", "200")]
    [Arguments("missing-expiry", null)]
    [Arguments("zero-expiry", null)]
    [Arguments("missing-type", null)]
    [Arguments("missing-format", null)]
    [Arguments("retained", null)]
    [Arguments("qos", null)]
    [Arguments("response-topic", null)]
    [Arguments("chunk", null)]
    [Arguments("duplicate-status", null)]
    [Arguments("unknown-property", "200")]
    public async Task ReplyEnvelopeRequiresDeliveredPropertiesWithoutUsingUnknownFields(string scenario, string? expected)
    {
        var reply = Request() with
        {
            Topic = ReplyTopic,
            ResponseTopic = null,
            UserProperties = [new("mrpc-version", "mrpc/1.0"), new("mrpc-status", "200")]
        };
        reply = scenario switch
        {
            "max-expiry" => reply with { MessageExpiryInterval = uint.MaxValue },
            "missing-expiry" => reply with { MessageExpiryInterval = null },
            "zero-expiry" => reply with { MessageExpiryInterval = 0 },
            "missing-type" => reply with { ContentType = null },
            "missing-format" => reply with { PayloadFormatIndicator = null },
            "retained" => reply with { Retain = true },
            "qos" => reply with { QualityOfService = 0 },
            "response-topic" => reply with { ResponseTopic = RequestTopic },
            "chunk" => reply with { UserProperties = [.. reply.UserProperties, new("mrpc-chunk", "1")] },
            "duplicate-status" => reply with { UserProperties = [.. reply.UserProperties, new("mrpc-status", "200")] },
            "unknown-property" => reply with
            {
                UserProperties = [.. reply.UserProperties,
                new("mrpc-future", "ignored"), new("broker", "ignored")]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

        var accepted = MqttEnvelope.TryValidateReply(reply, ReplyTopic, s_correlation, 1, out var status);
        await Assert.That(accepted).IsEqualTo(expected is not null);
        await Assert.That(status).IsEqualTo(expected);
    }

    [Test]
    [Arguments("400", "mrpc-status-message", "invalid request", false, true)]
    [Arguments("408", "mrpc-property-name", "expiry", false, true)]
    [Arguments("415", "mrpc-property-value", "unsupported media", false, true)]
    [Arguments("503", "mrpc-status-message", "unavailable", true, false)]
    [Arguments("200", "mrpc-status-message", "not allowed", false, false)]
    [Arguments("204", "mrpc-property-value", "not allowed", false, false)]
    [Arguments("500", "mrpc-application-error", "true", false, true)]
    [Arguments("500", "mrpc-application-error", "false", false, true)]
    [Arguments("500", "mrpc-application-error", "True", false, false)]
    [Arguments("500", "mrpc-application-error", "true", true, false)]
    [Arguments("505", "mrpc-application-error", "false", false, false)]
    public async Task ReplyDiagnosticsAreStatusScopedAndCannotRepeat(
        string replyStatus, string property, string value, bool duplicate, bool expected)
    {
        var application = replyStatus == "200";
        var properties = new List<KeyValuePair<string, string>>
        {
            new("mrpc-version", "mrpc/1.0"), new("mrpc-status", replyStatus), new(property, value)
        };
        if (duplicate) { properties.Add(new(property, value)); }
        var reply = Request() with
        {
            Topic = ReplyTopic,
            ResponseTopic = null,
            ContentType = application ? "application/json" : null,
            PayloadFormatIndicator = application ? (byte)1 : null,
            UserProperties = properties
        };

        var accepted = MqttEnvelope.TryValidateReply(reply, ReplyTopic, s_correlation, application ? 1 : 0, out var status);
        await Assert.That(accepted).IsEqualTo(expected);
        await Assert.That(status).IsEqualTo(expected ? replyStatus : null);
    }

    private static MqttPublishProperties Request() => new(RequestTopic, 1, false, ReplyTopic, s_correlation, 10,
        "application/json", 1, [new("mrpc-version", "mrpc/1.0"), new("broker", "ignored")]);

    private static byte[] MutateCorrelation(int offset, byte value)
    {
        var copy = s_correlation.ToArray();
        copy[offset] = value;
        return copy;
    }
}
