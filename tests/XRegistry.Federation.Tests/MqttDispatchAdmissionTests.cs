// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttDispatchAdmissionTests
{
    [Test]
    [Arguments("unbound/request", "grant/alice/reply", 129, null)]
    [Arguments("grant/alice/request", "foreign/reply", 128, null)]
    [Arguments("grant/alice/request", "grant/alice/reply", 128, "invalid_request")]
    [Arguments("grant/alice/request", "grant/alice/reply", 129, "limit_exceeded")]
    public async Task MqttDispatchLiveGrantGatesMalformedJson(string requestTopic, string replyTopic, int bytes, string? error)
    {
        var admitted = error is not null;
        var fixture = new MqttNativeMutationReplyTests.MqttDispatchFixture(false);
        var engine = fixture.Route.Engine;
        var group = RegistryPath.Parse("/gs/g");
        await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(fixture.Alice));
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-admission-");
        try
        {
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "xreg-deploy/1:test",
                StagingDirectory = directory.FullName,
                TimeProvider = new FixedClock(),
                MaxControlBytes = 128
            });
            var topics = new MqttDeploymentTopics("broker-a", "grant/alice/request", "grant/alice/reply");
            await receiver.ProvisionMqttGrantAsync(new("alice", group, "rs", ["r"], ["name"]), topics);
            var request = new DeploymentRequest.Limits();
            var payload = MqttDeploymentRequest.Encode(request, receiver.ControlLimits, receiver.MaxChunkBytes);
            var (frame, correlation) = MqttPublishPacket.EncodeDeploymentRequest(topics.Request, topics.Reply, 1, 10, payload, 4096);
            var delivery = MqttPublishPacket.Decode(frame, 4096, 0);
            var malformed = delivery with
            {
                Properties = delivery.Properties with { Topic = requestTopic, ResponseTopic = replyTopic },
                Payload = System.Text.Encoding.UTF8.GetBytes("{".PadRight(bytes))
            };
            var resolutions = 0;
            var replies = new List<byte[]>();
            var handled = await receiver.DispatchMqttAsync(malformed, topics.BrokerIdentity, 2, 4096, (_, _) =>
            {
                resolutions++;
                return ValueTask.FromResult<ClaimsPrincipal?>(fixture.Alice);
            }, (bytes, _) =>
            {
                replies.Add(bytes.ToArray());
                return ValueTask.CompletedTask;
            }, TimeSpan.Zero, CancellationToken.None);

            await Assert.That(handled).IsEqualTo(admitted);
            await Assert.That(resolutions).IsEqualTo(admitted ? 1 : 0);
            await Assert.That(replies.Count).IsEqualTo(admitted ? 1 : 0);
            if (!admitted) { return; }
            var reply = MqttPublishPacket.Decode(replies.Single(), 4096, 0);
            var result = MqttDeploymentReply.Decode(request, reply.Properties, topics.Reply, correlation, 10, reply.Payload.Span, new());
            await Assert.That(((HttpsDeploymentReply.Error)result).Code).IsEqualTo(error);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }
}
