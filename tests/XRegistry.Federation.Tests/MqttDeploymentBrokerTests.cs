// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using TUnit.Core.Exceptions;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttDeploymentBrokerTests
{
    internal const string SharedBroker = "AuthenticatedMqttBroker";

    [Test]
    [NotInParallel(SharedBroker)]
    public async Task BrokerEnforcesPublisherRolesAndDeploymentConvergesAfterLostCommitReply()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null)
        {
            throw new SkipTestException("Set XREGISTRY_TEST_MQTT_BROKER to run the dedicated broker fixture.");
        }

        var endpoint = new Uri(address);
        var certificatePath = RequiredEnvironment("XREGISTRY_TEST_MQTT_CA");
        using var root = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(certificatePath));
        var senderKey = Encoding.UTF8.GetBytes(RequiredEnvironment("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"));
        var receiverKey = Encoding.UTF8.GetBytes(RequiredEnvironment("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"));
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-broker-");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        const string requests = "qualification/deployment/request";
        const string replies = "qualification/deployment/reply";
        try
        {
            await RejectCrossRolePublish("xregbadSender", "xregsender", senderKey, replies, requests);
            await RejectCrossRolePublish("xregbadReceiver", "xregreceiver", receiverKey, requests, replies);
            await RejectPublishOnlyTopicDelivery("xregsender", senderKey, requests, replies);
            await RejectPublishOnlyTopicDelivery("xregreceiver", receiverKey, replies, requests);

            var group = RegistryPath.Parse("/gs/g");
            var source = RegistryPath.Parse("/gs/origin/rs/r/versions/v1");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v1");
            var recoveryTarget = RegistryPath.Parse("/gs/g/rs/recovery/versions/v1");
            var persistence = new CommitReplyBarrier(new InMemoryRegistryPersistence());
            var context = new RegistryOperationContext(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "broker-test")));
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "test",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""))
            }, persistence, new TestPolicy());
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, context, token);
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "test",
                Binding = "xreg-deploy/1:qualification",
                StagingDirectory = directory.CreateSubdirectory("staging").FullName,
                MaxChunkBytes = 2
            });
            var grant = await MqttDeploymentReceiverHost.ProvisionGrantAsync(receiver, endpoint, requests, replies,
                new("deployer", group, "rs", ["r", "recovery"], ["name"]) { AllowReplace = true }, token);
            await using var host = await MqttDeploymentReceiverHost.OpenAsync(receiver,
                new(endpoint, "xregreceiver", requests, "xregreceiver") { TrustRoot = root },
                grant, receiverKey, _ => ValueTask.FromResult<ClaimsPrincipal?>(context.Caller), token);
            var senderConnection = new MqttDeploymentSenderConnection(endpoint, "xregsender", requests, replies, "xregsender")
            { TrustRoot = root };
            var journal = directory.CreateSubdirectory("journal").FullName;
            ValueTask<MqttDeploymentSender> OpenSenderAsync() => MqttDeploymentSender.OpenAsync(
                senderConnection, senderKey, journal, grant.Generation, static (_, left, right) => left.GetRawText() == right.GetRawText(), token);
            using var sender = await OpenSenderAsync();

            var replyPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var serving = ServeAsync();
            try
            {
                byte[] bytes = [0xff, 0x00, 0x0d, 0x0a, 0xfb];
                var descriptor = new DeploymentDescriptor((ulong)bytes.Length,
                    "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), "application/octet-stream");
                var fields = new Dictionary<string, JsonElement> { ["name"] = RegistryJson.Parse("\"broker-write\"").RootElement };
                var mapping = HttpsDeploymentMapping.FromCapturedVersion("qualification", source, target, fields, descriptor,
                    _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)),
                    _ => ValueTask.FromResult(true), continuityVerified: true, independentlyNew: true);

                var written = (await sender.RunAsync([mapping], token)).Items.Single();
                await Assert.That(written.Status).IsEqualTo(HttpsDeploymentSyncStatus.Written);
                await Assert.That(written.Write?.Document).IsEqualTo(descriptor);
                var stored = await engine.ExecuteAsync(new(RegistryAction.Read, target), context, token);
                await using var document = stored.Document!.OpenRead();
                using var buffer = new MemoryStream();
                await document.CopyToAsync(buffer, token);
                await Assert.That(buffer.ToArray().SequenceEqual(bytes)).IsTrue();
                await Assert.That(stored.ContentType).IsEqualTo("application/octet-stream");

                var converged = (await sender.RunAsync([mapping], token)).Items.Single();
                await Assert.That(converged.Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
                await Assert.That(converged.Write).IsNull();

                var recoveryMapping = HttpsDeploymentMapping.FromCapturedVersion("recovery", source, recoveryTarget, fields,
                    descriptor, _ => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false)),
                    _ => ValueTask.FromResult(true), continuityVerified: true, independentlyNew: true);
                persistence.Arm();
                var pending = sender.RunAsync([recoveryMapping], token).AsTask();
                try
                {
                    await persistence.Published.Task.WaitAsync(token);
                    // Start a fresh session for this fixture's own sender client ID without subscribing to replies.
                    await using var replacement = await MqttTlsConnection.ConnectAsync(endpoint, TimeSpan.FromSeconds(10), root, token);
                    _ = await MqttConnectHandshake.OpenAsync(replacement, senderConnection.ClientId, 30, 4096, 4096,
                        new(senderConnection.UserName, senderKey), token);
                    var lost = (await pending.WaitAsync(token)).Items.Single();
                    await Assert.That(lost.Status).IsEqualTo(HttpsDeploymentSyncStatus.Unresolved);
                    await Assert.That(lost.Write).IsNull();
                    var failure = lost.Failure as DeploymentCommitIndeterminateException;
                    var transport = (failure?.InnerException as MqttDeploymentCommitUnknownException)?.InnerException;
                    await Assert.That(transport is FederationException { Code: FederationErrorCode.Unavailable } or IOException)
                        .IsTrue();
                }
                finally
                {
                    persistence.ReleaseReply.TrySetResult();
                }

                await replyPublished.Task.WaitAsync(token);
                sender.Dispose();
                using var recoveredSender = await OpenSenderAsync();
                var recovered = (await recoveredSender.RunAsync([recoveryMapping], token)).Items.Single();
                await Assert.That(recovered.Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
                await Assert.That(recovered.Write).IsNull();
                await Assert.That(persistence.DocumentCommitCount).IsEqualTo(1);
                var recoveredVersion = await engine.ExecuteAsync(new(RegistryAction.Read, recoveryTarget), context, token);
                await using var recoveredDocument = recoveredVersion.Document!.OpenRead();
                using var recoveredBytes = new MemoryStream();
                await recoveredDocument.CopyToAsync(recoveredBytes, token);
                await Assert.That(recoveredBytes.ToArray().SequenceEqual(bytes)).IsTrue();
            }
            finally
            {
                await lifetime.CancelAsync();
                await serving;
            }

            async Task ServeAsync()
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        var processed = await host.ProcessNextAsync(token);
                        if (persistence.Published.Task.IsCompleted && processed.Replied)
                        {
                            replyPublished.TrySetResult();
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(senderKey);
            CryptographicOperations.ZeroMemory(receiverKey);
            directory.Delete(recursive: true);
        }

        async Task RejectCrossRolePublish(string clientId, string userName, byte[] password, string topic, string responseTopic)
        {
            await using var stream = await MqttTlsConnection.ConnectAsync(endpoint, TimeSpan.FromSeconds(10), root, token);
            _ = await MqttConnectHandshake.OpenAsync(stream, clientId, 30, 4096, 4096, new(userName, password), token);
            var data = MqttDeploymentRequest.Encode(new DeploymentRequest.Limits(), new(), 1);
            var (packet, _) = MqttPublishPacket.EncodeDeploymentRequest(topic, responseTopic, 1, 10, data, 4096);
            await stream.WriteAsync(packet, token);
            var response = await MqttPacketStream.ReadAsync(stream, 4096, token);
            var receipt = MqttPubAckPacket.Decode(response!, 1, 4096, 0);
            await Assert.That(receipt.ReasonCode).IsEqualTo((byte)0x87);
        }

        async Task RejectPublishOnlyTopicDelivery(string user, byte[] password, string topic, string responseTopic)
        {
            await using var observing = await MqttTlsConnection.ConnectAsync(endpoint, TimeSpan.FromSeconds(10), root, token);
            _ = await MqttConnectHandshake.OpenAsync(observing, "xregAclWatch", 30, 4096, 4096, new(user, password), token);
            // A wildcard filter is allowed by MQTT, but broker ACLs must still exclude the other role's deliveries.
            byte[] subscribe = [0x82, 0, 0, 1, 0, 0, 0, .. "qualification/deployment/#"u8, 0x29];
            subscribe[1] = (byte)(subscribe.Length - 2);
            subscribe[6] = (byte)(subscribe.Length - 8);
            await observing.WriteAsync(subscribe, token);
            var subscription = await MqttPacketStream.ReadAsync(observing, 4096, token);
            MqttSubscribePacket.RequireAcknowledgment(subscription!, 1, 4096, 0);

            await using var producing = await MqttTlsConnection.ConnectAsync(endpoint, TimeSpan.FromSeconds(10), root, token);
            _ = await MqttConnectHandshake.OpenAsync(producing, "xregAclProduce", 30, 4096, 4096, new(user, password), token);
            var (packet, _) = MqttPublishPacket.EncodeDeploymentRequest(topic, responseTopic, 1, 10, "{}"u8, 4096);
            await producing.WriteAsync(packet, token);
            var acknowledgment = await MqttPacketStream.ReadAsync(producing, 4096, token);
            await Assert.That(MqttPubAckPacket.Decode(acknowledgment!, 1, 4096, 0).Accepted).IsTrue();

            await observing.WriteAsync(new byte[] { 0xc0, 0 }, token);
            var next = await MqttPacketStream.ReadAsync(observing, 4096, token);
            await Assert.That(Convert.ToHexString(next!)).IsEqualTo("D000");
        }
    }

    private static string RequiredEnvironment(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Missing broker fixture setting {name}.");

    private sealed class CommitReplyBarrier(IRegistryPersistence inner) : IRegistryPersistence
    {
        private int _documentCommitCount;
        private bool _armed;
        internal TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DocumentCommitCount => Volatile.Read(ref _documentCommitCount);
        internal void Arm() => Volatile.Write(ref _armed, true);
        public bool IsReadOnly => inner.IsReadOnly;

        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default)
        {
            var commit = await inner.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            return Volatile.Read(ref _armed) && mutations.Any(mutation => mutation.DocumentAction == RegistryDocumentAction.Replace)
                ? new HeldCommit(commit, this) : commit;
        }

        private sealed class HeldCommit(IRegistryCommit innerCommit, CommitReplyBarrier barrier) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                var generation = await innerCommit.CommitAsync(cancellationToken);
                Interlocked.Increment(ref barrier._documentCommitCount);
                barrier.Published.TrySetResult();
                await barrier.ReleaseReply.Task;
                return generation;
            }

            public void Dispose() => innerCommit.Dispose();
        }
    }

    private sealed class TestPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(caller.FindFirst(ClaimTypes.NameIdentifier)?.Value == "deployer");
    }
}
