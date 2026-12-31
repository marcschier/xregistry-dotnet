// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativePaginationTests
{
    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task CommittedEventsUseDedicatedStructuredPublicationsAndNativeReadAddresses()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null) { throw new TUnit.Core.Exceptions.SkipTestException("Requires the MQTT broker fixture."); }
        var broker = new Uri(address);
        const string topic = "qualification/events";
        const string requests = "qualification/deployment/request";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var root = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            await File.ReadAllTextAsync(Setting("XREGISTRY_TEST_MQTT_CA"), token));
        await using var subscriber = await MqttTlsConnection.ConnectAsync(broker, TimeSpan.FromSeconds(15), root, token);
        _ = await MqttConnectHandshake.OpenAsync(subscriber, "eventSubscriber", 30, 65536, 65536,
            new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))), token);
        await subscriber.WriteAsync(MqttSubscribePacket.Encode(topic, 1, 65536, retainAsPublished: true), token);
        MqttSubscribePacket.RequireAcknowledgment((await MqttPacketStream.ReadAsync(subscriber, 65536, token))!, 1, 65536, 0);
        var publisher = new MqttRegistryEventSink(broker, "eventPublisher", requests, topic,
            ["qualification/deployment/reply"], (name, _, _) => ValueTask.FromResult(name == topic),
            new("xregreceiver", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"))), root);
        var caller = Principal("event-writer");
        var engine = await SeedAsync(caller, populate: false);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g%3A1"))
        {
            Metadata = RegistryJson.Parse("{}")
        }, new(caller), token);
        var batches = await engine.ReadEventBatchesAsync(new(caller), cancellationToken: token);
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in batches)
        {
            await publisher.PublishAsync(batch, token);
            foreach (var original in batch.Events.RootElement.EnumerateArray())
            {
                var frame = await MqttPacketStream.ReadAsync(subscriber, 65536, token);
                var packet = MqttPublishPacket.Decode(frame!, 65536, 0);
                await Assert.That(packet.Properties.ResponseTopic).IsNull();
                await Assert.That(packet.Properties.CorrelationData.IsEmpty).IsTrue();
                await Assert.That(packet.Properties.Retain).IsFalse();
                await Assert.That(packet.Properties.PayloadFormatIndicator).IsEqualTo((byte)1);
                var received = MqttRegistryEvent.Parse(broker, requests, topic, packet.Properties.Topic,
                    packet.Properties.ContentType!, packet.Payload.Span);
                var value = received.CloudEvent.RootElement;
                var subject = original.GetProperty("subject").GetString()!;
                subjects.Add(subject);
                await Assert.That(value.GetProperty("id").GetString()).IsEqualTo(original.GetProperty("id").GetString());
                await Assert.That(value.GetProperty("subject").GetString()).IsEqualTo(subject);
                await Assert.That(value.GetProperty("data").GetProperty("xid").GetString()).IsEqualTo(subject);
                await Assert.That(value.GetProperty("data").GetProperty("txid").GetString()).IsEqualTo(batch.CorrelationId);
                await Assert.That(value.GetProperty("xregtxid").GetString()).IsEqualTo(batch.CorrelationId);
                var expectedRoot = address + "/" + requests + "/read/";
                await Assert.That(value.GetProperty("source").GetString()).IsEqualTo(expectedRoot);
                await Assert.That(value.GetProperty("data").GetProperty("registry").GetString()).IsEqualTo(expectedRoot);
                if (subject == "/capabilities")
                {
                    await Assert.That(received.ReadAddress).IsEqualTo(address + "/" + requests + "/capabilities/read");
                }
                if (subject == "/gs/g%3A1") { await Assert.That(received.ReadAddress).IsEqualTo(expectedRoot + "gs/g%253A1"); }
                await subscriber.WriteAsync(MqttPubAckPacket.EncodeSuccess(packet.PacketIdentifier!.Value), token);
            }
        }
        await Assert.That(subjects.Contains("/capabilities")).IsTrue();
        await Assert.That(subjects.Contains("/gs/g%3A1")).IsTrue();
    }

    [Test]
    public async Task EventPolicyDeniesRpcTopicsAndPreflightsAllEventsBeforeConnecting()
    {
        var broker = new Uri("mqtts://never-contact.invalid");
        var count = 0;
        MqttRegistryEventSink Sink(string topic) => new(broker, "events", "tenant/rpc", topic,
            ["tenant/replies"], (_, _, _) => ValueTask.FromResult(++count == 1));
        foreach (var topic in new[] { "tenant/rpc", "tenant/rpc/read/", "tenant/replies", "events/#", "$share/group/event" })
        {
            await Assert.That(() => Sink(topic)).Throws<ArgumentException>();
        }
        var events = new RegistryInteractionEvents(new("https://registry.example"), "interaction", DateTimeOffset.UtcNow);
        events.Record(RegistryEventEntity.Group, RegistryEventAction.Created, "/gs/a", epoch: 1);
        events.Record(RegistryEventEntity.Group, RegistryEventAction.Created, "/gs/b", epoch: 1);
        var batch = new RegistryEventBatch(events.CorrelationId, RegistryJson.Parse(
            "[" + string.Join(',', events.Seal().Select(item => item.ToJson().RootElement.GetRawText())) + "]"));
        await Check.Error(() => Sink("tenant/events").PublishAsync(batch).AsTask(), FederationErrorCode.PolicyDenied);
        await Assert.That(count).IsEqualTo(2);
        await Check.Error(() => MqttRegistryEvent.Parse(broker, "tenant/rpc", "tenant/events", "tenant/replies",
            "application/cloudevents+json", "{}"u8), FederationErrorCode.PolicyDenied);
    }

    [Test]
    [Arguments(RegistryEventEntity.Model, "model")]
    [Arguments(RegistryEventEntity.ModelSource, "modelsource")]
    [Arguments(RegistryEventEntity.Capabilities, "capabilities")]
    public async Task StructuredMqttServiceEventsCheckSourceAndUseServiceTopics(RegistryEventEntity entity, string service)
    {
        var broker = new Uri("mqtts://broker.example");
        const string source = "mqtts://broker.example/tenant/rpc/read/";
        var events = new RegistryInteractionEvents(new(source), "tx", DateTimeOffset.UtcNow);
        events.Record(entity, RegistryEventAction.Updated, "/" + service);
        var item = JsonNode.Parse(events.Seal().Single().ToJson().RootElement.GetRawText())!;
        item["source"] = source;
        item["data"]!["registry"] = source;
        MqttRegistryEvent Parse(string topicBase) => MqttRegistryEvent.Parse(broker, topicBase, "event", "event",
            "application/cloudevents+json", Encoding.UTF8.GetBytes(item.ToJsonString()));
        await Assert.That(Parse("tenant/rpc").ReadAddress).IsEqualTo("mqtts://broker.example/tenant/rpc/" + service + "/read");
        await Check.Error(() => Parse("other/rpc"), FederationErrorCode.PolicyDenied);
        item["data"]!["txid"] = "other";
        await Assert.That(() => Parse("tenant/rpc")).Throws<InvalidDataException>();
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task NativePagesTraverseAnAuthenticatedBroker()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MQTT_BROKER to run the dedicated broker fixture.");
        }
        var endpoint = new Uri(address);
        const string requests = "qualification/deployment/request";
        const string replies = "qualification/deployment/reply";
        const int packetBudget = 64 * 1024;
        // The scenario opens many TLS connections; individual exchanges keep their own deadlines.
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = lifetime.Token;
        using var root = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            await File.ReadAllTextAsync(Setting("XREGISTRY_TEST_MQTT_CA"), token));
        var caller = Principal("authenticated-pagination");
        var clock = new PaginationClock();
        var policy = new AllowPolicy();
        var persistence = new InMemoryRegistryPersistence();
        var engine = await SeedAsync(caller, populate: true, timeProvider: clock, policy: policy, persistence: persistence);
        var context = new RegistryOperationContext(caller);
        const string exactDocument = "/ds/source/items/asset/versions/1";
        byte[] capturedBytes = [0, 0xff, 0x0d, 0x0a];
        using (var input = new MemoryStream(capturedBytes, writable: false))
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(exactDocument))
            {
                Document = input,
                ContentType = "application/octet-stream",
            }, context, token);
        }
        var modelSource = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/modelsource")), context, token);
        var captureModel = RegistryModel.Compile(modelSource.Metadata!);
        var exportEngine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = engine.PublicRoot,
            Model = captureModel,
        }, new BrokerReadOnlyProjection(persistence), policy);
        var export = await exportEngine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/export")),
            new RegistryOperationContext(caller)
            {
                ProjectReadCapabilities = static (core, _) =>
                {
                    var projected = JsonNode.Parse(core.RootElement.GetRawText())!;
                    projected["federation"] = new JsonObject { ["resolution"] = "producer" };
                    return RegistryJson.Parse(projected.ToJsonString());
                },
            }, token);
        var capture = new CapturedRegistryReadSource(Encoding.UTF8.GetBytes(export.Metadata!.RootElement.GetRawText()),
            captureModel, new("core-capture", engine.PublicRoot.AbsoluteUri, "before-broker-writes", isImmutable: true),
            new Dictionary<string, FederationDocument>(StringComparer.Ordinal)
            {
                [exactDocument] = new(capturedBytes, "application/octet-stream")
            }, cancellationToken: token);
        await CompareReadRoutesAsync(engine, caller, capture, exactDocument, capturedBytes, token);
        await using var receiver = await MqttRegistryReadHost.OpenAsync(endpoint, "paginationReceiver", requests,
            capture, (topic, _) => ValueTask.FromResult(topic == replies), static _ => "broker-capture",
            trustRoot: root, maxPacketBytes: packetBudget,
            versionDeletion: new(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
            {
                EnableMetadataReads = true,
                EnableDocumentReads = true,
                EnableResourceReads = true,
                EnableResourceUpsert = true,
                EnableResourceMutations = true,
                EnableGroupReads = true,
                EnableRegistryReads = true,
                EnableRegistryServiceReads = true
            },
            pagination: new(engine, (_, _) => ValueTask.FromResult<MqttPaginationCaller?>(new(caller, "authenticated-pagination"))),
            credentials: new("xregreceiver", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"))),
            cancellationToken: token);
        var sender = new MqttRegistryReader(endpoint, requests, replies, maxPacketBytes: packetBudget,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))));
        var initial = RegistryJson.Parse("""{"operation":"read","target":"/gs/g/rs","flags":{"doc":true},"page":{"limit":1}}""");
        var deniedReader = new MqttRegistryReader(endpoint, requests, replies, maxPacketBytes: 8192,
            credentials: new("xregsender", "invalid fixture password"u8.ToArray()));
        var denied = await Assert.That(async () => await deniedReader.ReadNativeCollectionAsync(
            initial, trustRoot: root, cancellationToken: token)).Throws<FederationException>();
        await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        var first = await ExchangeAsync(initial);
        await Assert.That(first.GetProperty("order")[0].GetString()).IsEqualTo("a");
        var originalLast = await FollowAsync(first, "last");
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/gs/g/rs/b"))
        {
            Metadata = RegistryJson.Parse("""{"name":"updated"}""")
        }, new(caller), token);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/c"))
        {
            Metadata = RegistryJson.Parse("""{"name":"new"}""")
        }, new(caller), token);
        var second = await FollowAsync(first, "next");
        await Assert.That(second.GetProperty("order")[0].GetString()).IsEqualTo("b");
        await Assert.That(second.GetProperty("value").GetRawText()).IsEqualTo(originalLast.GetProperty("value").GetRawText());
        var links = second.GetProperty("page").GetProperty("links").EnumerateArray().ToArray();
        await Assert.That(links.Any(link => link.GetProperty("rel").GetString() == "next")).IsFalse();
        await Assert.That(links.Single(link => link.GetProperty("rel").GetString() == "self")
            .GetProperty("offset").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(links.All(link => link.GetProperty("count").GetUInt64() == 2)).IsTrue();
        var last = await FollowAsync(first, "last");
        await Assert.That(last.GetProperty("value").GetRawText()).IsEqualTo(second.GetProperty("value").GetRawText());
        var previous = await FollowAsync(last, "prev");
        await Assert.That(previous.GetProperty("value").GetRawText()).IsEqualTo(first.GetProperty("value").GetRawText());
        var replay = await FollowAsync(last, "first");
        await Assert.That(replay.GetProperty("value").GetRawText()).IsEqualTo(first.GetProperty("value").GetRawText());
        var fresh = await ExchangeAsync(initial);
        await Assert.That(fresh.GetProperty("page").GetProperty("links").EnumerateArray()
            .All(link => link.GetProperty("count").GetUInt64() == 3)).IsTrue();
        var singleRequest = RegistryJson.Parse("""{"operation":"read","target":"/gs/g/rs","flags":{"doc":true},"page":{"limit":3}}""");
        var single = await ExchangeAsync(singleRequest);
        var self = single.GetProperty("page").GetProperty("links").EnumerateArray().Single();
        await Assert.That(self.GetProperty("rel").GetString()).IsEqualTo("self");
        await Assert.That(self.GetProperty("count").GetUInt64()).IsEqualTo(3UL);
        var singleReplay = await ExchangeAsync(RegistryJson.Parse(ContinuationJson("/gs/g/rs",
            self.GetProperty("cursor").GetString()!)), singleRequest);
        await Assert.That(singleReplay.GetProperty("value").GetRawText()).IsEqualTo(single.GetProperty("value").GetRawText());
        var revokedRequest = RegistryJson.Parse(ContinuationJson("/gs/g/rs", ReadCursor(fresh, "next")));
        policy.DenyRead("/gs/g/rs/b");
        var revoked = await ExchangeOutcomeAsync(revokedRequest, initial);
        await Assert.That(revoked.Status).IsEqualTo("200");
        await Assert.That(revoked.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(revoked.Error.GetProperty("code").GetString()).IsEqualTo("forbidden");
        policy.DenyRead(null);
        var invalidated = await ExchangeOutcomeAsync(revokedRequest, initial);
        await Assert.That(invalidated.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(invalidated.Error.GetProperty("code").GetString()).IsEqualTo("bad_request");
        var retainedCursor = ReadCursor(first, "next");
        var pageBudget = new FederationReadBudget(new(maxRequests: 2));
        await using var pages = sender.ReadNativePagesAsync(initial, root, pageBudget, captureModel, token).GetAsyncEnumerator();
        await Assert.That(await ExchangeNativeAsync(pages.MoveNextAsync)).IsTrue();
        await Assert.That(pages.Current.Result.GetProperty("order")[0].GetString()).IsEqualTo("a");
        clock.Elapsed = TimeSpan.FromMinutes(1);
        await Assert.That(await ExchangeNativeAsync(pages.MoveNextAsync)).IsTrue();
        await Assert.That(pages.Current.Error.GetProperty("code").GetString()).IsEqualTo("bad_request");
        await Assert.That(pages.Current.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(await pages.MoveNextAsync()).IsFalse();
        await Assert.That(pageBudget.Requests).IsEqualTo(2L);
        var expired = await ExchangeOutcomeAsync(RegistryJson.Parse(ContinuationJson("/gs/g/rs", retainedCursor)), initial);
        await Assert.That(expired.Status).IsEqualTo("200");
        await Assert.That(expired.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(expired.Error.GetProperty("code").GetString()).IsEqualTo("bad_request");
        await using var complete = sender.ReadNativePagesAsync(initial, root, verifiedModel: captureModel,
            cancellationToken: token).GetAsyncEnumerator();
        foreach (var id in new[] { "a", "b", "c" })
        {
            await Assert.That(await ExchangeNativeAsync(complete.MoveNextAsync)).IsTrue();
            await Assert.That(complete.Current.Result.GetProperty("order")[0].GetString()).IsEqualTo(id);
        }
        await Assert.That(await complete.MoveNextAsync()).IsFalse();

        var rootRead = await ReadRootAsync("""{"operation":"read","target":"/"}""");
        await Assert.That(rootRead.GetProperty("registryid").GetString()).IsEqualTo("mqtt-test");
        var modelRead = await ReadRootAsync("""{"operation":"read","target":"/","surface":"model"}""");
        await Assert.That(modelRead.GetProperty("groups").GetProperty("gs").GetProperty("resources")
            .GetProperty("rs").GetProperty("singular").GetString()).IsEqualTo("r");
        var enabled = await ReadRootAsync("""{"operation":"read","target":"/","surface":"capabilities"}""");
        await Assert.That(enabled.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(enabled.GetProperty("flags").EnumerateArray().Any(flag => flag.GetString() == "limit")).IsTrue();

        var description = CatalogDescription.Parse(Encoding.UTF8.GetBytes($$$"""
            {"federationprofiles":[
              {"binding":"mqtt","endpoint":"{{{address}}}","parameters":{"topicbase":"{{{requests}}}"}},
              {"binding":"mqtt","endpoint":"mqtts://other.example","parameters":{"topicbase":"other"},"priority":1}]}
            """));
        var attempts = new List<string>();
        MqttRegistryReader Select(AdvertisementAccess permission)
        {
            var ad = description.Select(new(["mqtt"], accessPolicy: _ => permission));
            return new(new Uri(ad.Endpoint), ad.Parameters.GetProperty("topicbase").GetString()!, replies,
                maxPacketBytes: packetBudget, credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))))
            {
                AuthorizeRead = (broker, requestTopic, responseTopic) =>
                {
                    attempts.Add(requestTopic);
                    return broker == endpoint && responseTopic == replies &&
                        requestTopic.StartsWith(requests + "/read/", StringComparison.Ordinal);
                }
            };
        }
        await Check.Error(() => Select(AdvertisementAccess.Deny), FederationErrorCode.PolicyDenied);
        await Assert.That(attempts).IsEmpty();
        var selected = Select(AdvertisementAccess.Allow);
        policy.DenyRead("/gs/g/rs/a");
        var refused = await ExchangeNativeAsync(() => selected.ReadNativeAsync(
            RegistryJson.Parse("""{"operation":"read","target":"/gs/g/rs/a"}"""), captureModel, root, token));
        await Assert.That(refused.Error.GetProperty("code").GetString()).IsEqualTo("forbidden");
        policy.DenyRead(null);
        var miss = await ExchangeNativeAsync(() => selected.ReadNativeAsync(
            RegistryJson.Parse("""{"operation":"read","target":"/gs/g/rs/A"}"""), captureModel, root, token));
        await Assert.That(miss.Error.GetProperty("code").GetString()).IsEqualTo("not_found");
        await Assert.That(attempts.SequenceEqual([requests + "/read/gs/g/rs/a", requests + "/read/gs/g/rs/A"])).IsTrue();

        var options = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"options","target":"/gs/not-created","flags":{"specversion":"1.0.42-RC4"}}
            """), trustRoot: root, cancellationToken: token));
        await Assert.That(options.Status).IsEqualTo("200");
        await Assert.That(options.Result.GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static operation => operation.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read"])).IsTrue();
        var unsupported = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"read","target":"/","surface":"capabilities","flags":{"specversion":"2.0"}}
            """), trustRoot: root, cancellationToken: token));
        await Assert.That(unsupported.Status).IsEqualTo("200");
        await Assert.That(unsupported.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(unsupported.Error.GetProperty("code").GetString()).IsEqualTo("unsupported_specversion");
        var processed = await ExchangeNativeAsync(() => sender.UpsertResourceMetadataWithFlagsAsync(RegistryJson.Parse("""
            {"operation":"upsert","target":"/gs/g/rs/d","flags":{"doc":true,"setdefaultversionid":"request"},"body":{"versionid":"named","name":"broker created"}}
            """), trustRoot: root, cancellationToken: token));
        await Assert.That(processed.Status).IsEqualTo("200");
        await Assert.That(processed.Result.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
        var created = MqttNavigationAddress.Parse(processed.Result.GetProperty("contentlocation").GetString()!);
        await Assert.That(created.Read.AuthoredTarget).IsEqualTo("/gs/g/rs/d/versions/named");
        var followed = await ExchangeNativeAsync(() => MqttRegistryReader.ReadNavigationAsync(
            processed.Result.GetProperty("contentlocation").GetString()!, [sender], captureModel, root, token));
        await Assert.That(followed.Result.GetProperty("value").GetProperty("name").GetString()).IsEqualTo("broker created");
        var metadataOptions = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"options","target":"/gs/g/rs/d"}
            """), captureModel, root, token));
        await Assert.That(metadataOptions.Result.GetProperty("value").GetProperty("operations").EnumerateArray()
            .Any(operation => operation.GetString() == "upsert")).IsTrue();
        var wrongView = await Assert.That(async () => await sender.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"options","target":"/gs/g/rs/d","view":"document"}
            """), captureModel, root, token)).Throws<RegistryException>();
        await Assert.That(wrongView!.Diagnostic.Code).IsEqualTo("bad_request");
        var staleDelete = await ExchangeNativeAsync(() => sender.DeleteResourceWithFlagsAsync(RegistryJson.Parse("""
            {"operation":"delete","target":"/gs/g/rs/d","flags":{"epoch":999,"specversion":"1.0-rc4"}}
            """), trustRoot: root, cancellationToken: token));
        await Assert.That(staleDelete.Status).IsEqualTo("200");
        await Assert.That(staleDelete.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(staleDelete.Error.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        var retained = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"read","target":"/gs/g/rs/d/meta"}
            """), trustRoot: root, cancellationToken: token));
        await Assert.That(retained.Result.GetProperty("value").GetProperty("defaultversionid").GetString()).IsEqualTo("named");
        await Assert.That(retained.Result.GetProperty("value").GetProperty("defaultversionsticky").GetBoolean()).IsTrue();

        var shortModel = await ReadShortAsync("""{"operation":"model","target":"/"}""");
        await Assert.That(shortModel.GetProperty("groups").GetProperty("gs").GetProperty("singular").GetString())
            .IsEqualTo("g");
        var shortCapabilities = await ReadShortAsync("""{"operation":"capabilities","target":"/"}""");
        await Assert.That(shortCapabilities.GetRawText()).IsEqualTo(enabled.GetRawText());
        var shortRoot = await ReadShortAsync("""{"operation":"entity","target":"/"}""");
        await Assert.That(shortRoot.GetProperty("registryid").GetString()).IsEqualTo("mqtt-test");
        var shortCollection = await ReadShortAsync("""{"operation":"collection","target":"/gs/g/rs"}""");
        await Assert.That(shortCollection.EnumerateObject().Select(static member => member.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(["a", "b", "c", "d"])).IsTrue();
        byte[] liveBytes = [0, 0x7f, 0x0d, 0x0a];
        using (var input = new MemoryStream(liveBytes, writable: false))
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(exactDocument))
            {
                Document = input,
                ContentType = "application/octet-stream",
            }, context, token);
        }
        var nativeDocument = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse(
            $$"""{"operation":"read","target":"{{exactDocument}}","view":"document"}"""),
            verifiedModel: captureModel, trustRoot: root, cancellationToken: token));
        await Assert.That(nativeDocument.Status).IsEqualTo("200");
        await Assert.That(nativeDocument.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(nativeDocument.Document!.CopyBytes().SequenceEqual(liveBytes)).IsTrue();
        var documentRequest = RegistryJson.Parse(
            $$"""{"operation":"read","target":"{{exactDocument}}","view":"document"}""");
        var noEvidence = receiver.ProcessNextAsync(5, token).AsTask();
        await Check.Error(async () => await sender.ReadNativeAsync(documentRequest, trustRoot: root,
            cancellationToken: token), FederationErrorCode.UnsupportedOperation);
        await Assert.That((await noEvidence).Replied).IsTrue();
        var evidenceCalls = 0;
        FederationErrorCode? verificationFailure = null;
        var verifiedReader = new MqttRegistryReader(endpoint, requests, replies, maxPacketBytes: packetBudget,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))))
        {
            VerifyNativeDocumentModel = (target, result, verificationToken) =>
            {
                verificationToken.ThrowIfCancellationRequested();
                evidenceCalls++;
                if (target.ToXid() != exactDocument || !result.GetProperty("value").TryGetProperty("metadata", out _))
                {
                    throw new InvalidOperationException("Model verification received a different reply.");
                }
                if (verificationFailure is { } failure) { throw new FederationException(failure, "Model evidence failed."); }
                return ValueTask.FromResult<RegistryModel?>(captureModel);
            }
        };
        var verified = await ExchangeNativeAsync(() => verifiedReader.ReadNativeAsync(documentRequest,
            trustRoot: root, cancellationToken: token));
        await Assert.That(verified.Document!.CopyBytes().SequenceEqual(liveBytes)).IsTrue();
        foreach (var failure in new[] { FederationErrorCode.InconsistentSnapshot, FederationErrorCode.Unavailable })
        {
            verificationFailure = failure;
            var serving = receiver.ProcessNextAsync(5, token).AsTask();
            await Check.Error(async () => await verifiedReader.ReadNativeAsync(documentRequest,
                trustRoot: root, cancellationToken: token), failure);
            await Assert.That((await serving).Replied).IsTrue();
        }
        var nativeMiss = await ExchangeNativeAsync(() => verifiedReader.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"read","target":"/ds/source/items/missing/versions/1","view":"document"}
            """), trustRoot: root, cancellationToken: token));
        await Assert.That(nativeMiss.Error.GetProperty("code").GetString()).IsEqualTo("not_found");
        await Assert.That(evidenceCalls).IsEqualTo(3);
        var shortDocument = await ExchangeNativeAsync(() => sender.ReadDocumentAsync(RegistryPath.Parse(exactDocument),
            (_, _, _) => ValueTask.FromResult<RegistryModel?>(captureModel), trustRoot: root, cancellationToken: token));
        await Assert.That(shortDocument.Status).IsEqualTo("200");
        await Assert.That(shortDocument.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(shortDocument.Document!.CopyBytes().SequenceEqual(liveBytes)).IsTrue();

        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/gs"))
        {
            Metadata = RegistryJson.Parse("""{"g":{"labels":{"stage":"test"}},"z":{"labels":{"stage":"other"}}}""")
        }, context, token);
        async Task<(MqttRegistryReadOutcome Page, string? MemberId)> SelectPagesAsync(bool expire)
        {
            var firstPage = receiver.ProcessNextAsync(5, token).AsTask();
            var selecting = sender.SelectNativeMemberPagedAsync(RegistryPath.Parse("/gs"), new("stage", "TEST"),
                1, root, cancellationToken: token).AsTask();
            await Assert.That((await firstPage).Replied).IsTrue();
            if (expire) { clock.Elapsed += TimeSpan.FromMinutes(1); }
            await Assert.That((await receiver.ProcessNextAsync(5, token)).Replied).IsTrue();
            return await selecting;
        }
        var unique = await SelectPagesAsync(false);
        await Assert.That(unique.MemberId).IsEqualTo("g");
        await Assert.That(unique.Page.Result.GetProperty("order")[0].GetString()).IsEqualTo("g");
        var interrupted = await SelectPagesAsync(true);
        await Assert.That(interrupted.MemberId).IsNull();
        await Assert.That(interrupted.Page.Error.GetProperty("code").GetString()).IsEqualTo("bad_request");
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/gs/z"))
        {
            Metadata = RegistryJson.Parse("""{"labels":{"stage":"Test"}}""")
        }, context, token);
        await Check.Error(async () => await SelectPagesAsync(false), FederationErrorCode.Ambiguous);

        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/alias"))
        {
            Metadata = RegistryJson.Parse("""{"meta":{"xref":"/gs/g/rs/d"}}""")
        }, context, token);
        var aliasVersions = await ExchangeOutcomeAsync(RegistryJson.Parse("""
            {"operation":"read","target":"/gs/g/rs/alias/versions","flags":{"doc":true}}
            """), null);
        var aliasVersion = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse("""
            {"operation":"read","target":"/gs/g/rs/alias/versions/named","flags":{"doc":true}}
            """), captureModel, root, token));
        foreach (var rejected in new[] { aliasVersions, aliasVersion })
        {
            await Assert.That(rejected.Status).IsEqualTo("200");
            await Assert.That(rejected.Error.GetProperty("code").GetString()).IsEqualTo("cannot_doc_xref");
            await Assert.That(rejected.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        }

        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/gs/g/rs"))
        {
            Metadata = RegistryJson.Parse("""
                {"a":{"labels":{"stage.name":"Stra\u00dfe","site":"\u00e9"}},
                 "b":{"labels":{"stage:name":"STRASSE","site":"e\u0301"}}}
                """)
        }, context, token);
        var collection = RegistryPath.Parse("/gs/g/rs");
        policy.DenyRead(collection.EscapedPath);
        var deniedSelection = await ExchangeNativeAsync(() => sender.SelectNativeMemberAsync(
            collection, new("stage.name", "STRASSE"), root, token));
        await Assert.That(deniedSelection.MemberId).IsNull();
        await Assert.That(deniedSelection.Collection.Error.GetProperty("code").GetString()).IsEqualTo("forbidden");
        policy.DenyRead(null);
        var strictReader = new MqttRegistryReader(endpoint, requests, replies, maxPacketBytes: packetBudget,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))))
        {
            ProducerResolved = true
        };
        var servingPage = receiver.ProcessNextAsync(5, token).AsTask();
        await Check.Error(async () => await strictReader.ReadNativeCollectionAsync(initial,
            trustRoot: root, cancellationToken: token), FederationErrorCode.InvalidPackage);
        await Assert.That((await servingPage).Replied).IsTrue();
        var selectedMember = await ExchangeNativeAsync(() => sender.SelectNativeMemberAsync(
            collection, new("stage.name", "STRASSE"), root, token));
        await Assert.That(selectedMember.MemberId).IsEqualTo("a");
        await Assert.That(selectedMember.Collection.Result.GetProperty("value").TryGetProperty("b", out _)).IsTrue();
        var decomposed = await ExchangeNativeAsync(() => sender.SelectNativeMemberAsync(
            collection, new("site", "e\u0301"), root, token));
        await Assert.That(decomposed.MemberId).IsEqualTo("b");
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/gs/g/rs/b"))
        {
            Metadata = RegistryJson.Parse("""{"labels":{"stage.name":"STRASSE"}}""")
        }, context, token);
        foreach (var (label, code) in new[] { ("stage.name", FederationErrorCode.Ambiguous), ("stage", FederationErrorCode.NotFound) })
        {
            var serving = receiver.ProcessNextAsync(5, token).AsTask();
            var failed = await Assert.That(async () => await sender.SelectNativeMemberAsync(
                collection, new(label, "strasse"), root, token)).Throws<FederationException>();
            await Assert.That((await serving).Replied).IsTrue();
            await Assert.That(failed!.Code).IsEqualTo(code);
        }

        async Task<JsonElement> ReadShortAsync(string request)
        {
            var outcome = await ExchangeNativeAsync(() => sender.ReadAsync(RegistryJson.Parse(request),
                trustRoot: root, cancellationToken: token));
            await Assert.That(outcome.Status).IsEqualTo("200");
            if (outcome.Error.ValueKind != JsonValueKind.Undefined)
            {
                throw new InvalidOperationException($"Short request {request} failed: {outcome.Error.GetRawText()}");
            }
            return outcome.Result.GetProperty("value");
        }

        async Task<JsonElement> ReadRootAsync(string request)
        {
            var outcome = await ExchangeNativeAsync(() => sender.ReadNativeAsync(RegistryJson.Parse(request),
                trustRoot: root, cancellationToken: token));
            await Assert.That(outcome.Status).IsEqualTo("200");
            if (outcome.Error.ValueKind != JsonValueKind.Undefined)
            {
                throw new InvalidOperationException($"Native request {request} failed: {outcome.Error.GetRawText()}");
            }
            return outcome.Result.GetProperty("value");
        }

        Task<JsonElement> FollowAsync(JsonElement page, string relation) =>
            ExchangeAsync(RegistryJson.Parse(ContinuationJson("/gs/g/rs", ReadCursor(page, relation))), initial);

        async Task<JsonElement> ExchangeAsync(RegistryJson request, RegistryJson? original = null)
        {
            var outcome = await ExchangeOutcomeAsync(request, original);
            await Assert.That(outcome.Status).IsEqualTo("200");
            await Assert.That(outcome.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            return outcome.Result;
        }

        Task<MqttRegistryReadOutcome> ExchangeOutcomeAsync(RegistryJson request, RegistryJson? original) =>
            ExchangeNativeAsync(() => sender.ReadNativeCollectionAsync(request, original, trustRoot: root, cancellationToken: token));

        async Task<T> ExchangeNativeAsync<T>(Func<ValueTask<T>> request)
        {
            var serving = receiver.ProcessNextAsync(5, token).AsTask();
            var outcome = request().AsTask();
            await Task.WhenAll(serving, outcome);
            await Assert.That((await serving).Replied).IsTrue();
            return await outcome;
        }

        static string ReadCursor(JsonElement page, string relation) =>
            page.GetProperty("page").GetProperty("links").EnumerateArray()
                .Single(link => link.GetProperty("rel").GetString() == relation).GetProperty("cursor").GetString()!;

    }

    private static async Task CompareReadRoutesAsync(RegistryEngine engine, ClaimsPrincipal caller,
        CapturedRegistryReadSource capture, string exactDocument, byte[] bytes, CancellationToken token)
    {
        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true, EnableDocumentReads = true, EnableResourceReads = true, EnableGroupReads = true
        };
        const string version = "/gs/g/rs/a/versions/1";
        var core = (await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(version)), new(caller), token))
            .Metadata!.RootElement;
        foreach (var configuration in new MqttVersionDeletion?[] { null, route })
        {
            var metadata = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("read" + version,
                """{"flags":{"doc":true}}""", capture, configuration);
            var value = metadata.GetProperty("result").GetProperty("value");
            foreach (var field in new[] { "name", "versionid", "xid", "epoch", "isdefault" })
            {
                await Assert.That(value.GetProperty(field).GetRawText()).IsEqualTo(core.GetProperty(field).GetRawText());
            }
            await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("#");
            var document = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("document/read" + exactDocument,
                """{"flags":{"doc":true}}""", capture, configuration);
            var wrapper = document.GetProperty("result").GetProperty("value");
            await Assert.That(wrapper.GetProperty("metadata").GetProperty("xid").GetString()).IsEqualTo(exactDocument);
            await Assert.That(wrapper.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo(Convert.ToBase64String(bytes));
            var missing = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("read/gs/g/rs/a/versions/missing",
                "{}", capture, configuration);
            await Assert.That(missing.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("not_found");
        }
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task CaseDistinctBrokerViewsServeOnlyTheirOwnTopicsAndExactIds()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MQTT_BROKER to run the dedicated broker fixture.");
        }
        var endpoint = new Uri(address);
        const string prefix = "qualification/deployment/request/";
        const string replies = "qualification/deployment/reply";
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        using var root = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            await File.ReadAllTextAsync(Setting("XREGISTRY_TEST_MQTT_CA"), token));
        var caller = Principal("tenant-reader");
        async Task<MqttRegistryReadHost> Open(string view, string id)
        {
            var engine = await SeedAsync(caller, populate: false);
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/" + id))
            {
                Metadata = RegistryJson.Parse($$"""{"name":"{{view}}"}""")
            }, new(caller), token);
            return await MqttRegistryReadHost.OpenAsync(endpoint, "reader" + view, prefix + view,
                new NoReadSource(), (topic, _) => ValueTask.FromResult(topic == replies), static _ => "local",
                trustRoot: root, versionDeletion: new(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
                {
                    EnableMetadataReads = true, EnableDocumentReads = true, EnableResourceReads = true,
                    EnableGroupReads = true, EnableRegistryReads = true, EnableRegistryServiceReads = true
                },
                credentials: new("xregreceiver", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"))),
                cancellationToken: token);
        }
        await using var upper = await Open("Plant", "A");
        await using var lower = await Open("plant", "a");
        foreach (var (host, view, id, found) in new[]
        {
            (upper, "Plant", "A", true), (lower, "plant", "A", false),
            (upper, "Plant", "a", false), (lower, "plant", "a", true)
        })
        {
            var path = "/gs/g/rs/" + id;
            var reader = new MqttRegistryReader(endpoint, prefix + view, replies,
                credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))));
            var serving = host.ProcessNextAsync(5, token).AsTask();
            var reply = await reader.ReadNativeAsync(RegistryJson.Parse($$"""{"operation":"read","target":"{{path}}"}"""),
                trustRoot: root, cancellationToken: token);
            await Assert.That((await serving).Replied).IsTrue();
            await Assert.That(reply.Status).IsEqualTo("200");
            if (!found)
            {
                await Assert.That(reply.Error.GetProperty("code").GetString()).IsEqualTo("not_found");
                continue;
            }
            var value = reply.Result.GetProperty("value");
            await Assert.That(value.GetProperty("name").GetString()).IsEqualTo(view);
            await Assert.That(value.GetProperty("xid").GetString()).IsEqualTo(path);
            var navigation = MqttNavigationAddress.Parse(value.GetProperty("self").GetString()!);
            await Assert.That(navigation.RequestTopic).IsEqualTo(prefix + view);
            await Assert.That(navigation.Read.AuthoredTarget).IsEqualTo(path);
        }
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task BrokerResourceDeleteDistinguishesEmptyAndOmittedMapsAndChecksMetaEpochAtomically()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MQTT_BROKER to run the dedicated broker fixture.");
        }
        var endpoint = new Uri(address);
        const string requests = "qualification/deployment/request";
        const string replies = "qualification/deployment/reply";
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        using var root = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            await File.ReadAllTextAsync(Setting("XREGISTRY_TEST_MQTT_CA"), token));
        var caller = Principal("collection-writer");
        var store = new InMemoryRegistryPersistence();
        var engine = await SeedAsync(caller, populate: true, persistence: store);
        var context = new RegistryOperationContext(caller);
        await using var receiver = await MqttRegistryReadHost.OpenAsync(endpoint, "collectionReceiver", requests,
            new NoReadSource(localCapabilities: true), (topic, _) => ValueTask.FromResult(topic == replies), static _ => "local",
            trustRoot: root, versionDeletion: new(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
            {
                EnableMetadataReads = true, EnableDocumentReads = true, EnableResourceReads = true,
                EnableGroupReads = true, EnableCollectionMutations = true
            },
            credentials: new("xregreceiver", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"))),
            cancellationToken: token);
        var sender = new MqttRegistryReader(endpoint, requests, replies,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))));

        async Task<MqttContainerMutationOutcome> Delete(string? body)
        {
            var request = new JsonObject { ["operation"] = "delete", ["target"] = "/gs/g/rs" };
            if (body is not null) { request["body"] = JsonNode.Parse(body); }
            var serving = receiver.ProcessNextAsync(5, token).AsTask();
            var outcome = await sender.MutateContainerAsync(RegistryJson.Parse(request.ToJsonString()), root, token);
            await Assert.That((await serving).Replied).IsTrue();
            await Assert.That(outcome.Status).IsEqualTo("200");
            return outcome;
        }

        async Task Deleted(string? body)
        {
            var outcome = await Delete(body);
            await Assert.That(outcome.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(outcome.Result.GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(outcome.Result.TryGetProperty("memberorigins", out _)).IsFalse();
        }

        await Deleted("{}");
        using var before = await store.ReadSnapshotAsync(token);
        await Assert.That(before.Find("/gs/g/rs/a")).IsNotNull();
        await Assert.That(before.Find("/gs/g/rs/b")).IsNotNull();
        var events = (await engine.ReadEventBatchesAsync(context, cancellationToken: token)).Count;
        var stale = await Delete("""{"a":{"meta":{"epoch":0}},"b":{"epoch":0,"meta":{"epoch":999}}}""");
        await Assert.That(stale.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        await Assert.That(stale.Error.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        using var unchanged = await store.ReadSnapshotAsync(token);
        await Assert.That(unchanged.Generation).IsEqualTo(before.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(context, cancellationToken: token)).Count).IsEqualTo(events);
        await Deleted("""{"b":{"epoch":999,"meta":{"epoch":0}}}""");
        using var selected = await store.ReadSnapshotAsync(token);
        await Assert.That(selected.Find("/gs/g/rs/a")).IsNotNull();
        await Assert.That(selected.Find("/gs/g/rs/b")).IsNull();
        await Deleted(null);
        using var empty = await store.ReadSnapshotAsync(token);
        await Assert.That(empty.Find("/gs/g/rs/a")).IsNull();
        await Assert.That(empty.Find("/gs/g")).IsNotNull();
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task PublicationSnapshotReplaysExactObjectsThroughAnAuthenticatedBroker()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MQTT_BROKER to run the dedicated broker fixture.");
        }
        var endpoint = new Uri(address);
        const string requests = "qualification/deployment/request";
        const string replies = "qualification/deployment/reply";
        const string channel = "/publications/team/channels/stable";
        const string registryVersion = "/publications/team/objects/registry/versions/content";
        const string documentVersion = "/publications/team/objects/document/versions/content";
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        using var root = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(
            await File.ReadAllTextAsync(Setting("XREGISTRY_TEST_MQTT_CA"), token));
        var caller = Principal("authenticated-publication");
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"publications":{"singular":"publication","resources":{
             "channels":{"singular":"channel","hasdocument":false,"metaattributes":{"scope":"uri","head":"any"}},
             "snapshots":{"singular":"snapshot"},"objects":{"singular":"object"}}}}}
            """));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-publication",
            PublicRoot = new Uri("https://registry.example.test"),
            Model = model
        }, new InMemoryRegistryPersistence(), new AllowPolicy());
        var access = new PublicationRegistryAccess("mqtt", address,
            new Dictionary<string, string> { ["topicbase"] = requests });
        var registry = """{"registryid":"captured"}"""u8.ToArray();
        byte[] document = [0, 0xff, 0x0d, 0x0a];
        var manifest = PublicationManifest.Create("urn:example:release", "assembled", "linked", Describe(registryVersion, registry),
            [new(documentVersion, "urn:example:source", documentVersion, "https://source.example/document",
                Describe(documentVersion, document))]);
        var manifestVersion = $"/publications/team/snapshots/{manifest.SnapshotId}/versions/manifest";
        var context = new RegistryOperationContext(caller);
        await Put(registryVersion, registry);
        await Put(documentVersion, document);
        var manifestBytes = manifest.GetExactBytes();
        await Put(manifestVersion, manifestBytes);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(channel)) { Metadata = RegistryJson.Parse("{}") },
            context, token);
        await SetHead(manifestVersion, manifestBytes);

        await using var receiver = await MqttRegistryReadHost.OpenAsync(endpoint, "publicationReceiver", requests,
            new NoReadSource(localCapabilities: true), (topic, _) => ValueTask.FromResult(topic == replies),
            static _ => throw new InvalidOperationException("Engine-backed reads do not use this source."),
            trustRoot: root, maxPacketBytes: 8192,
            versionDeletion: new(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
            {
                EnableMetadataReads = true,
                EnableDocumentReads = true,
                EnableResourceReads = true
            },
            credentials: new("xregreceiver", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD"))),
            cancellationToken: token);
        var sender = new MqttRegistryReader(endpoint, requests, replies, maxPacketBytes: 8192,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("XREGISTRY_TEST_MQTT_SENDER_PASSWORD"))));
        var client = new PublicationReadClient((selected, _) => ValueTask.FromResult<IPublicationReadBinding>(
            new MqttPublicationReadBinding(selected, sender, model, root)));
        var serving = ServeAsync(3);
        var opened = await client.OpenChannelAsync(access, channel, token);
        await serving;
        await Assert.That(opened.OpenRecord.Snapshot.Reference.Version).IsEqualTo(manifestVersion);

        var successor = PublicationManifest.Create(manifest.Scope, manifest.Capture, manifest.Completeness, manifest.Registry,
            [], parent: opened.OpenRecord.Snapshot);
        var successorVersion = $"/publications/team/snapshots/{successor.SnapshotId}/versions/manifest";
        var successorBytes = successor.GetExactBytes();
        await Put(successorVersion, successorBytes);
        await SetHead(successorVersion, successorBytes);

        serving = ServeAsync(3);
        var current = await client.OpenChannelAsync(access, channel, token);
        await serving;
        await Assert.That(current.OpenRecord.Snapshot.Reference.Version).IsEqualTo(successorVersion);
        await Assert.That(current.OpenRecord.Channel!.Epoch > opened.OpenRecord.Channel!.Epoch).IsTrue();

        serving = ServeAsync(3);
        var reopened = await client.OpenRecordAsync(opened.OpenRecord, token);
        var replay = await reopened.ReadDocumentAsync(documentVersion, token);
        await serving;
        await Assert.That(reopened.GetExactManifestBytes().SequenceEqual(manifestBytes)).IsTrue();
        await Assert.That(reopened.GetExactRegistryBytes().SequenceEqual(registry)).IsTrue();
        await Assert.That(replay.SequenceEqual(document)).IsTrue();

        await Put(documentVersion, [1, 0xff, 0x0d, 0x0a]);
        serving = ServeAsync(1);
        var corrupt = await Assert.That(async () => await reopened.ReadDocumentAsync(documentVersion, token))
            .Throws<PublicationException>();
        await serving;
        await Assert.That(corrupt!.Code).IsEqualTo("digest_mismatch");

        ValueTask<RegistryResult> SetHead(string version, byte[] bytes) => engine.ExecuteAsync(
            new(RegistryAction.Patch, RegistryPath.Parse(channel + "/meta"))
            {
                Metadata = RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("scope", manifest.Scope);
                    var head = Describe(version, bytes);
                    writer.WriteStartObject("head");
                    writer.WriteStartObject("reference");
                    writer.WriteStartObject("registry");
                    writer.WriteString("binding", "mqtt");
                    writer.WriteString("endpoint", address);
                    writer.WriteStartObject("parameters");
                    writer.WriteString("topicbase", requests);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                    writer.WriteString("version", version);
                    writer.WriteEndObject();
                    writer.WriteString("digest", head.Digest);
                    writer.WriteNumber("size", bytes.Length);
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                })
            }, context, token);

        PublicationByteDescriptor Describe(string version, byte[] bytes) =>
            new(new(access, version), "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes.Length);

        async Task Put(string version, byte[] bytes)
        {
            using var stream = new MemoryStream(bytes, writable: false);
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version))
            {
                Document = stream,
                ContentType = "application/octet-stream"
            }, context, token);
        }

        async Task ServeAsync(int requestsToServe)
        {
            for (var index = 0; index < requestsToServe; index++)
            {
                var delivered = await receiver.ProcessNextAsync(5, token);
                await Assert.That(delivered.Replied).IsTrue();
            }
        }
    }

    private static string Setting(string name) => Environment.GetEnvironmentVariable(name) ??
        throw new InvalidOperationException($"Missing broker fixture setting {name}.");

    private static readonly MqttPublishProperties s_request = new("tenant/registry", 1, false, "client/reply",
        Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
        [new("__protVer", "1.0")]);
    private const string Target = "/gs/%67/rs";

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PagerCannotAdvertiseCapabilitiesFromAnUnrelatedSource(bool separateEngine)
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: false);
        MqttVersionDeletion? routes = separateEngine
            ? new(await SeedAsync(caller, populate: false), (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
            {
                EnableMetadataReads = true, EnableDocumentReads = true, EnableResourceReads = true,
                EnableGroupReads = true, EnableRegistryReads = true, EnableRegistryServiceReads = true
            }
            : null;
        var error = await Assert.That(async () => await MqttRegistryReadHost.OpenAsync(
            new Uri("mqtts://invalid.example"), "pager", "tenant/registry", new NoReadSource(),
            (_, _) => ValueTask.FromResult(true), _ => "local", versionDeletion: routes,
            pagination: new(engine, (_, _) => ValueTask.FromResult<MqttPaginationCaller?>(new(caller, "scope")))))
            .Throws<ArgumentException>();
        await Assert.That(error!.ParamName).IsEqualTo("pagination");
    }

    [Test]
    [Arguments("enabled")]
    [Arguments("disabled")]
    [Arguments("route-denied")]
    [Arguments("no-caller")]
    public async Task HostedPaginationRequiresOptInAndReplyTopicAuthorization(string scenario)
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: true);
        var resolverCalls = 0;
        var route = new MqttPaginationRoute(new MqttNativePagination(engine), (topic, _) =>
        {
            if (topic != "client/reply") { throw new InvalidOperationException("The selected reply route changed."); }
            resolverCalls++;
            return ValueTask.FromResult(scenario == "no-caller" ? null : new MqttPaginationCaller(caller, "authorized"));
        });
        var initial = """
            {"operation":"read","target":"/gs/%67/rs","flags":{"doc":true},"page":{"limit":1}}
            """;
        async ValueTask<MqttShortReadExchange> Dispatch(string payload)
        {
            var answer = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(s_request, Encoding.UTF8.GetBytes(payload)),
                "tenant/registry", 23, 5, 8192, new(), new(),
                (_, _) => ValueTask.FromResult(scenario != "route-denied"),
                scenario == "disabled" ? new MqttNativeMutationReplyTests.ModelOnlySource() : new NoReadSource(),
                static _ => throw new InvalidOperationException("Native pages cannot label a short-read source."),
                CancellationToken.None, pagination: scenario == "disabled" ? null : route);
            await Assert.That(MqttPubAckPacket.Decode(answer.Acknowledgment!, 17, 4, 0).Accepted).IsTrue();
            return answer;
        }
        var first = await Dispatch(initial);
        if (scenario is "route-denied" or "no-caller")
        {
            await Assert.That(first.Reply).IsNull();
        }
        else
        {
            var decoded = MqttPublishPacket.Decode(first.Reply!, 8192, 2);
            var outcome = MqttNativeCollectionReply.Parse(decoded.Payload.Span, Parse(initial), new());
            if (scenario == "disabled")
            {
                await Assert.That(outcome.Error.GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
            }
            else
            {
                await Assert.That(outcome.Result.GetProperty("order")[0].GetString()).IsEqualTo("a");
                var cursor = outcome.Result.GetProperty("page").GetProperty("links").EnumerateArray()
                    .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("cursor").GetString()!;
                var next = ContinuationJson(Target, cursor);
                var continued = await Dispatch(next);
                var continuation = MqttNativeCollectionReply.Parse(
                    MqttPublishPacket.Decode(continued.Reply!, 8192, 2).Payload.Span, Parse(next), new(), continuationLimit: 1);
                await Assert.That(continuation.Result.GetProperty("order")[0].GetString()).IsEqualTo("b");
            }
        }
        await Assert.That(resolverCalls).IsEqualTo(scenario == "enabled" ? 2 : scenario == "no-caller" ? 1 : 0);
    }

    [Test]
    [Arguments(false, 8192)]
    [Arguments(true, 8192)]
    [Arguments(true, 192)]
    public async Task HostedUnpagedQueryUsesCoreWithoutStartingPagination(bool enableCollections, int maxPacketBytes)
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: true, maxPageRecords: 1);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/c"))
        {
            Metadata = RegistryJson.Parse("""{"name":"c"}""")
        }, new(caller));
        var resolverCalls = 0;
        var route = new MqttPaginationRoute(new MqttNativePagination(engine), (_, _) =>
        {
            resolverCalls++;
            return ValueTask.FromResult<MqttPaginationCaller?>(new(caller, "authorized"));
        });
        const string payload = """
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"filter":[["name=b"],["name=a"]],"sort":"name=desc"}}
            """;
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(s_request, Encoding.UTF8.GetBytes(payload)),
            "tenant/registry", 23, 5, maxPacketBytes, new(), new(), static (_, _) => ValueTask.FromResult(true),
            enableCollections ? new NoReadSource() : new MqttNativeMutationReplyTests.ModelOnlySource(),
            static _ => throw new InvalidOperationException("The selected source is not the Core query route."),
            CancellationToken.None, enableNativeDocumentViewCollections: enableCollections, pagination: route);
        var outcome = MqttNativeCollectionReply.Parse(
            MqttPublishPacket.Decode(exchange.Reply!, maxPacketBytes, 2).Payload.Span, Parse(payload), new());
        await Assert.That(resolverCalls).IsEqualTo(enableCollections ? 1 : 0);
        if (!enableCollections)
        {
            await Assert.That(outcome.Error.GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
            return;
        }
        if (maxPacketBytes == 192)
        {
            await Assert.That(outcome.Error.GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
            return;
        }

        await Assert.That(string.Join(",", outcome.Result.GetProperty("order").EnumerateArray().Select(static id => id.GetString())))
            .IsEqualTo("b,a");
        await Assert.That(outcome.Result.TryGetProperty("page", out _)).IsFalse();
    }

    [Test]
    public async Task NativePagesUseCoreOrderAndCursorAuthorizationWithoutExposingHttpTokens()
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: true);
        var pager = new MqttNativePagination(engine);
        var first = Parse("""
            {"operation":"read","target":"/gs/%67/rs","flags":{"doc":true},"page":{"limit":1}}
            """);
        var initial = await Read(pager, first, caller, s_request);
        await Assert.That(initial.GetProperty("order")[0].GetString()).IsEqualTo("a");
        await Assert.That(initial.GetProperty("value").GetProperty("a").GetProperty("self").GetString()).IsEqualTo("#/a");
        var cursor = initial.GetProperty("page").GetProperty("links").EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("cursor").GetString()!;
        await Assert.That(cursor.Length).IsEqualTo(142);
        await Assert.That(cursor.Contains("cursor=", StringComparison.Ordinal)).IsFalse();

        var second = Continuation(Target, cursor);
        var next = await Read(pager, second, caller, s_request);
        await Assert.That(next.GetProperty("order")[0].GetString()).IsEqualTo("b");
        await Assert.That(next.GetProperty("page").GetProperty("links").EnumerateArray()
            .Any(link => link.GetProperty("rel").GetString() == "next")).IsFalse();

        var otherCaller = await Assert.That(async () =>
            await Read(pager, second, Principal("someone-else"), s_request)).Throws<RegistryException>();
        await Assert.That(otherCaller!.Diagnostic.Code).IsEqualTo("bad_request");
        foreach (var (request, delivery) in new[]
        {
            (Continuation("/gs/g/rs", cursor), s_request),
            (Continuation(Target, (cursor[0] == '0' ? "1" : "0") + cursor[1..]), s_request),
            (second, s_request with { Topic = "tenant/other" })
        })
        {
            var rejected = await Assert.That(async () => await Read(pager, request, caller, delivery)).Throws<RegistryException>();
            await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("bad_request");
        }
    }

    [Test]
    public async Task SortIsAppliedAndContinuationBindsDecodedFlagsWithoutDependingOnMemberOrder()
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: true);
        var pager = new MqttNativePagination(engine);
        var initial = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"sort":"name=desc"},"page":{"limit":1}}
            """);
        var page = await Read(pager, initial, caller, s_request);
        await Assert.That(page.GetProperty("order")[0].GetString()).IsEqualTo("b");
        var cursor = page.GetProperty("page").GetProperty("links").EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("cursor").GetString()!;
        var continued = Parse($$$"""
            {"operation":"read","target":"/gs/g/rs","view":"metadata","page":{"cursor":"{{{cursor}}}"},"flags":{"sort":"name=\u0064esc","doc":true}}
            """);
        await Assert.That((await Read(pager, continued, caller, s_request)).GetProperty("order")[0].GetString()).IsEqualTo("a");
        var changed = await Assert.That(async () =>
            await Read(pager, Continuation("/gs/g/rs", cursor), caller, s_request)).Throws<RegistryException>();
        await Assert.That(changed!.Diagnostic.Code).IsEqualTo("bad_request");

        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"flags":["limit","inline","binary"]}""")
        }, new(caller));
        var unsupported = await Assert.That(async () => await Read(pager, initial, caller, s_request)).Throws<RegistryException>();
        await Assert.That(unsupported!.Diagnostic.Code).IsEqualTo("unsupported_operation");
    }

    [Test]
    public async Task FilterGroupsPreserveLiteralCommasAndCursorConjunctOrder()
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: true);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/c"))
        {
            Metadata = RegistryJson.Parse("""{"name":"a,b"}""")
        }, new(caller));
        var pager = new MqttNativePagination(engine);
        var filtered = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"filter":[["name=b","name!=c"],["name=a,b"]]},"page":{"limit":1}}
            """);
        var first = await Read(pager, filtered, caller, s_request);
        await Assert.That(first.GetProperty("order")[0].GetString()).IsEqualTo("b");
        var cursor = first.GetProperty("page").GetProperty("links").EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("cursor").GetString()!;
        var continued = Parse($$$"""
            {"operation":"read","target":"/gs/g/rs","flags":{"filter":[["name=b","name!=c"],["name=a\u002cb"]],"doc":true},"page":{"cursor":"{{{cursor}}}"}}
            """);
        await Assert.That((await Read(pager, continued, caller, s_request)).GetProperty("order")[0].GetString()).IsEqualTo("c");
        var reordered = Parse($$$"""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"filter":[["name!=c","name=b"],["name=a,b"]]},"page":{"cursor":"{{{cursor}}}"}}
            """);
        var rejected = await Assert.That(async () => await Read(pager, reordered, caller, s_request)).Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("bad_request");

        var single = await Read(pager, Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"filter":[["name=a,b"]]},"page":{"limit":1}}
            """), caller, s_request);
        await Assert.That(single.GetProperty("order")[0].GetString()).IsEqualTo("c");
        var self = single.GetProperty("page").GetProperty("links").EnumerateArray().Single();
        await Assert.That(self.GetProperty("rel").GetString()).IsEqualTo("self");
        await Assert.That(self.GetProperty("offset").GetUInt64()).IsEqualTo(0UL);
        await Assert.That(self.GetProperty("count").GetUInt64()).IsEqualTo(1UL);

        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"flags":["limit"]}""")
        }, new(caller));
        var unsupported = await Assert.That(async () => await Read(pager, filtered, caller, s_request)).Throws<RegistryException>();
        await Assert.That(unsupported!.Diagnostic.Code).IsEqualTo("unsupported_operation");
    }

    [Test]
    [Arguments("text/plain")]
    [Arguments("application/json")]
    public async Task NativeInlinePreservesLiteralNullBytesWithoutBinaryFlag(string contentType)
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: false, hasDocument: true);
        using var bytes = new MemoryStream("null"u8.ToArray());
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/a"))
        {
            Document = bytes,
            ContentType = contentType
        }, new(caller));
        var request = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"inline":["versions.r"]},"page":{"limit":1}}
            """);
        var page = await Read(new MqttNativePagination(engine), request, caller, s_request);
        var version = page.GetProperty("value").GetProperty("a").GetProperty("versions").EnumerateObject().Single().Value;
        await Assert.That(version.GetProperty("rbase64").GetString()).IsEqualTo("bnVsbA==");
        await Assert.That(version.TryGetProperty("r", out _)).IsFalse();
    }

    [Test]
    public async Task NativeInlineValidatesEachEntryAndBinaryControlsOnlyInlinedDocuments()
    {
        var caller = Principal("authorized");
        var engine = await SeedAsync(caller, populate: false, hasDocument: true);
        foreach (var id in new[] { "a", "b" })
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse($"/gs/g/rs/{id}$details"))
            {
                Metadata = RegistryJson.Parse("""{"contenttype":"text/plain; charset=utf-8","r":"abc"}""")
            }, new(caller));
        }
        var pager = new MqttNativePagination(engine);
        var invalid = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"inline":["meta,versions.r"]},"page":{"limit":1}}
            """);
        var rejection = await Assert.That(async () => await Read(pager, invalid, caller, s_request)).Throws<RegistryException>();
        await Assert.That(rejection!.Diagnostic.Code).IsEqualTo("bad_inline");

        var inlined = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"inline":["meta","versions.r"],"binary":true,"specversion":"1.0-rc4"},"page":{"limit":1}}
            """);
        var page = await Read(pager, inlined, caller, s_request);
        var resource = page.GetProperty("value").GetProperty("a");
        await Assert.That(resource.GetProperty("meta").GetProperty("self").GetString()).IsEqualTo("#/a/meta");
        var version = resource.GetProperty("versions").EnumerateObject().Single().Value;
        await Assert.That(version.GetProperty("rbase64").GetString()).IsEqualTo("YWJj");
        await Assert.That(version.TryGetProperty("r", out _)).IsFalse();

        var cursor = page.GetProperty("page").GetProperty("links").EnumerateArray()
            .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("cursor").GetString()!;
        foreach (var flags in new[]
        {
            """{"doc":true,"inline":["versions.r","meta"],"binary":true,"specversion":"1.0-rc4"}""",
            """{"doc":true,"inline":["meta","versions.r"],"specversion":"1.0-rc4"}"""
        })
        {
            var changed = Parse($$$"""
                {"operation":"read","target":"/gs/g/rs","flags":{{{flags}}},"page":{"cursor":"{{{cursor}}}"}}
                """);
            var mismatch = await Assert.That(async () => await Read(pager, changed, caller, s_request)).Throws<RegistryException>();
            await Assert.That(mismatch!.Diagnostic.Code).IsEqualTo("bad_request");
        }

        var binaryWithoutInline = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"inline":["versions"],"binary":true}}
            """);
        var nested = (await Read(pager, binaryWithoutInline, caller, s_request)).GetProperty("value")
            .GetProperty("a").GetProperty("versions").EnumerateObject().Single().Value;
        await Assert.That(nested.TryGetProperty("rbase64", out _)).IsFalse();

        var wrongVersion = Parse("""
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"specversion":"99.0"}}
            """);
        var unsupported = await Assert.That(async () => await Read(pager, wrongVersion, caller, s_request)).Throws<RegistryException>();
        await Assert.That(unsupported!.Diagnostic.Code).IsEqualTo("unsupported_specversion");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PageThatCannotFitMqttDoesNotConsumeCoreCursorQuota(bool empty)
    {
        var caller = Principal("authorized");
        var pager = new MqttNativePagination(await SeedAsync(caller, populate: !empty, maxCursors: 1));
        var initial = Parse(empty ? """
            {"operation":"read","target":"/gs","flags":{"doc":true},"page":{"limit":1}}
            """ : """
            {"operation":"read","target":"/gs/g/rs","flags":{"doc":true},"page":{"limit":1}}
            """);
        var tooLarge = await Assert.That(async () =>
            await pager.ReadAsync(initial, caller, "authorized", s_request, 19, 5, 160, new(), CancellationToken.None))
            .Throws<RegistryException>();
        await Assert.That(tooLarge!.Diagnostic.Code).IsEqualTo("byte_limit");
        var page = await Read(pager, initial, caller, s_request);
        var order = page.GetProperty("order");
        if (empty)
        {
            await Assert.That(order.GetArrayLength()).IsEqualTo(0);
            var link = page.GetProperty("page").GetProperty("links").EnumerateArray().Single();
            await Assert.That(link.GetProperty("rel").GetString()).IsEqualTo("self");
        }
        else
        {
            await Assert.That(order[0].GetString()).IsEqualTo("a");
        }
        var full = await Assert.That(async () => await Read(pager, initial, caller, s_request)).Throws<RegistryException>();
        await Assert.That(full!.Diagnostic.Code).IsEqualTo("server_busy");
    }

    [Test]
    public async Task NativePageLinksKeepTheirTimestampAndExpireAtTheOriginalDeadline()
    {
        var caller = Principal("authorized");
        var clock = new PaginationClock();
        var pager = new MqttNativePagination(await SeedAsync(caller, populate: true, timeProvider: clock));
        var request = Parse("""
            {"operation":"read","target":"/gs/%67/rs","flags":{"doc":true},"page":{"limit":1}}
            """);
        var initial = await Read(pager, request, caller, s_request);
        var links = initial.GetProperty("page").GetProperty("links").EnumerateArray().ToArray();
        var next = links.Single(link => link.GetProperty("rel").GetString() == "next");
        var expires = next.GetProperty("expires").GetString();
        await Assert.That(expires).IsEqualTo("2030-01-01T00:01:00.0000000Z");
        await Assert.That(links.All(link => link.GetProperty("expires").GetString() == expires)).IsTrue();
        var continuation = Continuation(Target, next.GetProperty("cursor").GetString()!);
        clock.Elapsed = TimeSpan.FromSeconds(30);
        var second = await Read(pager, continuation, caller, s_request);
        await Assert.That(second.GetProperty("page").GetProperty("links").EnumerateArray()
            .All(link => link.GetProperty("expires").GetString() == expires)).IsTrue();
        clock.Elapsed = TimeSpan.FromMinutes(1);
        var expired = await Assert.That(async () => await Read(pager, continuation, caller, s_request))
            .Throws<RegistryException>();
        await Assert.That(expired!.Diagnostic.Code).IsEqualTo("bad_request");
        await Assert.That(expired.Diagnostic.Path).IsEqualTo("/page/cursor");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EmptyNativePageRetainsOnlyASelfCursorWhenEnabled(bool retain)
    {
        var caller = Principal("authorized");
        var pager = new MqttNativePagination(await SeedAsync(caller, populate: false, maxCursors: 1), retain);
        var reply = await Read(pager, Parse("""
            {"operation":"read","target":"/gs","flags":{"doc":true},"page":{"limit":1}}
            """), caller, s_request);
        await Assert.That(reply.GetProperty("order").GetArrayLength()).IsEqualTo(0);
        var links = reply.GetProperty("page").GetProperty("links");
        if (!retain)
        {
            await Assert.That(links.GetArrayLength()).IsEqualTo(0);
            var repeated = await Read(pager, Parse("""
                {"operation":"read","target":"/gs","flags":{"doc":true},"page":{"limit":1}}
                """), caller, s_request);
            await Assert.That(repeated.GetProperty("page").GetProperty("links").GetArrayLength()).IsEqualTo(0);
            return;
        }
        var self = links.EnumerateArray().Single();
        await Assert.That(self.GetProperty("rel").GetString()).IsEqualTo("self");
        await Assert.That(self.GetProperty("count").GetUInt64()).IsEqualTo(0UL);
        await Assert.That(self.GetProperty("limit").GetUInt64()).IsEqualTo(1UL);
        await Assert.That(self.TryGetProperty("offset", out _)).IsFalse();
        var replay = await Read(pager, Continuation("/gs", self.GetProperty("cursor").GetString()!), caller, s_request);
        await Assert.That(replay.GetProperty("order").GetArrayLength()).IsEqualTo(0);
        await Assert.That(replay.GetProperty("page").GetProperty("links")[0].TryGetProperty("offset", out _)).IsFalse();
    }

    private static MqttNativeRequest Continuation(string target, string cursor) => Parse(ContinuationJson(target, cursor));

    private static string ContinuationJson(string target, string cursor) => $$$"""
        {"operation":"read","target":"{{{target}}}","flags":{"doc":true},"page":{"cursor":"{{{cursor}}}"}}
        """;

    private static MqttNativeRequest Parse(string json) => MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(json), new());

    private static async Task<JsonElement> Read(MqttNativePagination pager, MqttNativeRequest request,
        ClaimsPrincipal caller, MqttPublishProperties envelope)
    {
        var frame = await pager.ReadAsync(request, caller, caller.FindFirst(ClaimTypes.NameIdentifier)!.Value,
            envelope, 19, 5, 8192, new(), CancellationToken.None);
        var reply = MqttPublishPacket.Decode(frame, 8192, 2);
        return MqttNativeCollectionReply.Parse(reply.Payload.Span, request, new(), continuationLimit: 1).Result;
    }

    private static ClaimsPrincipal Principal(string id) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "mqtt-test"));

    private static async Task<RegistryEngine> SeedAsync(ClaimsPrincipal caller, bool populate, int maxCursors = 32,
        int maxPageRecords = 100, bool hasDocument = false, TimeProvider? timeProvider = null,
        IRegistryAuthorizationPolicy? policy = null, IRegistryPersistence? persistence = null)
    {
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test"),
            AllowCapabilityUpdates = true,
            TimeProvider = timeProvider ?? TimeProvider.System,
            QueryLimits = new() { MaxCursors = maxCursors, MaxPageRecords = maxPageRecords, CursorLifetime = TimeSpan.FromMinutes(1) },
            Model = RegistryModel.Compile(RegistryJson.Parse($$$"""
                {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":{{{(hasDocument ? "true" : "false")}}} } } },
                "ds":{"singular":"d","resources":{"items":{"singular":"item"} } } } }
                """))
        }, persistence ?? new InMemoryRegistryPersistence(), policy ?? new AllowPolicy());
        var context = new RegistryOperationContext(caller);
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":true}""")
        }, context);
        if (populate)
        {
            foreach (var id in new[] { "b", "a" })
            {
                await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/g/rs/" + id))
                {
                    Metadata = RegistryJson.Create(writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", id);
                        writer.WriteEndObject();
                    })
                }, context);
            }
        }
        return engine;
    }

    private sealed class PaginationClock : TimeProvider
    {
        internal TimeSpan Elapsed { get; set; }
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero) + Elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private sealed class AllowPolicy : IRegistryAuthorizationPolicy
    {
        private string? _deniedReadPath;

        internal void DenyRead(string? path) => Volatile.Write(ref _deniedReadPath, path);

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(
                access != RegistryAccess.Read || path.EscapedPath != Volatile.Read(ref _deniedReadPath));
    }

    private sealed class BrokerReadOnlyProjection(IRegistryPersistence inner) : IRegistryPersistence
    {
        public bool IsReadOnly => true;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            inner.ReadSnapshotAsync(cancellationToken);
        public ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default) => throw new NotSupportedException("The capture projection is read-only.");
    }

    private sealed class NoReadSource(bool localCapabilities = false) : IFederationReadSource
    {
        public NativeRegistryContext Context => throw new InvalidOperationException("Unexpected source access.");
        public JsonElement Capabilities => localCapabilities ? RegistryJson.Parse("{}").RootElement :
            throw new InvalidOperationException("Unexpected source access.");
        public RegistryModel Model => throw new InvalidOperationException("Unexpected source access.");
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected source access.");
    }
}
