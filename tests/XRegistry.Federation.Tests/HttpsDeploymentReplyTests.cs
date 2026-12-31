// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;

namespace XRegistry.Federation.Tests;

public sealed class HttpsDeploymentReplyTests
{
    private const string Target = "/groups/g/resources/r/versions/v1";
    private static readonly RegistryPath s_target = RegistryPath.Parse(Target);
    private static readonly DeploymentRequest.Commit s_commit = (DeploymentRequest.Commit)DeploymentRequest.DecodeHttpsControl(
        "commit", """{"token":"abc","metadata":{}}"""u8, new(), "stage");
    private static readonly HttpsDeploymentReply.Stage s_createStage =
        new("stage", s_target, DeploymentMode.Create, null, 0, 1024, DateTimeOffset.UnixEpoch);

    [Test]
    public async Task UnavailableInspectionIsNotAnAbsentTargetOnAnyBinding()
    {
        var inspect = new DeploymentRequest.InspectTarget(s_target, []);
        var unavailable = new HttpsDeploymentReply.Error("unavailable", null, null, null);
        var mqtt = HttpsDeploymentResponse.EncodeMqtt(unavailable, new());
        await Assert.That(DecodeMqtt(inspect, mqtt)).IsEqualTo(unavailable);
        await Assert.That(() => DecodeMqtt(s_commit, mqtt)).Throws<RegistryException>();
        var ua = OpcUaDeploymentReply.Encode(unavailable, new());
        await Assert.That(ua.StatusCode).IsEqualTo(0x80040000U);
        await Assert.That(OpcUaDeploymentReply.Decode(inspect, 0, ua.StatusCode, ua.Result, new())).IsEqualTo(unavailable);
        await Assert.That(HttpsDeploymentReply.DecodeHttpBody(inspect, 503,
            """{"error":{"code":"unavailable"}}"""u8, new())).IsEqualTo(unavailable);
        await Assert.That(() => HttpsDeploymentReply.DecodeHttpBody(inspect, 404,
            """{"error":{"code":"unavailable"}}"""u8, new())).Throws<RegistryException>();
    }

    [Test]
    public async Task OpcUaControlLimitIncludesStatusAndStringLengthOnBothSides()
    {
        const string json = """{"error":{"code":"limit_exceeded"}}""";
        var exact = new RegistryJsonLimits { MaxBytes = 8 + Encoding.UTF8.GetByteCount(json) };
        var shortByOne = exact with { MaxBytes = exact.MaxBytes - 1 };
        var error = new HttpsDeploymentReply.Error("limit_exceeded", null, null, null);
        var encoded = OpcUaDeploymentReply.Encode(error, exact);
        await Assert.That(encoded.Result).IsEqualTo(json);
        await Assert.That(OpcUaDeploymentReply.Decode(s_commit, 0, 0x80080000U, json, exact)).IsEqualTo(error);
        await Assert.That(() => OpcUaDeploymentReply.Encode(error, shortByOne)).Throws<RegistryException>();
        var rejected = await Assert.That(() => OpcUaDeploymentReply.Decode(s_commit, 0, 0x80080000U, json, shortByOne))
            .Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
    }

    [Test]
    public async Task OpcUaDeploymentDistinguishesCallStatusFromItsOperationOutcome()
    {
        var limits = new HttpsDeploymentReply.Limits(1024, 128, 512, 2048, 2, 60, 10);
        var wire = OpcUaDeploymentReply.Encode(limits, new());
        await Assert.That(RegistryJson.Parse(wire.Result).RootElement.GetProperty("profile").GetString()).IsEqualTo("opcua-deploy/1");
        await Assert.That(OpcUaDeploymentReply.Decode(new DeploymentRequest.Limits(), 0, wire.StatusCode, wire.Result, new()))
            .IsEqualTo(limits);
        var tooSmall = wire.Result.Replace("\"maxControlBytes\":\"512\"", "\"maxControlBytes\":\"128\"", StringComparison.Ordinal);
        var impossible = await Assert.That(() =>
            OpcUaDeploymentReply.Decode(new DeploymentRequest.Limits(), 0, wire.StatusCode, tooSmall, new())).Throws<RegistryException>();
        await Assert.That(impossible!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        var noOutcome = await Assert.That(() =>
            OpcUaDeploymentReply.Decode(new DeploymentRequest.Limits(), 0x801f0000, 0, wire.Result, new()))
            .Throws<FederationException>();
        await Assert.That(noOutcome!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        var commit = OpcUaDeploymentReply.Encode(new HttpsDeploymentReply.Committed(true, s_target, 3, null), new());
        var written = (HttpsDeploymentReply.Committed)OpcUaDeploymentReply.Decode(s_commit, 0, commit.StatusCode,
            commit.Result, new(), s_createStage);
        await Assert.That(written.Target.ToXid()).IsEqualTo(Target);
        await Assert.That(written.Created).IsTrue();
        await Assert.That(written.Epoch).IsEqualTo(3UL);
    }

    [Test]
    [Arguments("offset_mismatch", 0x80af0000U, false)]
    [Arguments("limit_exceeded", 0x80080000U, false)]
    [Arguments("limit_exceeded", 0x80040000U, true)]
    [Arguments("policy_denied", 0x801f0000U, false)]
    public async Task OpcUaDeploymentRequiresTheOperationStatusToMatchTheErrorRecord(string code, uint status, bool quota)
    {
        var append = new DeploymentRequest.Append("stage", 0, new byte[] { 1 });
        var expected = new HttpsDeploymentReply.Error(code, null, null, code == "offset_mismatch" ? 2UL : null);
        var wire = OpcUaDeploymentReply.Encode(expected, new(), quota);
        await Assert.That(wire.StatusCode).IsEqualTo(status);
        await Assert.That(OpcUaDeploymentReply.Decode(append, 0, status, wire.Result, new())).IsEqualTo(expected);
        foreach (var invalidStatus in new[] { 0U, 0x803e0000U })
        {
            var failure = await Assert.That(() => OpcUaDeploymentReply.Decode(append, 0, invalidStatus, wire.Result, new()))
                .Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        }
    }

    [Test]
    public async Task MqttResultAndErrorRoundTripWithoutHttpStatus()
    {
        var limits = new HttpsDeploymentReply.Limits(1024, 128, 512, 2048, 2, 60, 10);
        var limitsBody = HttpsDeploymentResponse.EncodeMqtt(limits, new());
        await Assert.That(DecodeMqtt(new DeploymentRequest.Limits(), limitsBody)).IsEqualTo(limits);
        using var wire = JsonDocument.Parse(limitsBody);
        await Assert.That(wire.RootElement.GetProperty("profile").GetString()).IsEqualTo("xreg-deploy/1");
        await Assert.That(wire.RootElement.GetProperty("result").GetProperty("profile").GetString()).IsEqualTo("xreg-deploy/1");
        var created = new HttpsDeploymentReply.Committed(true, s_target, 3, null);
        var commit = (HttpsDeploymentReply.Committed)DecodeMqtt(s_commit,
            HttpsDeploymentResponse.EncodeMqtt(created, new()), s_createStage);
        await Assert.That(commit.Created).IsTrue();
        await Assert.That(commit.Epoch).IsEqualTo(3UL);
        await Assert.That(commit.Target.ToXid()).IsEqualTo(Target);
        var unavailable = new HttpsDeploymentReply.Error("stage_unavailable", null, null, null);
        await Assert.That(DecodeMqtt(s_commit, HttpsDeploymentResponse.EncodeMqtt(unavailable, new()), s_createStage))
            .IsEqualTo(unavailable);
        var offset = new HttpsDeploymentReply.Error("offset_mismatch", null, null, 2);
        var append = new DeploymentRequest.Append("stage", 0, new byte[] { 1 });
        await Assert.That(DecodeMqtt(append, HttpsDeploymentResponse.EncodeMqtt(offset, new()))).IsEqualTo(offset);
    }

    [Test]
    [Arguments("""{"profile":"xreg-deploy/1","result":{"removed":true},"error":{"code":"policy_denied"}}""")]
    [Arguments("""{"profile":"xreg-deploy/1","error":{"code":"policy_denied","nextOffset":"1"}}""")]
    [Arguments("""{"profile":"xreg-deploy/1","error":{"code":"offset_mismatch","nextOffset":"1"}}""")]
    [Arguments("""{"profile":"xreg-deploy/1","status":200,"result":{"removed":true}}""")]
    [Arguments("""{"profile":"https-deploy/1","result":{"removed":true}}""")]
    public async Task MqttRepliesRejectWrongProfileAndConflictingOperationData(string body)
    {
        var error = await Assert.That(() =>
            DecodeMqtt(new DeploymentRequest.Abort(s_target, "stage"), Encoding.UTF8.GetBytes(body))).Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
    }

    [Test]
    public async Task MqttReplyMustMatchTopicCorrelationAndRemainingExpiry()
    {
        var correlation = Enumerable.Range(1, 16).Select(static n => (byte)n).ToArray();
        const string topic = "deploy/grant/reply";
        var reply = new MqttPublishProperties(topic, 1, false, null, correlation, 3, "application/json", 1, []);
        var abort = new DeploymentRequest.Abort(s_target, "stage");
        var body = HttpsDeploymentResponse.EncodeMqtt(new HttpsDeploymentReply.Aborted(false), new());
        HttpsDeploymentReply DecodeEnvelope(MqttPublishProperties properties) =>
            MqttDeploymentReply.Decode(abort, properties, topic, correlation, 3, body, new());
        await Assert.That(DecodeEnvelope(reply)).IsEqualTo(new HttpsDeploymentReply.Aborted(false));
        foreach (var invalid in new[]
        {
            reply with { Topic = "deploy/other/reply" },
            reply with { ResponseTopic = topic },
            reply with { CorrelationData = new byte[16] },
            reply with { MessageExpiryInterval = 4 },
            reply with { MessageExpiryInterval = 0 },
            reply with { Retain = true },
            reply with { QualityOfService = 0 },
            reply with { ContentType = "text/plain" },
            reply with { PayloadFormatIndicator = 0 }
        })
        {
            var error = await Assert.That(() => DecodeEnvelope(invalid)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        }
    }

    private static HttpsDeploymentReply DecodeMqtt(DeploymentRequest request, byte[] body,
        HttpsDeploymentReply.Stage? stage = null) =>
        HttpsDeploymentReply.DecodeMqtt(request, body, new(), stage);

    [Test]
    [Arguments(201, "created", Target, "2", true)]
    [Arguments(200, "created", Target, "2", true)]
    [Arguments(201, "replaced", Target, "2", false)]
    [Arguments(201, "created", "/groups/g/resources/r/versions/v2", "2", false)]
    [Arguments(201, "created", Target, "02", false)]
    public async Task CommitSuccessMustDescribeTheExactAttempt(int status, string outcome, string target, string epoch, bool valid)
    {
        var body = $$"""{"outcome":"{{outcome}}","target":"{{target}}","epoch":"{{epoch}}","descriptor":null}""";
        if (valid)
        {
            var result = (HttpsDeploymentReply.Committed)Decode(s_commit, status, body, s_createStage);
            await Assert.That(result.Created).IsTrue();
            await Assert.That(result.Target.ToXid()).IsEqualTo(Target);
            await Assert.That(result.Epoch).IsEqualTo(2UL);
        }
        else
        {
            var error = await Assert.That(() => Decode(s_commit, status, body, s_createStage)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        }
    }

    [Test]
    [Arguments(409, """{"error":{"code":"offset_mismatch","nextOffset":"4"}}""", true)]
    [Arguments(409, """{"error":{"code":"offset_mismatch"}}""", false)]
    [Arguments(403, """{"error":{"code":"policy_denied","nextOffset":"4"}}""", false)]
    [Arguments(302, """{"error":{"code":"not_found"}}""", false)]
    [Arguments(200, """{"error":{"code":"stage_unavailable"}}""", false)]
    public async Task ErrorsRequireTheBindingStatusAndDoNotDiscloseUnauthorizedProgress(int status, string body, bool valid)
    {
        var append = DeploymentRequest.DecodeHttpsAppend("stage", "0", [1], 1);
        if (valid)
        {
            var result = (HttpsDeploymentReply.Error)Decode(append, status, body);
            await Assert.That(result.Code).IsEqualTo("offset_mismatch");
            await Assert.That(result.NextOffset).IsEqualTo((ulong?)4UL);
        }
        else
        {
            var error = await Assert.That(() => Decode(append, status, body)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        }
    }

    [Test]
    [Arguments("resource_absent")]
    [Arguments("version_absent")]
    public async Task AbsentUnwritableTargetsOmitStateAndPreconditions(string state)
    {
        var request = new DeploymentRequest.InspectTarget(s_target, []);
        var response = HttpsDeploymentResponse.Encode(new HttpsDeploymentReply.Inspection(
            s_target, state, null, [], [], null, null, false, null, null, null), new());
        var wire = RegistryJson.Parse(response.Body).RootElement;
        await Assert.That(wire.GetProperty("mode").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(((HttpsDeploymentReply.Inspection)DecodeResponse(request, response)).State).IsEqualTo(state);
        foreach (var name in new[] { "fields", "descriptor", "comparisonUnavailable", "token", "expires", "stateMarker" })
        {
            await Assert.That(wire.TryGetProperty(name, out _)).IsFalse();
            var invalid = wire.GetRawText()[..^1] + ",\"" + name + "\":null}";
            var failure = await Assert.That(() => Decode(request, 200, invalid)).Throws<RegistryException>();
            await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
        }
    }

    [Test]
    public async Task ControlLimitsRequirePositiveUInt32SettingsAndBoundChunksByDocumentSize()
    {
        var request = new DeploymentRequest.Limits();
        var limits = new HttpsDeploymentReply.Limits(32, 32, 1024, 128, uint.MaxValue, 1, uint.MaxValue);
        var response = HttpsDeploymentResponse.Encode(limits, new());
        await Assert.That(DecodeResponse(request, response)).IsEqualTo(limits);
        foreach (var name in new[] { "maxStages", "stageLifetimeSeconds", "maxPreconditionAgeSeconds", "maxChunkBytes" })
        {
            foreach (var number in new[] { 0L, 4294967296L })
            {
                var changed = System.Text.Json.Nodes.JsonNode.Parse(response.Body)!;
                if (name == "maxChunkBytes") { changed[name] = number == 0 ? "0" : "33"; }
                else { changed[name] = number; }
                var error = await Assert.That(() => Decode(request, 200, changed.ToJsonString())).Throws<RegistryException>();
                await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
            }
        }
    }

    [Test]
    [Arguments("https")]
    [Arguments("mqtt")]
    [Arguments("opcua")]
    public async Task ControlReplySizeBoundsIncludeLimitsAndEncodedErrors(string transport)
    {
        foreach (var reply in new HttpsDeploymentReply[]
        {
            new HttpsDeploymentReply.Limits(32, 32, 1024, 128, 1, 2, 3),
            new HttpsDeploymentReply.Error("validation_error", "invalid \u00e9", null, null)
        })
        {
            byte[] Encode(int max) => transport switch
            {
                "https" => HttpsDeploymentResponse.Encode(reply, new() { MaxBytes = max }).Body,
                "mqtt" => HttpsDeploymentResponse.EncodeMqtt(reply, new() { MaxBytes = max }),
                _ => Encoding.UTF8.GetBytes(HttpsDeploymentResponse.EncodeOpcUa(reply, new() { MaxBytes = max }))
            };
            var complete = Encode(1024);
            await Assert.That(Encode(complete.Length).SequenceEqual(complete)).IsTrue();
            var error = await Assert.That(() => Encode(complete.Length - 1)).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("byte_limit");
        }
    }

    [Test]
    public async Task InspectSeparatesUnreadableAbsentAndExplicitNullFields()
    {
        var request = new DeploymentRequest.InspectTarget(s_target, ["hidden", "empty", "unknown"]);
        var body = $$$"""
            {"target":"{{{Target}}}","state":"version_present","mode":"replace",
             "readableFields":["empty","unknown"],"writableFields":["unknown"],
             "fields":{"empty":{"present":false},"unknown":{"present":true,"value":null}},
             "comparisonUnavailable":true,"token":"opaque","stateMarker":"m1","expires":"2026-11-26T14:00:00.123456789Z"}
            """;
        var result = (HttpsDeploymentReply.Inspection)Decode(request, 200, body);
        var fields = result.Fields!;
        await Assert.That(fields.ContainsKey("hidden")).IsFalse();
        await Assert.That(fields["empty"].TryGetProperty("value", out _)).IsFalse();
        await Assert.That(fields["unknown"].GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(result.ComparisonUnavailable).IsTrue();
        await Assert.That(result.StateMarker).IsEqualTo("m1");
    }

    [Test]
    [Arguments("text/html", "no-store")]
    [Arguments("application/json", "no-cache")]
    [Arguments("application/json", null)]
    public async Task AbortCannotEstablishRecoveryWithoutTheDeploymentResponseContract(string mediaType, string? cache)
    {
        var failure = await Assert.That(() => HttpsDeploymentReply.Decode(new DeploymentRequest.Abort(s_target, "stage"),
                200, mediaType, cache, """{"removed":false}"""u8, new()))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_deployment_reply");
    }

    [Test]
    public async Task ReceiverEncodesExactCommitAndUploadOutcomesThatTheSenderAccepts()
    {
        var replaceStage = s_createStage with { Mode = DeploymentMode.Replace };
        var cases = new (DeploymentRequest Request, HttpsDeploymentReply Reply, HttpsDeploymentReply.Stage? Stage, int Status)[]
        {
            (s_commit, new HttpsDeploymentReply.Committed(true, s_target, ulong.MaxValue, null), s_createStage, 201),
            (s_commit, new HttpsDeploymentReply.Committed(false, s_target, 3, null), replaceStage, 200),
            (new DeploymentRequest.Begin(s_target, DeploymentMode.Create, null), s_createStage, null, 200),
            (new DeploymentRequest.InspectStage(s_target, s_createStage.Id), s_createStage, null, 200),
            (DeploymentRequest.DecodeHttpsAppend("stage", "3", [1, 2], 2), new HttpsDeploymentReply.Progress(5), null, 200),
            (new DeploymentRequest.Abort(s_target, "stage"), new HttpsDeploymentReply.Aborted(false), null, 200),
            (new DeploymentRequest.Limits(), new HttpsDeploymentReply.Limits(4096, 1024, 8192, 8192, 4, 90, 30), null, 200)
        };
        foreach (var (request, reply, stage, status) in cases)
        {
            var response = HttpsDeploymentResponse.Encode(reply, new());
            await Assert.That(response.Status).IsEqualTo(status);
            await Assert.That(DecodeResponse(request, response, stage)).IsEqualTo(reply);
        }
    }

    [Test]
    public async Task ReceiverProjectionPreservesExplicitNullAndOmitsUnavailableDescriptorAndUnreadableFields()
    {
        var request = new DeploymentRequest.InspectTarget(s_target, ["hidden", "empty", "unknown"]);
        var inspection = new HttpsDeploymentReply.Inspection(s_target, "version_present", DeploymentMode.Replace,
            ["empty", "unknown"], ["unknown"], new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["empty"] = RegistryJson.Parse("""{"present":false}""").RootElement,
                ["unknown"] = RegistryJson.Parse("""{"present":true,"value":null}""").RootElement
            }, null, true, "opaque", new DateTimeOffset(2026, 11, 26, 19, 0, 0, TimeSpan.FromHours(1)), "marker");
        var response = HttpsDeploymentResponse.Encode(inspection, new());
        var decoded = (HttpsDeploymentReply.Inspection)DecodeResponse(request, response);
        await Assert.That(decoded.Expires).IsEqualTo(inspection.Expires);
        await Assert.That(decoded.StateMarker).IsEqualTo("marker");
        await Assert.That(decoded.Fields!.Keys.Order(StringComparer.Ordinal).SequenceEqual(["empty", "unknown"])).IsTrue();
        await Assert.That(decoded.Fields!["unknown"].GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(decoded.Fields!["empty"].TryGetProperty("value", out _)).IsFalse();
        await Assert.That(RegistryJson.Parse(response.Body).RootElement.TryGetProperty("descriptor", out _)).IsFalse();
        var limited = await Assert.That(() => HttpsDeploymentResponse.Encode(inspection, new() { MaxBytes = 64 }))
            .Throws<RegistryException>();
        await Assert.That(limited!.Diagnostic.Code).IsEqualTo("byte_limit");
    }

    [Test]
    [Arguments("policy_denied", 401)]
    [Arguments("policy_denied", 403)]
    [Arguments("limit_exceeded", 413)]
    [Arguments("limit_exceeded", 429)]
    [Arguments("stage_unavailable", 404)]
    [Arguments("offset_mismatch", 409)]
    public async Task ReceiverErrorsUseBindingStatusAndReturnProgressOnlyForAnOffsetMismatch(string code, int status)
    {
        var request = DeploymentRequest.DecodeHttpsAppend("stage", "0", [1], 1);
        var offset = code == "offset_mismatch" ? (ulong?)4 : null;
        var error = new HttpsDeploymentReply.Error(code, null, null, offset);
        var response = HttpsDeploymentResponse.Encode(error, new(), missingAuthentication: status == 401, quotaExceeded: status == 429);
        await Assert.That(response.Status).IsEqualTo(status);
        await Assert.That(DecodeResponse(request, response)).IsEqualTo(error);
    }

    private static HttpsDeploymentReply DecodeResponse(DeploymentRequest request, HttpsDeploymentResponse response,
        HttpsDeploymentReply.Stage? stage = null) =>
        HttpsDeploymentReply.Decode(request, response.Status, HttpsDeploymentResponse.ContentType,
            HttpsDeploymentResponse.CacheControl, response.Body, new(), stage);

    private static HttpsDeploymentReply Decode(DeploymentRequest request, int status, string body,
        HttpsDeploymentReply.Stage? stage = null) =>
        HttpsDeploymentReply.Decode(request, status, "application/json", "no-store", Encoding.UTF8.GetBytes(body), new(), stage);
}
