// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;
using XRegistry.Storage.File;

namespace XRegistry.Federation.Tests;

public sealed class MqttPublishPacketTests
{
    [Test]
    public async Task DeploymentReplyExpiryIsComparedToTheSentIntervalNotTheLocalRemainingTime()
    {
        const string requestTopic = "deployment/request";
        const string replyTopic = "deployment/reply";
        var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
        using var broker = new DeploymentRequesterBroker(requestTopic, replyTopic,
            new HttpsDeploymentReply.Committed(true, target, 1, null), false, delayReply: true);
        var session = await MqttShortReadSession.OpenDeploymentAsync(broker, "deploymentrequester", replyTopic, 30,
            4096, 4096, 0, CancellationToken.None);
        var reply = await session.RequestDeploymentAsync(requestTopic, new DeploymentRequest.Limits(), 5, new(), 4,
            null, null, CancellationToken.None);
        await Assert.That(reply).IsEqualTo(new HttpsDeploymentReply.Limits(16, 4, 4096, 16, 1, 60, 10));
        await Assert.That(broker.ReplyAcknowledgments).IsEqualTo(1);
    }

    [Test]
    [Arguments(512, 4096)]
    [Arguments(4096, 384)]
    public async Task MqttUploadFitsEveryAppendInBothThePacketAndExpandedControlLimits(int packetLimit, int controlLimit)
    {
        var topics = new MqttDeploymentTopics("mqtts://broker.example.test:8883", "deployment/request", "deployment/reply");
        var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
        var bytes = Enumerable.Repeat((byte)0xfb, 425).ToArray();
        var descriptor = new DeploymentDescriptor((ulong)bytes.Length,
            "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), null);
        var stage = new HttpsDeploymentReply.Stage("stage", target, DeploymentMode.Create, descriptor, 0, 512,
            DateTimeOffset.UnixEpoch.AddDays(1));
        using var broker = new DeploymentRequesterBroker(topics.Request, topics.Reply, new(true, target, 1, descriptor), false,
            request => request switch
            {
                DeploymentRequest.Limits => new HttpsDeploymentReply.Limits(512, 512, (ulong)controlLimit, 512, 1, 60, 10),
                DeploymentRequest.Begin => stage,
                DeploymentRequest.Append append => new HttpsDeploymentReply.Progress(append.Offset + (ulong)append.Data.Length),
                _ => null
            }, maxChunkBytes: 512, brokerPacketLimit: packetLimit);
        var session = await MqttShortReadSession.OpenDeploymentAsync(broker, "deploymentrequester", topics.Reply,
            30, 4096, 4096, 0, CancellationToken.None);
        await Assert.That(session.Limits.MaximumPacketBytes).IsEqualTo((uint)packetLimit);
        using var sender = new HttpsDeploymentClient(broker, session, topics, new(), 512, TimeSpan.FromSeconds(10), 10);
        _ = await sender.SendAsync(new DeploymentRequest.Limits());
        var begun = (HttpsDeploymentReply.Stage)await sender.SendAsync(new DeploymentRequest.Begin(target, DeploymentMode.Create, descriptor));
        using var content = new MemoryStream(bytes, writable: false);
        var complete = (HttpsDeploymentUpload.Complete)await sender.UploadAsync(begun, content);
        await Assert.That(complete.Stage.NextOffset).IsEqualTo((ulong)bytes.Length);
        var appends = broker.Requests.OfType<DeploymentRequest.Append>().ToArray();
        await Assert.That(appends.Length).IsGreaterThan(1);
        ulong offset = 0;
        using var received = new MemoryStream();
        foreach (var append in appends)
        {
            await Assert.That(append.Offset).IsEqualTo(offset);
            await received.WriteAsync(append.Data);
            offset += (ulong)append.Data.Length;
        }
        await Assert.That(received.ToArray().SequenceEqual(bytes)).IsTrue();
        await Assert.That(broker.RequestSizes.All(size => size.Packet <= packetLimit && size.Payload <= controlLimit)).IsTrue();
    }

    [Test]
    public async Task MqttDeploymentRecoversTheDurableAttemptOnlyOnItsOriginalTopicPair()
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-journal-");
        try
        {
            const string grant = "generation";
            var topics = new MqttDeploymentTopics("mqtts://broker.example.test:8883", "deployment/request", "deployment/reply");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var stage = new HttpsDeploymentReply.Stage("stage", target, DeploymentMode.Create, null, 0, 4,
                DateTimeOffset.UnixEpoch.AddDays(1));
            var desired = new DeploymentComparisonState(null, new Dictionary<string, JsonElement>());
            var history = new DeploymentSynchronizationHistory(DeploymentMappingContinuity.New);
            var journal = new HttpsDeploymentJournal(directory.FullName);
            var (sending, senderBroker) = await Connect(topics);
            using (sending)
            {
                _ = await sending.SendAsync(new DeploymentRequest.Limits());
                var preparation = (HttpsDeploymentPreparation.Started)await sending.PrepareUploadAsync(target, desired, history, Equal);
                var upload = (HttpsDeploymentUpload.Complete)await sending.UploadAsync(preparation.Stage, null);
                var indeterminate = await Assert.That(async () =>
                    await sending.CommitUploadedJournaledAsync(upload, desired, history, Equal, grant, journal))
                    .Throws<DeploymentCommitIndeterminateException>();
                await Assert.That(indeterminate!.Target.ToXid()).IsEqualTo(target.ToXid());
                await Assert.That(senderBroker.Requests.OfType<DeploymentRequest.Commit>().Count()).IsEqualTo(1);
            }

            var reopened = new HttpsDeploymentJournal(directory.FullName);
            var (different, _) = await Connect(topics with { Reply = "deployment/other" });
            using (different)
            {
                await Assert.That((await different.FindJournaledAttemptsAsync(target, grant, reopened, 8)).Count).IsEqualTo(0);
            }
            var (recovery, recoveryBroker) = await Connect(topics);
            using (recovery)
            {
                _ = await recovery.SendAsync(new DeploymentRequest.Limits());
                var attempt = (await recovery.FindJournaledAttemptsAsync(target, grant, reopened, 8)).Single();
                await Assert.That(attempt.Stage).IsEqualTo(stage.Id);
                var recovered = (HttpsDeploymentRecovery.Inspected)await recovery.RecoverJournaledAsync(attempt, grant, reopened, []);
                await Assert.That(recovered.Abort.Removed).IsTrue();
                await Assert.That(recovered.Target.State).IsEqualTo("version_absent");
                await Assert.That(await reopened.HasRecoveryInspectionAsync(attempt, CancellationToken.None)).IsTrue();
                var requestTypes = recoveryBroker.Requests.Select(static request => request.GetType()).ToArray();
                await Assert.That(requestTypes.Length == 3
                    && requestTypes.Contains(typeof(DeploymentRequest.Limits))
                    && requestTypes.Contains(typeof(DeploymentRequest.Abort))
                    && requestTypes.Contains(typeof(DeploymentRequest.InspectTarget))).IsTrue();
            }

            async Task<(HttpsDeploymentClient Client, DeploymentRequesterBroker Broker)> Connect(MqttDeploymentTopics selected)
            {
                var broker = new DeploymentRequesterBroker(selected.Request, selected.Reply,
                    new(true, target, 1, null), successArrives: false, Reply);
                var session = await MqttShortReadSession.OpenDeploymentAsync(broker, "deploymentrequester", selected.Reply,
                    30, 4096, 4096, 0, CancellationToken.None);
                return (new HttpsDeploymentClient(broker, session, selected, new(), 4, TimeSpan.FromSeconds(10), 10), broker);
            }

            HttpsDeploymentReply? Reply(DeploymentRequest request) => request switch
            {
                DeploymentRequest.InspectTarget => new HttpsDeploymentReply.Inspection(target, "version_absent",
                    DeploymentMode.Create, [], [], null, null, false, "fresh", DateTimeOffset.UnixEpoch.AddDays(1), "state"),
                DeploymentRequest.Begin => stage,
                DeploymentRequest.Abort => new HttpsDeploymentReply.Aborted(true),
                _ => null
            };
            static bool Equal(string name, JsonElement left, JsonElement right) => left.GetRawText() == right.GetRawText();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task LateDuplicateCommitErrorCannotReplaceSuccessOrAnswerTheNextExchange()
    {
        const string requestTopic = "deployment/request";
        const string replyTopic = "deployment/reply";
        var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
        var stage = new HttpsDeploymentReply.Stage("stage", target, DeploymentMode.Create, null, 0, 4,
            DateTimeOffset.UnixEpoch);
        var success = new HttpsDeploymentReply.Committed(true, target, 1, null);
        using var broker = new DeploymentRequesterBroker(requestTopic, replyTopic, success, false,
            request => request is DeploymentRequest.Commit ? success : null, lateCommitError: true);
        var session = await MqttShortReadSession.OpenDeploymentAsync(broker, "deploymentrequester", replyTopic, 30,
            4096, 4096, 0, CancellationToken.None);
        var limits = new DeploymentRequest.Limits();
        var first = await session.RequestDeploymentAsync(requestTopic, limits, 10, new(), 4, null, null, CancellationToken.None);
        var commit = new DeploymentRequest.Commit(stage.Id, "token", RegistryJson.Parse("{}").RootElement);
        var result = await session.RequestDeploymentAsync(requestTopic, commit, 10, new(), 4, stage,
            static _ => ValueTask.CompletedTask, CancellationToken.None);
        await Assert.That(result).IsEqualTo(success);
        var next = await session.RequestDeploymentAsync(requestTopic, limits, 10, new(), 4, null, null, CancellationToken.None);
        await Assert.That(next).IsEqualTo(first);
        await Assert.That(broker.Requests.OfType<DeploymentRequest.Commit>().Count()).IsEqualTo(1);
        await Assert.That(broker.ReplyAcknowledgments).IsEqualTo(4);
    }

    [Test]
    [Arguments("stage_unavailable", false)]
    [Arguments("stage_unavailable", true)]
    [Arguments("conflict", false)]
    [Arguments("conflict", true)]
    [Arguments("policy_denied", true)]
    [Arguments("stale_precondition", false)]
    public async Task DeploymentRequesterReconcilesProvisionalCommitErrors(string errorCode, bool successArrives)
    {
        const string requestTopic = "deployment/request";
        const string replyTopic = "deployment/reply";
        var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
        var stage = new HttpsDeploymentReply.Stage("stage", target, DeploymentMode.Create, null, 0, 4,
            DateTimeOffset.UnixEpoch);
        var committed = new HttpsDeploymentReply.Committed(true, target, 1, null);
        using var broker = new DeploymentRequesterBroker(requestTopic, replyTopic, committed, successArrives,
            request => request is DeploymentRequest.Commit ? new HttpsDeploymentReply.Error(errorCode, null, null, null) : null);
        var session = await MqttShortReadSession.OpenDeploymentAsync(broker, "deploymentrequester", replyTopic, 30,
            4096, 4096, 0, CancellationToken.None);
        var commit = new DeploymentRequest.Commit(stage.Id, "token", RegistryJson.Parse("{}").RootElement);
        var recorded = 0;
        ValueTask<HttpsDeploymentReply> SendCommit() => session.RequestDeploymentAsync(requestTopic, commit, 10, new(), 4, stage,
            _ =>
            {
                if (broker.Requests.Count != 1) { throw new InvalidOperationException("Commit dispatched before the attempt was recorded."); }
                recorded++;
                return ValueTask.CompletedTask;
            }, CancellationToken.None);
        _ = await Assert.That(async () => await SendCommit()).Throws<InvalidOperationException>();
        await Assert.That(broker.Requests.Count).IsEqualTo(0);
        var limits = await session.RequestDeploymentAsync(requestTopic, new DeploymentRequest.Limits(), 10, new(), 4,
            null, null, CancellationToken.None);
        await Assert.That(limits is HttpsDeploymentReply.Limits).IsTrue();
        _ = await Assert.That(async () => await session.RequestDeploymentAsync("other/request", new DeploymentRequest.Limits(),
            10, new(), 4, null, null, CancellationToken.None)).Throws<InvalidOperationException>();

        if (errorCode == "stale_precondition")
        {
            var rejected = (HttpsDeploymentReply.Error)await SendCommit();
            await Assert.That(rejected.Code).IsEqualTo(errorCode);
        }
        else if (successArrives)
        {
            var result = (HttpsDeploymentReply.Committed)await SendCommit();
            await Assert.That(result.Created).IsTrue();
            await Assert.That(result.Target.ToXid()).IsEqualTo(target.ToXid());
            await Assert.That(result.Epoch).IsEqualTo(1UL);
        }
        else
        {
            var failure = await Assert.That(async () => await SendCommit()).Throws<MqttDeploymentCommitUnknownException>();
            await Assert.That(failure!.Stage.Id).IsEqualTo(stage.Id);
            await Assert.That(failure.Stage.Target.ToXid()).IsEqualTo(target.ToXid());
        }
        await Assert.That(recorded).IsEqualTo(1);
        await Assert.That(broker.Requests.Count).IsEqualTo(2);
        await Assert.That(broker.ReplyAcknowledgments).IsEqualTo(successArrives ? 3 : 2);
    }

    [Test]
    public async Task DeploymentSessionPreservesRetainFlagAndSeparatelyAcknowledgesRequestAndReply()
    {
        var staging = Directory.CreateTempSubdirectory("xregistry-mqtt-receiver-session-");
        try
        {
            var group = RegistryPath.Parse("/gs/g");
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            }, new InMemoryRegistryPersistence(), new DeploymentPolicy());
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(caller));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "xreg-deploy/1:test",
                StagingDirectory = staging.FullName
            });
            var topics = new MqttDeploymentTopics("broker-a", "grant/deployer/request", "grant/deployer/reply");
            _ = await receiver.ProvisionMqttGrantAsync(new("deployer", group, "rs", ["r"], []), topics);
            var operation = new DeploymentRequest.Limits();
            var payload = MqttDeploymentRequest.Encode(operation, receiver.ControlLimits, receiver.MaxChunkBytes);
            var (retained, _) = MqttPublishPacket.EncodeDeploymentRequest(topics.Request, topics.Reply, 31, 10, payload, 4096);
            retained[0] |= 1;
            var (request, correlation) = MqttPublishPacket.EncodeDeploymentRequest(topics.Request, topics.Reply, 32, 10, payload, 4096);
            using var broker = new FragmentedStream([
                .. Convert.FromHexString("2003000000900400010001"), .. retained, .. request, .. MqttPubAckPacket.EncodeSuccess(2)]);
            var session = await MqttShortReadSession.OpenDeploymentAsync(broker, "deploymenttest", topics.Request, 30,
                4096, 4096, 0, CancellationToken.None);
            await Assert.That(broker.Writes[1][^1]).IsEqualTo((byte)0x29);
            var lookups = 0;
            await Assert.That(await Process()).IsEqualTo((true, false));
            await Assert.That(lookups).IsEqualTo(0);
            await Assert.That(broker.Writes.Count).IsEqualTo(3);
            await Assert.That(await Process()).IsEqualTo((true, true));
            await Assert.That(lookups).IsEqualTo(1);
            await Assert.That(MqttPubAckPacket.Decode(broker.Writes[2], 31, 4096, 0).Accepted).IsTrue();
            await Assert.That(MqttPubAckPacket.Decode(broker.Writes[3], 32, 4096, 0).Accepted).IsTrue();
            var reply = MqttPublishPacket.Decode(broker.Writes[4], 4096, 0);
            await Assert.That(reply.PacketIdentifier).IsEqualTo((ushort?)2);
            await Assert.That(MqttDeploymentReply.Decode(operation, reply.Properties, topics.Reply, correlation, 10,
                reply.Payload.Span, receiver.ControlLimits) is HttpsDeploymentReply.Limits).IsTrue();

            ValueTask<(bool Acknowledged, bool Replied)> Process() => session.ProcessNextDeploymentAsync(receiver,
                topics.BrokerIdentity, (owner, _) =>
                {
                    lookups++;
                    return ValueTask.FromResult<ClaimsPrincipal?>(owner.Principal == "deployer" ? caller : null);
                }, CancellationToken.None);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    private sealed class DeploymentPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    [Test]
    public async Task DeploymentPublishFramesUseConfiguredTopicsAndFitTheExactPacketBudget()
    {
        const string requestTopic = "deployment/grant/\u00e9/request";
        const string replyTopic = "deployment/grant/\u00e9/reply";
        var limits = new RegistryJsonLimits();
        var payload = MqttDeploymentRequest.Encode(new DeploymentRequest.Append("upload-2", 0, new byte[] { 97, 98 }), limits, 2);
        var (sized, _) = MqttPublishPacket.EncodeDeploymentRequest(requestTopic, replyTopic, 17, 8, payload, 4096);
        var (requestFrame, correlation) = MqttPublishPacket.EncodeDeploymentRequest(requestTopic, replyTopic, 17, 8, payload, sized.Length);
        var oversizedRequest = await Assert.That(() =>
            MqttPublishPacket.EncodeDeploymentRequest(requestTopic, replyTopic, 17, 8, payload, sized.Length - 1))
            .Throws<FederationException>();
        await Assert.That(oversizedRequest!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var request = MqttPublishPacket.Decode(requestFrame, requestFrame.Length, 0);
        await Assert.That(request.PacketIdentifier).IsEqualTo((ushort?)17);
        await Assert.That(request.Properties.CorrelationData.Span.SequenceEqual(correlation)).IsTrue();
        await Assert.That(MqttDeploymentRequest.IsAdmitted(request.Properties, requestTopic, replyTopic)).IsTrue();
        var appended = (DeploymentRequest.Append)MqttDeploymentRequest.Decode(request.Payload.Span, limits, 2);
        await Assert.That(Convert.ToHexString(appended.Data.Span)).IsEqualTo("6162");

        var result = HttpsDeploymentResponse.EncodeMqtt(new HttpsDeploymentReply.Progress(2), limits);
        var sizedReply = MqttPublishPacket.EncodeDeploymentReply(request.Properties, requestTopic, replyTopic, 23, 3, result, 4096);
        var responseFrame = MqttPublishPacket.EncodeDeploymentReply(
            request.Properties, requestTopic, replyTopic, 23, 3, result, sizedReply.Length);
        var oversizedReply = await Assert.That(() => MqttPublishPacket.EncodeDeploymentReply(
            request.Properties, requestTopic, replyTopic, 23, 3, result, sizedReply.Length - 1)).Throws<FederationException>();
        await Assert.That(oversizedReply!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var wrongTopic = await Assert.That(() => MqttPublishPacket.EncodeDeploymentReply(
            request.Properties, requestTopic, "deployment/other/reply", 23, 3, result, 4096)).Throws<FederationException>();
        await Assert.That(wrongTopic!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var expired = await Assert.That(() => MqttPublishPacket.EncodeDeploymentReply(
            request.Properties, requestTopic, replyTopic, 23, 0, result, 4096)).Throws<FederationException>();
        await Assert.That(expired!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        var response = MqttPublishPacket.Decode(responseFrame, responseFrame.Length, 0);
        await Assert.That(response.PacketIdentifier).IsEqualTo((ushort?)23);
        await Assert.That(MqttDeploymentReply.Decode(appended, response.Properties, replyTopic, correlation, 3,
            response.Payload.Span, limits)).IsEqualTo(new HttpsDeploymentReply.Progress(2));
    }

    [Test]
    [Arguments("200")]
    [Arguments("503")]
    public async Task RequesterUsesFreshCorrelationAndNeverTreatsPubAckAsAnApplicationReply(string status)
    {
        using var broker = new RequesterBroker(status);
        var client = await MqttShortReadSession.OpenAsync(broker, "xreg1", "reply/topic", 30, 4096, 4096, 16,
            CancellationToken.None);
        var request = """{"operation":"entity","target":"/gs/g"}"""u8.ToArray();
        for (var index = 0; index < 2; index++)
        {
            var result = await client.RequestAsync("request/topic", request, 10, new(), new(),
                verifiedResourceType: null, CancellationToken.None);
            await Assert.That(result.Status).IsEqualTo(status);
            if (status == "200")
            {
                await Assert.That(result.Reply!.Result.GetProperty("value").GetProperty("name").GetString()).IsEqualTo("selected");
            }
            else
            {
                await Assert.That(result.Reply).IsNull();
            }
        }
        await Assert.That(broker.Requests.Count).IsEqualTo(2);
        await Assert.That(broker.Requests[0].Properties.CorrelationData.Span.SequenceEqual(
            broker.Requests[1].Properties.CorrelationData.Span)).IsFalse();
        await Assert.That(broker.ReplyAcknowledgments.Order().SequenceEqual(new ushort[] { 10, 11, 12, 13 })).IsTrue();
    }

    [Test]
    public async Task BrokerSessionAcknowledgesAndReportsAnOversizedAuthorizedRequest()
    {
        var incoming = Frame(RequestProperties(), "{}"u8.ToArray(), topic: "request/topic/read/gs/g");
        using var broker = new FragmentedStream([
            .. Convert.FromHexString("2003000000900400010001"),
            .. incoming, .. MqttPubAckPacket.EncodeSuccess(2)]);
        var session = await MqttShortReadSession.OpenAsync(broker, "xreg1", "request/topic", 30, 4096, 4096,
            16, CancellationToken.None, serveRegistry: true);
        var source = new TestSource();
        await session.ProcessNextAsync(5, new() { MaxBytes = 1 }, new(),
            (topic, _) => ValueTask.FromResult(topic == "reply/topic"), source, _ => "local", CancellationToken.None);

        await Assert.That(source.Reads).IsEqualTo(0);
        await Assert.That(MqttPubAckPacket.Decode(broker.Writes[2], 42, 4, 0).Accepted).IsTrue();
        var reply = MqttPublishPacket.Decode(broker.Writes[3], 4096, 2);
        await Assert.That(MqttEnvelope.TryValidateReply(reply.Properties, "reply/topic",
            MqttPublishPacket.Decode(incoming, 4096, 16).Properties.CorrelationData.Span, reply.Payload.Length, out var status)).IsTrue();
        await Assert.That(status).IsEqualTo("200");
        await Assert.That(RegistryJson.Parse(reply.Payload.Span).RootElement.GetProperty("error").GetProperty("code").GetString())
            .IsEqualTo("limit_exceeded");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task KeepaliveDefersInterleavedDeliveryAndRejectsNonemptyPingResponse(bool malformed)
    {
        var incoming = Frame(RequestProperties(), """{"flags":{"doc":true}}"""u8.ToArray(), topic: "request/topic/read/gs/g");
        var pingResponse = malformed ? Convert.FromHexString("D00100") : Convert.FromHexString("D000");
        using var broker = new FragmentedStream([
            .. Convert.FromHexString("2003000000"), .. Convert.FromHexString("900400010001"),
            .. incoming, .. pingResponse, .. MqttPubAckPacket.EncodeSuccess(2)]);
        var session = await MqttShortReadSession.OpenAsync(broker, "xreg1", "request/topic", 30, 4096, 4096,
            16, CancellationToken.None, serveRegistry: true);
        var source = new TestSource();
        ValueTask<MqttShortReadExchange> Process() => session.ProcessNextAsync(5, new(), new(),
            (topic, _) => ValueTask.FromResult(topic == "reply/topic"), source, _ => "local", CancellationToken.None);
        if (malformed)
        {
            var failure = await Assert.That(async () => await session.PingAsync(CancellationToken.None))
                .Throws<FederationException>();
            await Assert.That(failure!.Message).Contains("PINGRESP must be empty");
            await Assert.That(async () => await Process()).Throws<InvalidOperationException>();
            await Assert.That(source.Reads).IsEqualTo(0);
        }
        else
        {
            await session.PingAsync(CancellationToken.None);
            await Assert.That(broker.Writes.Count).IsEqualTo(3);
            await Process();
            await Assert.That(source.Reads).IsEqualTo(1);
            await Assert.That(MqttPubAckPacket.Decode(broker.Writes[3], 42, 4, 0).Accepted).IsTrue();
        }
        await Assert.That(Convert.ToHexString(broker.Writes[2])).IsEqualTo("C000");
    }

    [Test]
    public async Task BrokerSessionDoesNotAcknowledgeEarlyDeliveryWhenSubscriptionIsDenied()
    {
        var incoming = Frame(RequestProperties(), """{"operation":"entity","target":"/gs/g"}"""u8.ToArray());
        using var broker = new FragmentedStream([
            .. Convert.FromHexString("2003000000"), .. incoming, .. Convert.FromHexString("900400010087")]);
        var failure = await Assert.That(async () => await MqttShortReadSession.OpenAsync(broker, "xreg1",
            "request/topic", 30, 4096, 4096, 16, CancellationToken.None)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(broker.Writes.Select(frame => frame[0]).SequenceEqual(new byte[] { 0x10, 0x82 })).IsTrue();
    }

    [Test]
    [Arguments("accepted")]
    [Arguments("wrong-id")]
    [Arguments("rejected")]
    public async Task BrokerSessionDefersEarlyDeliveryAndWaitsForItsReplyAck(string acknowledgement)
    {
        var properties = RequestProperties();
        var incoming = Frame(properties, """{"flags":{"doc":true}}"""u8.ToArray(), topic: "request/topic/read/gs/g");
        var second = Frame(properties, """{"flags":{"doc":true}}"""u8.ToArray(), 44, "request/topic/read/gs/g");
        var firstAck = acknowledgement switch
        {
            "accepted" => MqttPubAckPacket.EncodeSuccess(2),
            "wrong-id" => MqttPubAckPacket.EncodeSuccess(9),
            "rejected" => Convert.FromHexString("400400028700"),
            _ => throw new ArgumentOutOfRangeException(nameof(acknowledgement))
        };
        using var broker = new FragmentedStream([
            .. Convert.FromHexString("2003000000"), .. incoming, .. Convert.FromHexString("900400010001"),
            .. second, .. firstAck,
            .. MqttPubAckPacket.EncodeSuccess(3)]);
        var session = await MqttShortReadSession.OpenAsync(broker, "xreg1", "request/topic", 30, 4096, 4096,
            16, CancellationToken.None, serveRegistry: true);
        await Assert.That(broker.Writes.Select(frame => frame[0]).SequenceEqual(new byte[] { 0x10, 0x82 })).IsTrue();
        var source = new TestSource();
        ValueTask<MqttShortReadExchange> Process() => session.ProcessNextAsync(5, new(), new(),
            (topic, _) => ValueTask.FromResult(topic == "reply/topic"), source, _ => "local", CancellationToken.None);
        if (acknowledgement != "accepted")
        {
            var failure = await Assert.That(async () => await Process()).Throws<FederationException>();
            await Assert.That(failure!.Message).Contains(acknowledgement == "wrong-id"
                ? "does not identify the outstanding publication" : "broker rejected the reply publication");
            await Assert.That(async () => await Process()).Throws<InvalidOperationException>();
            await Assert.That(source.Reads).IsEqualTo(1);
            await Assert.That(broker.Writes.Count).IsEqualTo(4);
        }
        else
        {
            await Process();
            await Process();
            await Assert.That(source.Reads).IsEqualTo(2);
            await Assert.That(MqttPubAckPacket.Decode(broker.Writes[4], 44, 4, 0).Accepted).IsTrue();
            await Assert.That(MqttPublishPacket.Decode(broker.Writes[5], 4096, 2).PacketIdentifier).IsEqualTo((ushort?)3);
        }
        await Assert.That(MqttPubAckPacket.Decode(broker.Writes[2], 42, 4, 0).Accepted).IsTrue();
        var publish = MqttPublishPacket.Decode(broker.Writes[3], 4096, 2);
        await Assert.That(publish.PacketIdentifier).IsEqualTo((ushort?)2);
        await Assert.That(publish.Properties.Topic).IsEqualTo("reply/topic");
        await Assert.That(publish.Properties.UserProperties.Single(property => property.Key == "__stat").Value)
            .IsEqualTo("200");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OrdinaryMutationStaysCommittedWhenItsReplyIsNotAcknowledged(bool rejected)
    {
        const string xid = "/gs/g/rs/r/versions/new";
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-reply-loss-");
        var options = new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        };
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        try
        {
            byte[] incoming;
            using (var files = LocalFileStore.Initialize(directory.FullName))
            using (var persistence = new LocalRegistryPersistence(files))
            {
                var engine = new RegistryEngine(options, persistence, new DeploymentPolicy());
                await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(xid))
                {
                    Metadata = RegistryJson.Parse("""{"name":"original"}""")
                }, new(caller));
                string epoch;
                using (var snapshot = await persistence.ReadSnapshotAsync())
                {
                    epoch = snapshot.Find(xid)!.Metadata.RootElement.GetProperty("attributes").GetProperty("epoch").GetRawText();
                }
                var payload = Encoding.UTF8.GetBytes($$$"""
                    {"body":{"epoch":{{{epoch}}},"name":"committed"}}
                    """);
                incoming = Frame(RequestProperties(), payload, topic: "request/topic/update" + xid);
                using var broker = OpenBroker(incoming, rejected ? Convert.FromHexString("400400028700") : []);
                var session = await OpenSessionAsync(broker);
                var failure = await Assert.That(async () => await ProcessAsync(session, engine)).Throws<FederationException>();

                await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
                await Assert.That(failure.Message).Contains(rejected ? "rejected the reply" : "disconnected");
                var body = await PublishedBodyAsync(broker);
                if (body.TryGetProperty("error", out var error))
                {
                    throw new InvalidOperationException($"Expected a committed mutation, got {error.GetRawText()}.");
                }
                await Assert.That(body.GetProperty("result").GetProperty("value").GetProperty("xid").GetString())
                    .IsEqualTo(xid);
            }

            using var reopened = LocalFileStore.Open(directory.FullName);
            using var restored = new LocalRegistryPersistence(reopened);
            var replayEngine = new RegistryEngine(options, restored, new DeploymentPolicy());
            using var replayBroker = OpenBroker(incoming, MqttPubAckPacket.EncodeSuccess(2));
            await ProcessAsync(await OpenSessionAsync(replayBroker), replayEngine);
            var replay = await PublishedBodyAsync(replayBroker);
            await Assert.That(replay.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
            using var retained = await restored.ReadSnapshotAsync();
            await Assert.That(retained.Find(xid)!.Metadata.RootElement.GetProperty("attributes").GetProperty("name")
                .GetString()).IsEqualTo("committed");
            await Assert.That(retained.GetChildren("$events").Count()).IsEqualTo(2);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        static FragmentedStream OpenBroker(byte[] incoming, byte[] ack) =>
            new([.. Convert.FromHexString("2003000000900400010001"), .. incoming, .. ack]);

        static ValueTask<MqttShortReadSession> OpenSessionAsync(FragmentedStream broker) =>
            MqttShortReadSession.OpenAsync(broker, "xreg1", "request/topic", 30, 4096, 4096, 16, CancellationToken.None, serveRegistry: true);

        ValueTask<MqttShortReadExchange> ProcessAsync(MqttShortReadSession session, RegistryEngine engine) =>
            session.ProcessNextAsync(5, new(), new(), (topic, _) => ValueTask.FromResult(topic == "reply/topic"),
                new TestSource(), _ => "local", CancellationToken.None,
                versionDeletion: new(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
                {
                    EnableMetadataWrites = true,
                    EnableMetadataReads = true
                }, broker: new Uri("mqtts://broker.example:8883"));

        static async Task<JsonElement> PublishedBodyAsync(FragmentedStream broker)
        {
            await Assert.That(broker.Writes.Count).IsEqualTo(4);
            var publication = MqttPublishPacket.Decode(broker.Writes[3], 4096, 3);
            await Assert.That(publication.Properties.UserProperties.Single(property => property.Key == "__stat").Value)
                .IsEqualTo("200");
            return RegistryJson.Parse(publication.Payload.Span).RootElement;
        }
    }

    [Test]
    public async Task StreamReadsOneFragmentedFrameAtATimeAndRecognizesCleanEof()
    {
        var publish = Frame([], new byte[128]);
        byte[] pingResponse = [0xd0, 0];
        using var stream = new FragmentedStream([.. publish, .. pingResponse]);
        var first = await MqttPacketStream.ReadAsync(stream, publish.Length, CancellationToken.None);
        await Assert.That(first!.SequenceEqual(publish)).IsTrue();
        await Assert.That(stream.Position).IsEqualTo((long)publish.Length);
        var second = await MqttPacketStream.ReadAsync(stream, 2, CancellationToken.None);
        await Assert.That(second!.SequenceEqual(pingResponse)).IsTrue();
        await Assert.That(await MqttPacketStream.ReadAsync(stream, 2, CancellationToken.None)).IsNull();
    }

    [Test]
    [Arguments("incomplete-length", 2)]
    [Arguments("noncanonical", 3)]
    [Arguments("exceeds-cap", 3)]
    [Arguments("truncated-body", 3)]
    public async Task StreamRejectsFramingFailuresBeforeReadingUnnecessaryBytes(string scenario, int consumed)
    {
        byte[] bytes = scenario switch
        {
            "incomplete-length" => [0x32, 0x80],
            "noncanonical" => [0x32, 0x81, 0, 1],
            "exceeds-cap" => [0x32, 0x80, 1, 1, 2, 3],
            _ => [0x32, 2, 1]
        };
        using var stream = new FragmentedStream(bytes);
        var failure = await Assert.That(async () => await MqttPacketStream.ReadAsync(stream, 32, CancellationToken.None))
            .Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(scenario == "exceeds-cap"
            ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage);
        await Assert.That(stream.Position).IsEqualTo((long)consumed);
    }

    [Test]
    [Arguments("200", true)]
    [Arguments("400", false)]
    [Arguments("503", false)]
    public async Task ReplyEncodingPreservesCorrelationAndChecksTheExactPacketBound(string status, bool application)
    {
        var correlation = Convert.FromHexString("00112233445546778899AABBCCDDEEFF");
        var request = new MqttPublishProperties("request/topic", 1, false, "réponse/topic",
            correlation, 20, "application/json", 1, []);
        var payload = application
            ? Encoding.UTF8.GetBytes("{\"error\":{\"code\":\"unsupported_operation\",\"message\":\"" +
                new string('x', 100) + "\"}}") : [];
        var bytes = MqttPublishPacket.EncodeReply(request, 191, 8, status, payload, 4096);
        var atLimit = MqttPublishPacket.EncodeReply(request, 191, 8, status, payload, bytes.Length);
        await Assert.That(atLimit.SequenceEqual(bytes)).IsTrue();
        var oversize = await Assert.That(() =>
            MqttPublishPacket.EncodeReply(request, 191, 8, status, payload, bytes.Length - 1)).Throws<FederationException>();
        await Assert.That(oversize!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        var decoded = MqttPublishPacket.Decode(bytes, bytes.Length, maxUserProperties: 2);
        await Assert.That(decoded.PacketIdentifier).IsEqualTo((ushort?)191);
        await Assert.That(decoded.Properties.ResponseTopic).IsNull();
        await Assert.That(decoded.Properties.Topic).IsEqualTo(request.ResponseTopic);
        await Assert.That(decoded.Properties.CorrelationData.Span.SequenceEqual(correlation)).IsTrue();
        await Assert.That(decoded.Payload.Span.SequenceEqual(payload)).IsTrue();
        var admitted = MqttEnvelope.TryValidateReply(decoded.Properties, request.ResponseTopic!, correlation,
            decoded.Payload.Length, out var actualStatus);
        await Assert.That(admitted).IsTrue();
        await Assert.That(actualStatus).IsEqualTo(status);
    }

    [Test]
    [Arguments("200", false)]
    [Arguments("204", false)]
    [Arguments("400", true)]
    [Arguments("201", true)]
    public async Task ReplyEncodingCannotConfuseApplicationResultsWithEnvelopeErrors(string status, bool withPayload)
    {
        var request = new MqttPublishProperties("request/topic", 1, false, "reply/topic",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 20, "application/json", 1, []);
        var payload = withPayload ? "{}"u8.ToArray() : [];
        var error = await Assert.That(() =>
            MqttPublishPacket.EncodeReply(request, 1, 8, status, payload, 4096)).Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    public async Task DecodedFrameRetainsPayloadAndPropertiesForBindingAdmission()
    {
        var payload = """{"operation":"entity","target":"/gs/g"}"""u8.ToArray();
        var frame = Frame(RequestProperties(), payload);
        var publish = MqttPublishPacket.Decode(frame, frame.Length, maxUserProperties: 1);
        await Assert.That(publish.PacketIdentifier).IsEqualTo((ushort?)42);
        await Assert.That(publish.Properties.MessageExpiryInterval).IsEqualTo((uint?)20);
        await Assert.That(publish.Payload.Span.SequenceEqual(payload)).IsTrue();
        await Assert.That(MqttEnvelope.ValidateRequest(publish.Properties, "request/topic").ToString()).IsEqualTo("Admitted");
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish.Properties, "request/topic", publish.Payload,
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "reply/topic"), (request, _) =>
            {
                if (request.Target.EscapedPath != "/gs/g")
                {
                    throw new InvalidOperationException("The binary delivery changed the exact request target.");
                }
                return ValueTask.FromResult<(RegistryJson, RegistryResourceDefinition?)>((RegistryJson.Parse("""
                    {"value":{"name":"accepted"},
                     "origin":{"source":"local","selectedxid":"/gs/g","revision":null}}
                    """), null));
            }, CancellationToken.None);
        await Assert.That(reply!.RootElement.GetProperty("result").GetProperty("value").GetProperty("name").GetString())
            .IsEqualTo("accepted");
        var response = MqttPublishPacket.Decode(MqttPublishPacket.EncodeReply(publish.Properties, 43, 5, "200",
            Encoding.UTF8.GetBytes(reply.RootElement.GetRawText()), 4096), 4096, maxUserProperties: 2);
        await Assert.That(response.Properties.Topic).IsEqualTo("reply/topic");
        await Assert.That(response.Properties.CorrelationData.Span.SequenceEqual(publish.Properties.CorrelationData.Span)).IsTrue();
        await Assert.That(RegistryJson.Parse(response.Payload.Span).RootElement.GetRawText())
            .IsEqualTo(reply.RootElement.GetRawText());
        var error = await Assert.That(() => MqttPublishPacket.Decode(frame, frame.Length, maxUserProperties: 0))
            .Throws<FederationException>();
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
    }

    [Test]
    [Arguments("duplicate-expiry")]
    [Arguments("invalid-utf8")]
    [Arguments("topic-alias")]
    [Arguments("truncated-property")]
    [Arguments("noncanonical-length")]
    [Arguments("trailing-byte")]
    [Arguments("zero-packet-id")]
    [Arguments("invalid-qos")]
    [Arguments("length-limit")]
    public async Task DecoderRejectsInvalidOrUnboundedFrames(string scenario)
    {
        var frame = scenario switch
        {
            "duplicate-expiry" => Frame([2, 0, 0, 0, 1, 2, 0, 0, 0, 2], []),
            "invalid-utf8" => Frame([3, 0, 2, 0xc0, 0x80], []),
            "topic-alias" => Frame([0x23, 0, 1], []),
            "truncated-property" => Frame([9, 0, 2, 1], [2]),
            _ => Frame([], [])
        };
        switch (scenario)
        {
            case "noncanonical-length": frame = [frame[0], (byte)(frame[1] | 0x80), 0, .. frame[2..]]; break;
            case "trailing-byte": frame = [.. frame, 0]; break;
            case "zero-packet-id": frame[^2] = 0; break;
            case "invalid-qos": frame[0] = 0x36; break;
        }
        var failure = await Assert.That(() => MqttPublishPacket.Decode(frame,
            scenario == "length-limit" ? frame.Length - 1 : 4096, maxUserProperties: 16)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(scenario == "length-limit"
            ? FederationErrorCode.LimitExceeded : FederationErrorCode.InvalidPackage);
    }

    private static byte[] RequestProperties()
    {
        var properties = new List<byte> { 0x01, 1, 0x02, 0, 0, 0, 20, 0x03 };
        Text(properties, "application/json");
        properties.Add(0x08);
        Text(properties, "reply/topic");
        properties.AddRange([0x09, 0, 16, 0, 1, 2, 3, 4, 5, 0x46, 7, 0x88, 9, 10, 11, 12, 13, 14, 15]);
        properties.AddRange([0x0b, 1, 0x0b, 2, 0x26]);
        Text(properties, "__protVer");
        Text(properties, "1.0");
        return [.. properties];
    }

    private static byte[] Frame(byte[] properties, byte[] payload, byte packetIdentifier = 42, string topic = "request/topic")
    {
        var remaining = new List<byte>();
        Text(remaining, topic);
        remaining.AddRange([0, packetIdentifier]);
        VariableInteger(remaining, properties.Length);
        remaining.AddRange(properties);
        remaining.AddRange(payload);
        var frame = new List<byte> { 0x32 };
        VariableInteger(frame, remaining.Count);
        frame.AddRange(remaining);
        return [.. frame];
    }

    private static void Text(List<byte> output, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        output.Add((byte)(bytes.Length >> 8));
        output.Add((byte)bytes.Length);
        output.AddRange(bytes);
    }

    private static void VariableInteger(List<byte> output, int value)
    {
        do
        {
            var part = value & 127;
            value >>= 7;
            output.Add((byte)(value == 0 ? part : part | 128));
        } while (value != 0);
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
        internal List<byte[]> Writes { get; } = [];

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestSource : IFederationReadSource
    {
        public NativeRegistryContext Context { get; } = new("test", "https://not-a-wire-origin.test");
        public JsonElement Capabilities => default;
        public RegistryModel Model { get; } = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{"gs":{"singular":"g"}}}"""));
        internal int Reads { get; private set; }

        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            Reads++;
            return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, Context,
                RegistryJson.Parse("""{"entity":{"xid":"/gs/g","self":"#/entity","name":"read"}}""").RootElement));
        }
    }

    private sealed class DeploymentRequesterBroker(string requestTopic, string replyTopic,
        HttpsDeploymentReply.Committed committed, bool successArrives,
        Func<DeploymentRequest, HttpsDeploymentReply?>? respond = null, int maxChunkBytes = 4,
        int brokerPacketLimit = 4096, bool delayReply = false, bool lateCommitError = false) : MemoryStream
    {
        private readonly Queue<byte> _incoming = new();
        private ushort _nextReply = 20;
        internal List<DeploymentRequest> Requests { get; } = [];
        internal List<(int Packet, int Payload)> RequestSizes { get; } = [];
        internal int ReplyAcknowledgments { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty || !_incoming.TryDequeue(out var value)) { return ValueTask.FromResult(0); }
            buffer.Span[0] = value;
            return ValueTask.FromResult(1);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (buffer.Span[0])
            {
                case 0x10:
                    Enqueue([0x20, 0x08, 0, 0, 5, 0x27, (byte)(brokerPacketLimit >> 24), (byte)(brokerPacketLimit >> 16),
                        (byte)(brokerPacketLimit >> 8), (byte)brokerPacketLimit]);
                    break;
                case 0x82: Enqueue(Convert.FromHexString("900400010001")); break;
                case 0x32:
                    var packet = MqttPublishPacket.Decode(buffer.ToArray(), 4096, 0);
                    var request = MqttDeploymentRequest.Decode(packet.Payload.Span, new(), maxChunkBytes);
                    Requests.Add(request);
                    RequestSizes.Add((buffer.Length, packet.Payload.Length));
                    var first = respond?.Invoke(request) ?? (request is DeploymentRequest.Limits
                        ? (HttpsDeploymentReply)new HttpsDeploymentReply.Limits(16, 4, 4096, 16, 1, 60, 10)
                        : new HttpsDeploymentReply.Error("stage_unavailable", null, null, null));
                    if (!lateCommitError) { Reply(packet, first); }
                    Enqueue(MqttPubAckPacket.EncodeSuccess(packet.PacketIdentifier!.Value));
                    if (lateCommitError)
                    {
                        Reply(packet, first);
                        if (request is DeploymentRequest.Commit)
                        {
                            Reply(packet, new HttpsDeploymentReply.Error("stage_unavailable", null, null, null));
                        }
                    }
                    if (request is DeploymentRequest.Commit && successArrives) { Reply(packet, committed); }
                    if (delayReply) { return new ValueTask(Task.Delay(TimeSpan.FromSeconds(1.1), cancellationToken)); }
                    break;
                case 0x40:
                    _ = MqttPubAckPacket.Decode(buffer, (ushort)(20 + ReplyAcknowledgments), 4, 0);
                    ReplyAcknowledgments++;
                    break;
                default: throw new InvalidDataException("Unexpected MQTT deployment packet.");
            }
            return ValueTask.CompletedTask;
        }

        private void Reply(MqttPublishPacket packet, HttpsDeploymentReply result) =>
            Enqueue(MqttPublishPacket.EncodeDeploymentReply(packet.Properties, requestTopic, replyTopic, _nextReply++, 5,
                HttpsDeploymentResponse.EncodeMqtt(result, new()), 4096));

        private void Enqueue(byte[] packet)
        {
            foreach (var value in packet) { _incoming.Enqueue(value); }
        }
    }

    private sealed class RequesterBroker(string status) : MemoryStream
    {
        private readonly Queue<byte> _incoming = new();
        internal List<MqttPublishPacket> Requests { get; } = [];
        internal List<ushort> ReplyAcknowledgments { get; } = [];

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty || !_incoming.TryDequeue(out var value)) { return ValueTask.FromResult(0); }
            buffer.Span[0] = value;
            return ValueTask.FromResult(1);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (buffer.Span[0])
            {
                case 0x10:
                    Enqueue(Convert.FromHexString("2003000000"));
                    break;
                case 0x82:
                    Enqueue(Convert.FromHexString("900400010001"));
                    break;
                case 0x32:
                    var request = MqttPublishPacket.Decode(buffer.ToArray(), 4096, 16);
                    if (MqttEnvelope.ValidateRequest(request.Properties, "request/topic/read/gs/g") != MqttEnvelopeDisposition.Admitted)
                    {
                        throw new InvalidDataException("A broker-observed request did not satisfy its envelope contract.");
                    }
                    var wrong = request.Properties.CorrelationData.ToArray();
                    wrong[^1] ^= 1;
                    var first = (ushort)(10 + Requests.Count * 2);
                    Requests.Add(request);
                    Enqueue(MqttPublishPacket.EncodeReply(request.Properties with { CorrelationData = wrong }, first,
                        5, "200", """{"error":{"code":"not_found"}}"""u8, 4096));
                    Enqueue(MqttPubAckPacket.EncodeSuccess(request.PacketIdentifier!.Value));
                    Enqueue(MqttPublishPacket.EncodeReply(request.Properties, (ushort)(first + 1), 5, status,
                        status == "200" ? """
                            {"result":{"value":{"name":"selected"},"origin":{"source":"local","selectedxid":"/gs/g","revision":null}}}
                            """u8 : [], 4096));
                    break;
                case 0x40:
                    var id = (ushort)(10 + ReplyAcknowledgments.Count);
                    ReplyAcknowledgments.Add(MqttPubAckPacket.Decode(buffer, id, 4, 0).PacketIdentifier);
                    break;
                default: throw new InvalidDataException("Unexpected MQTT packet in the scripted requester exchange.");
            }
            return ValueTask.CompletedTask;
        }

        private void Enqueue(byte[] packet)
        {
            foreach (var value in packet) { _incoming.Enqueue(value); }
        }
    }
}
