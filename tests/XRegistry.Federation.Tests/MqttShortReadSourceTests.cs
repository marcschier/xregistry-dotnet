// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public class MqttShortReadSourceTests
{
    private const string ResourceMetadata =
        """{"entity":{"self":"#/entity","metaurl":"#/entity/meta","meta":{"self":"#/entity/meta"}}}""";

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProducerOwnedShortCollectionTraversesAnAuthenticatedBrokerWithoutReResolution(bool captured)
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
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        using var trustRoot = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Setting("CA"), token));
        var source = new CountingReadSource(captured
            ? new CapturedRegistryReadSourceTests.Fixture().Open(token: token)
            : new Source { Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement });
        await using var receiver = await MqttRegistryReadHost.OpenAsync(endpoint, "producerView", requests,
            source, (topic, _) => ValueTask.FromResult(topic == replies), _ => "producer-view",
            trustRoot: trustRoot, maxPacketBytes: packetBudget,
            credentials: new("xregreceiver", Encoding.UTF8.GetBytes(Setting("RECEIVER_PASSWORD"))),
            cancellationToken: token);
        var sender = new MqttRegistryReader(endpoint, requests, replies, maxPacketBytes: packetBudget,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("SENDER_PASSWORD"))));

        var capabilities = await ExchangeAsync("""{"operation":"capabilities","target":"/"}""");
        await Assert.That(FederationCapabilities.GetResolutionOwner(capabilities.GetProperty("value")))
            .IsEqualTo(FederationResolutionOwner.Producer);
        var path = captured ? CapturedRegistryReadSourceTests.Fixture.Collection : "/gs/g/rs";
        var id = captured ? "a" : "r~1";
        var collection = await ExchangeAsync($$"""{"operation":"collection","target":"{{path}}"}""");
        await Assert.That(collection.GetProperty("value").GetProperty(id).GetProperty("self").GetString())
            .IsEqualTo(captured ? "#/a" : "#/r~01");
        var memberOrigin = collection.GetProperty("memberorigins").GetProperty(id);
        await Assert.That(memberOrigin.GetProperty("source").GetString()).IsEqualTo("producer-view");
        await Assert.That(memberOrigin.GetProperty("selectedxid").GetString()).IsEqualTo(path + "/" + id);
        var expected = new List<FederationOperation> { FederationOperation.Capabilities, FederationOperation.Collection };
        if (captured)
        {
            var model = await ExchangeAsync("""{"operation":"model","target":"/"}""");
            await Assert.That(model.GetProperty("value").GetProperty("groups")
                .GetProperty("sets").GetProperty("singular").GetString()).IsEqualTo("set");
            var entity = await ExchangeAsync($$"""
                {"operation":"entity","target":"{{CapturedRegistryReadSourceTests.Fixture.Resource}}"}
                """);
            var metadata = entity.GetProperty("value");
            await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(CapturedRegistryReadSourceTests.Fixture.Resource);
            await Assert.That(metadata.GetProperty("self").GetString()).IsEqualTo("#");
            expected.Add(FederationOperation.Model);
            expected.Add(FederationOperation.Entity);
            const string version = CapturedRegistryReadSourceTests.Fixture.Resource + "/versions/1.0.0";
            var serving = receiver.ProcessNextAsync(5, token).AsTask();
            var outcome = await sender.ReadDocumentAsync(RegistryPath.Parse(version), (_, result, _) =>
            {
                var origin = result.GetProperty("origin");
                return ValueTask.FromResult(origin.GetProperty("source").GetString() == "producer-view" &&
                    origin.GetProperty("revision").GetString() == "snapshot-1" ? source.Model : null);
            },
                trustRoot: trustRoot, cancellationToken: token);
            await serving;
            await Assert.That(outcome.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(outcome.Document!.CopyBytes().SequenceEqual(CapturedRegistryReadSourceTests.Fixture.First)).IsTrue();
            expected.Add(FederationOperation.Document);
            expected.Add(FederationOperation.Entity);
        }
        await Assert.That(source.Reads.SequenceEqual(expected)).IsTrue();

        async Task<JsonElement> ExchangeAsync(string request)
        {
            var serving = receiver.ProcessNextAsync(5, token).AsTask();
            var outcome = await sender.ReadAsync(RegistryJson.Parse(request), trustRoot: trustRoot, cancellationToken: token);
            await serving;
            await Assert.That(outcome.Status).IsEqualTo("200");
            if (outcome.Error.ValueKind != JsonValueKind.Undefined)
            {
                throw new InvalidOperationException($"Short request {request} failed: {outcome.Error.GetRawText()}");
            }
            return outcome.Result;
        }

        static string Setting(string name) =>
            Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_" + name) ??
            throw new InvalidOperationException("The broker fixture is missing a required setting.");
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task BrokerOriginsSeparateServingCatalogAndRegistryIdentityDisclosure()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        if (address is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set XREGISTRY_TEST_MQTT_BROKER to run the dedicated broker fixture.");
        }
        const string requests = "qualification/deployment/request";
        const string replies = "qualification/deployment/reply";
        const string identity = "urn:example:Plant";
        const string version = "/categories/public/registries/source/versions/v2";
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        using var root = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Setting("CA"), token));
        var clientSelection = CatalogDescription.Parse(Encoding.UTF8.GetBytes($$$"""
            {"federationprofiles":[{"binding":"mqtt","endpoint":"{{{address}}}","parameters":{"topicbase":"{{{requests}}}"}}]}
            """)).Select(new(["mqtt"]));
        var supplier = CatalogDescription.Parse("""
            {"federationprofiles":[{"binding":"http","endpoint":"https://source.example/"}]}
            """u8.ToArray()).Select(new(["http"]));
        var catalog = new NativeRegistryContext("git", "https://catalog.example/repo", "catalog-pin", true);
        var source = new Source
        {
            Context = new("http", supplier.Endpoint, "source-pin", true)
            {
                RegistryUri = identity, CatalogOrigin = new(catalog, version, supplier)
            },
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement
        };
        var disclose = false;
        await using var host = await MqttRegistryReadHost.OpenAsync(new Uri(address), "originHost", requests, source,
            (topic, _) => ValueTask.FromResult(topic == replies), context => context == catalog ? "catalog" : "supplier",
            trustRoot: root, credentials: new("xregreceiver", Encoding.UTF8.GetBytes(Setting("RECEIVER_PASSWORD"))),
            discloseRegistryUri: (topic, context) => disclose && topic == replies && context == source.Context,
            cancellationToken: token);
        var expected = MqttCatalogOriginExpectation.ForCatalog(version, supplier);
        var checkIdentity = false;
        var reader = new MqttRegistryReader(new Uri(clientSelection.Endpoint),
            clientSelection.Parameters.GetProperty("topicbase").GetString()!, replies,
            credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("SENDER_PASSWORD"))))
        {
            ProducerResolved = true,
            CatalogOriginExpectation = (_, _) => expected,
            ExpectedRegistryUri = (_, member) => checkIdentity && member is not null ? identity : null
        };
        var collection = RegistryJson.Parse("""{"operation":"collection","target":"/gs/g/rs"}""");
        async Task<JsonElement> Exchange(RegistryJson request)
        {
            var serving = host.ProcessNextAsync(5, token).AsTask();
            var reading = reader.ReadAsync(request, root, token).AsTask();
            await Task.WhenAll(serving, reading);
            await Assert.That(serving.Result.Replied).IsTrue();
            return reading.Result.Result;
        }

        var hidden = await Exchange(collection);
        await Assert.That(hidden.GetRawText()).DoesNotContain(identity);
        await Assert.That((await Exchange(RegistryJson.Parse("""{"operation":"model","target":"/"}""")))
            .GetRawText()).DoesNotContain(identity);
        checkIdentity = true;
        await Check.Error(async () => await Exchange(collection), FederationErrorCode.InconsistentSnapshot);
        disclose = true;
        var visible = await Exchange(collection);
        foreach (var origin in new[] { visible.GetProperty("origin"), visible.GetProperty("memberorigins").GetProperty("r~1") })
        {
            await Assert.That(origin.GetProperty("registryuri").GetString()).IsEqualTo(identity);
            await Assert.That(origin.GetProperty("revision").GetString()).IsEqualTo("source-pin");
            var reported = origin.GetProperty("catalog");
            await Assert.That(reported.GetProperty("source").GetString()).IsEqualTo("catalog");
            await Assert.That(reported.GetProperty("selectedxid").GetString()).IsEqualTo(version);
            await Assert.That(reported.GetProperty("advertisement").GetRawText()).IsEqualTo(supplier.Data.GetRawText());
        }
        await Assert.That(visible.GetProperty("value").GetRawText()).DoesNotContain(identity);
        expected = MqttCatalogOriginExpectation.ForCatalog(version, clientSelection);
        await Check.Error(async () => await Exchange(collection), FederationErrorCode.InconsistentSnapshot);
        await Assert.That(source.ReadCalls).IsEqualTo(5);

        static string Setting(string name) => Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_" + name) ??
            throw new InvalidOperationException("The broker fixture is missing a required setting.");
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task ReaderVerifiesShortFormsAndNativeReadsFromAnIndependentMqttProducer()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        var packages = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_PAHO");
        if (address is null || packages is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set the broker and Paho package directory for independent MQTT qualification.");
        }
        // Each read retains the client's deadline; this budget covers the entire sequence.
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = lifetime.Token;
        using var trustRoot = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Setting("CA"), token));
        using var peer = StartIndependentPeer(packages);
        var errors = peer.StandardError.ReadToEndAsync(token);
        try
        {
            var ready = await peer.StandardOutput.ReadLineAsync(token);
            if (ready != "READY")
            {
                throw new InvalidOperationException("The independent MQTT producer did not subscribe: " + await errors);
            }
            var client = new MqttRegistryReader(new Uri(address), "qualification/deployment/request",
                "qualification/deployment/reply", credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("SENDER_PASSWORD"))));
            var capabilities = await Read("""{"operation":"capabilities","target":"/"}""");
            await Assert.That(FederationCapabilities.GetResolutionOwner(capabilities.GetProperty("value")))
                .IsEqualTo(FederationResolutionOwner.Producer);
            await Assert.That(capabilities.GetProperty("origin").GetProperty("selectedxid").GetString()).IsEqualTo("/");
            var modelReply = await Read("""{"operation":"model","target":"/"}""");
            var model = RegistryModel.Compile(RegistryJson.FromElement(modelReply.GetProperty("value")));
            var entity = await Read("""{"operation":"entity","target":"/sets/test/things/pump"}""");
            await Assert.That(entity.GetProperty("value").GetProperty("xid").GetString()).IsEqualTo("/sets/test/things/pump");
            await Assert.That(entity.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
            var suppliers = new Dictionary<string, MqttCatalogOriginExpectation>(StringComparer.Ordinal);
            foreach (var id in new[] { "pump", "valve" })
            {
                var advertisement = CatalogDescription.Parse(Encoding.UTF8.GetBytes($$$"""
                    {"federationprofiles":[{"binding":"http","endpoint":"https://{{{id}}}.example/"}]}
                    """)).Select(new(["http"]));
                suppliers.Add(id, MqttCatalogOriginExpectation.ForCatalog(
                    "/categories/public/registries/" + id + "/versions/v2", advertisement));
            }
            var checkedMembers = new List<string>();
            var producer = new MqttRegistryReader(new Uri(address), "qualification/deployment/request",
                "qualification/deployment/reply", credentials: new("xregsender", Encoding.UTF8.GetBytes(Setting("SENDER_PASSWORD"))))
            {
                ProducerResolved = true,
                ExpectedRegistryUri = (_, member) => member is null ? null : "urn:plant:" + member,
                CatalogOriginExpectation = (_, member) =>
                {
                    if (member is null) { return MqttCatalogOriginExpectation.NoCatalog; }
                    checkedMembers.Add(member);
                    return suppliers[member];
                }
            };
            var collection = (await producer.ReadAsync(RegistryJson.Parse(
                """{"operation":"collection","target":"/sets/test/things"}"""), trustRoot, token)).Result;
            await Assert.That(collection.GetProperty("value").EnumerateObject().Select(member => member.Name)
                .Order(StringComparer.Ordinal).SequenceEqual(["pump", "valve"])).IsTrue();
            foreach (var member in collection.GetProperty("value").EnumerateObject())
            {
                await Assert.That(member.Value.GetProperty("xid").GetString()).IsEqualTo("/sets/test/things/" + member.Name);
                var memberOrigin = collection.GetProperty("memberorigins").GetProperty(member.Name);
                await Assert.That(memberOrigin.GetProperty("selectedxid").GetString()).IsEqualTo("/sets/upstream/things/" + member.Name);
                await Assert.That(memberOrigin.GetProperty("revision").GetString()).IsEqualTo(member.Name + "-pin");
                await Assert.That(memberOrigin.GetProperty("source").GetString()).IsEqualTo("supplier-" + member.Name);
            }
            var version = RegistryPath.Parse("/sets/test/things/pump/versions/1");
            var outcome = await client.ReadDocumentAsync(version, (_, reply, _) =>
            {
                var origin = reply.GetProperty("origin");
                return ValueTask.FromResult(origin.GetProperty("source").GetString() == "independent-python" &&
                    origin.GetProperty("revision").GetString() == "independent-1" ? model : null);
            }, trustRoot: trustRoot, cancellationToken: token);
            await Assert.That(outcome.Status).IsEqualTo("200");
            await Assert.That(outcome.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(outcome.Document!.CopyBytes().SequenceEqual(new byte[] { 0, 0xff, 0x0d, 0x0a })).IsTrue();
            await Assert.That(outcome.Document.ContentType).IsEqualTo("application/octet-stream");

            ValueTask<MqttRegistryReadOutcome> ReadRoot() => producer.ReadRegistryRootAsync("urn:plant:View", trustRoot, token);
            var nativeRoot = await ReadRoot();
            await Assert.That(nativeRoot.Result.GetProperty("value").GetProperty("registryid").GetString()).IsEqualTo("python-registry");
            await Check.Error(async () => await ReadRoot(), FederationErrorCode.IntegrityError);
            await Check.Error(async () => await ReadRoot(), FederationErrorCode.IntegrityError);
            await Check.Error(async () => await ReadRoot(), FederationErrorCode.InvalidPackage);
            await Assert.That((await ReadRoot()).Error.GetProperty("code").GetString()).IsEqualTo("forbidden");
            var nativeModel = await ReadNative("""{"operation":"read","target":"/","surface":"model"}""");
            await Assert.That(nativeModel.Result.GetProperty("value").GetRawText())
                .IsEqualTo(modelReply.GetProperty("value").GetRawText());
            var nativeCapabilities = await ReadNative("""{"operation":"read","target":"/","surface":"capabilities"}""");
            await Assert.That(FederationCapabilities.GetResolutionOwner(nativeCapabilities.Result.GetProperty("value")))
                .IsEqualTo(FederationResolutionOwner.Producer);
            var nativeDocument = await ReadNative("""{"operation":"read","target":"/sets/test/things/pump/versions/1","view":"document"}""", model);
            await Assert.That(nativeDocument.Document!.CopyBytes().SequenceEqual(new byte[] { 0, 0x7f, 0x0d, 0x0a })).IsTrue();
            await Assert.That(nativeDocument.Document.ContentType).IsEqualTo("application/octet-stream");
            await Assert.That(nativeDocument.Result.GetProperty("value").GetProperty("metadata").GetProperty("xid").GetString())
                .IsEqualTo(version.ToXid());
            var initial = RegistryJson.Parse("""
                {"operation":"read","target":"/sets/test/things","flags":{"doc":true},"page":{"limit":1}}
                """);
            checkedMembers.Clear();
            await using var pages = producer.ReadNativePagesAsync(initial, trustRoot, cancellationToken: token).GetAsyncEnumerator();
            await Assert.That(await pages.MoveNextAsync()).IsTrue();
            var first = pages.Current.Result;
            await Assert.That(first.GetProperty("order")[0].GetString()).IsEqualTo("valve");
            var nextCursor = first.GetProperty("page").GetProperty("links").EnumerateArray()
                .Single(link => link.GetProperty("rel").ValueEquals("next")).GetProperty("cursor").GetString()!;
            await Assert.That(nextCursor).IsEqualTo("python+page/2==");
            await Assert.That(await pages.MoveNextAsync()).IsTrue();
            var last = pages.Current.Result;
            await Assert.That(await pages.MoveNextAsync()).IsFalse();
            await Assert.That(checkedMembers.SequenceEqual(["valve", "pump"], StringComparer.Ordinal)).IsTrue();
            await Assert.That(first.GetProperty("memberorigins").GetProperty("valve").GetProperty("revision").GetString())
                .IsEqualTo("valve-pin");
            await Assert.That(last.GetProperty("memberorigins").GetProperty("pump").GetProperty("revision").GetString())
                .IsEqualTo("pump-pin");
            await Assert.That(last.GetProperty("order")[0].GetString()).IsEqualTo("pump");
            await Assert.That(last.GetProperty("value").GetProperty("pump").GetProperty("xid").GetString()).IsEqualTo("/sets/test/things/pump");
            await Assert.That(last.GetProperty("memberorigins").GetProperty("pump").GetProperty("selectedxid").GetString())
                .IsEqualTo("/sets/upstream/things/pump");
            var links = last.GetProperty("page").GetProperty("links").EnumerateArray().ToArray();
            await Assert.That(links.Any(link => link.GetProperty("rel").ValueEquals("next"))).IsFalse();
            await Assert.That(links.Single(link => link.GetProperty("rel").ValueEquals("self")).GetProperty("offset").GetUInt64())
                .IsEqualTo(1UL);

            var updated = await Mutate("""
                {"operation":"update","target":"/sets/test/things/pump/versions/1","flags":{"doc":true},
                 "body":{"epoch":4,"name":"updated by MQTT"}}
                """);
            await Assert.That(updated.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(updated.Result.GetProperty("value").GetProperty("epoch").GetUInt64()).IsEqualTo(5UL);
            var stale = await Mutate("""
                {"operation":"update","target":"/sets/test/things/pump/versions/1","flags":{"doc":true},
                 "body":{"epoch":4,"name":"stale overwrite"}}
                """);
            await Assert.That(stale.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(stale.Error.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
            var readback = await ReadNative("""
                {"operation":"read","target":"/sets/test/things/pump/versions/1","flags":{"doc":true}}
                """);
            var retained = readback.Result.GetProperty("value");
            await Assert.That(retained.GetProperty("epoch").GetUInt64()).IsEqualTo(5UL);
            await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("updated by MQTT");

            var replacement = await client.ReplaceVersionDocumentWithFlagsAsync(RegistryJson.Parse("""
                {"operation":"replace","target":"/sets/test/things/pump/versions/1","view":"document","flags":{"doc":true},
                 "body":{"metadata":{"epoch":5},"document":{"base64":"","contenttype":"application/octet-stream"}}}
                """), trustRoot: trustRoot, cancellationToken: token);
            await Assert.That(replacement.Status).IsEqualTo("200");
            await Assert.That(replacement.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(replacement.Document!.Length).IsEqualTo(0L);
            await Assert.That(replacement.Result.GetProperty("value").GetProperty("metadata").GetProperty("epoch").GetUInt64())
                .IsEqualTo(6UL);
            var empty = await ReadNative("""{"operation":"read","target":"/sets/test/things/pump/versions/1","view":"document"}""", model);
            await Assert.That(empty.Document!.Length).IsEqualTo(0L);
            await Assert.That(empty.Document.ContentType).IsEqualTo("application/octet-stream");
            var emptyMetadata = empty.Result.GetProperty("value").GetProperty("metadata");
            await Assert.That(emptyMetadata.GetProperty("self").GetString()).IsEqualTo(
                address + "/qualification/deployment/request/read" + version.ToXid());
            await Assert.That(emptyMetadata.GetProperty("documenturl").GetString()).IsEqualTo(
                address + "/qualification/deployment/request/document/read" + version.ToXid());
            await Assert.That(emptyMetadata.GetProperty("xid").GetString()).IsEqualTo(version.ToXid());
            await Assert.That(emptyMetadata.GetProperty("name").GetString()).IsEqualTo("updated by MQTT");
            var staleDelete = await client.DeleteVersionAsync(version, 5, trustRoot, token);
            await Assert.That(staleDelete.Status).IsEqualTo("200");
            await Assert.That(staleDelete.ConfirmedDeleted).IsFalse();
            await Assert.That(staleDelete.Error.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
            var deleted = await client.DeleteVersionAsync(version, 6, trustRoot, token);
            await Assert.That(deleted.Status).IsEqualTo("200");
            await Assert.That(deleted.ConfirmedDeleted).IsTrue();
            await Assert.That(deleted.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            var missing = await client.ReadNativeAsync(RegistryJson.Parse(
                """{"operation":"read","target":"/sets/test/things/pump/versions/1","view":"document"}"""),
                model, trustRoot: trustRoot, cancellationToken: token);
            await Assert.That(missing.Status).IsEqualTo("200");
            await Assert.That(missing.Error.GetProperty("code").GetString()).IsEqualTo("not_found");
            await Assert.That(missing.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(missing.Document).IsNull();
            var processed = await client.UpsertResourceMetadataWithFlagsAsync(RegistryJson.Parse("""
                {"operation":"upsert","target":"/sets/test/things/pump","flags":{"doc":true},
                 "body":{"name":"new publication"}}
                """), trustRoot: trustRoot, cancellationToken: token);
            await Assert.That(processed.Status).IsEqualTo("200");
            await Assert.That(processed.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(processed.Result.GetProperty("location").GetString())
                .IsEqualTo(processed.Result.GetProperty("contentlocation").GetString());
            var location = MqttNavigationAddress.Parse(processed.Result.GetProperty("contentlocation").GetString()!);
            await Assert.That(location.Broker).IsEqualTo(new Uri(address));
            await Assert.That(location.RequestTopic).IsEqualTo("qualification/deployment/request");
            var assigned = processed.Result.GetProperty("value");
            await Assert.That(assigned.GetProperty("self").GetString()).IsEqualTo("#");
            await Assert.That(location.Read.AuthoredTarget).IsEqualTo(assigned.GetProperty("xid").GetString());
            var selectedVersion = await ReadNative(RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("operation", location.Read.Operation);
                writer.WriteString("target", location.Read.AuthoredTarget);
                writer.WriteEndObject();
            }).RootElement.GetRawText());
            var selectedMetadata = selectedVersion.Result.GetProperty("value");
            await Assert.That(selectedMetadata.GetProperty("versionid").GetString()).IsEqualTo("server-chosen");
            await Assert.That(selectedMetadata.GetProperty("name").GetString()).IsEqualTo("new publication");
            await peer.WaitForExitAsync(token);
            await Assert.That(peer.ExitCode).IsEqualTo(0).Because(await errors);

            async Task<JsonElement> Read(string request)
            {
                var reply = await client.ReadAsync(RegistryJson.Parse(request), trustRoot: trustRoot, cancellationToken: token);
                await Assert.That(reply.Status).IsEqualTo("200");
                await Assert.That(reply.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
                return reply.Result;
            }

            async Task<MqttRegistryReadOutcome> ReadNative(string request, RegistryModel? verifiedModel = null)
            {
                var reply = await client.ReadNativeAsync(RegistryJson.Parse(request), verifiedModel,
                    trustRoot: trustRoot, cancellationToken: token);
                await Assert.That(reply.Status).IsEqualTo("200");
                await Assert.That(reply.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
                return reply;
            }

            async Task<MqttVersionMetadataMutationOutcome> Mutate(string request)
            {
                var reply = await client.MutateVersionMetadataAsync(RegistryJson.Parse(request),
                    trustRoot: trustRoot, cancellationToken: token);
                await Assert.That(reply.Status).IsEqualTo("200");
                return reply;
            }
        }
        finally
        {
            await peer.WaitForExitAsync(CancellationToken.None);
        }

        static string Setting(string name) =>
            Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_" + name) ??
            throw new InvalidOperationException("The broker fixture is missing a required setting.");
    }

    [Test]
    [NotInParallel(MqttDeploymentBrokerTests.SharedBroker)]
    public async Task IndependentMqttRequesterVerifiesShortAndNativeReadsFromTheDotnetHost()
    {
        var address = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_BROKER");
        var packages = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_PAHO");
        if (address is null || packages is null)
        {
            throw new TUnit.Core.Exceptions.SkipTestException("Set the broker and Paho package directory for independent MQTT qualification.");
        }
        var ca = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_CA") ??
            throw new InvalidOperationException("The broker fixture is missing its CA path.");
        var password = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD") ??
            throw new InvalidOperationException("The broker fixture is missing its receiver credential.");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = lifetime.Token;
        using var trustRoot = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(ca, token));
        var source = new CapturedRegistryReadSourceTests.Fixture().Open(token: token);
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "broker-native")], "fixture"));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "live",
            PublicRoot = new("https://registry.example.test"),
            Model = source.Model,
            AllowCapabilityUpdates = true,
        }, new InMemoryRegistryPersistence(), new IndependentBrokerPolicy());
        using (var document = new MemoryStream([0, 0x7f, 0x0d, 0x0a], writable: false))
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace,
                RegistryPath.Parse(CapturedRegistryReadSourceTests.Fixture.Resource + "/versions/1.0.0"))
            {
                Document = document,
                ContentType = "application/octet-stream",
                Metadata = RegistryJson.Parse("""{"wotid":"urn:test:device:v1"}"""),
            }, new(caller), token);
        }
        using (var document = new MemoryStream([0x42], writable: false))
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace,
                RegistryPath.Parse(CapturedRegistryReadSourceTests.Fixture.Collection + "/b/versions/1.0.0"))
            {
                Document = document,
                ContentType = "application/octet-stream",
                Metadata = RegistryJson.Parse("""{"wotid":"urn:test:device:other"}"""),
            }, new(caller), token);
        }
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":true}"""),
        }, new(caller), token);
        await using var host = await MqttRegistryReadHost.OpenAsync(new Uri(address), "dotnetShortHost",
            "qualification/deployment/request", source,
            static (topic, _) => ValueTask.FromResult(topic == "qualification/deployment/reply"), static _ => "dotnet-capture",
            trustRoot: trustRoot, maxPacketBytes: 64 * 1024,
            versionDeletion: new(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
            {
                EnableMetadataReads = true,
                EnableDocumentReads = true,
                EnableResourceReads = true,
                EnableGroupReads = true,
                EnableRegistryReads = true,
                EnableRegistryServiceReads = true,
                EnableDocumentMetadataWrites = true,
                EnableDocumentWrites = true,
                EnableResourceUpsert = true,
                EnableCollectionMutations = true,
            },
            pagination: new(engine, (_, _) => ValueTask.FromResult<MqttPaginationCaller?>(new(caller, "broker-native"))),
            credentials: new("xregreceiver", Encoding.UTF8.GetBytes(password)), cancellationToken: token);
        using var peer = StartIndependentPeer(packages, "request");
        var output = peer.StandardOutput.ReadToEndAsync(token);
        var errors = peer.StandardError.ReadToEndAsync(token);
        var serving = ServeAsync();
        try
        {
            await peer.WaitForExitAsync(token);
            await Assert.That(peer.ExitCode).IsEqualTo(0).Because(await errors);
            await serving;
            await Assert.That((await output).Trim()).IsEqualTo("VERIFIED 25");
        }
        finally
        {
            await lifetime.CancelAsync();
            await peer.WaitForExitAsync(CancellationToken.None);
            if (!serving.IsCompletedSuccessfully)
            {
                try { await serving; }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }
        }

        async Task ServeAsync()
        {
            for (var index = 0; index < 25; index++)
            {
                var delivered = await host.ProcessNextAsync(5, token);
                await Assert.That(delivered.Replied).IsTrue();
            }
        }
    }

    private sealed class IndependentBrokerPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(caller.Identity?.IsAuthenticated == true);
    }

    [Test]
    public async Task IndependentSubscriberSendsTheExactResolvedSharedFilter()
    {
        var packages = Environment.GetEnvironmentVariable("XREGISTRY_TEST_MQTT_PAHO") ??
            throw new TUnit.Core.Exceptions.SkipTestException("Set the Paho package directory for the independent subscriber.");
        var endpoint = EndpointDefinition.Materialize(RegistryJson.Parse("""
            {"usage":["subscriber","consumer"],"protocol":"MQTT/5.0",
             "protocoloptions":{"topicfilter":"orders/{tenant}/+/#","sharedsubscriptiongroup":"{group}"}}
            """), RegistryJson.Parse("""{"tenant":"a/b","group":"west"}"""));
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var peer = StartIndependentPeer(packages, "subscribe", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            endpoint.MqttSubscriptionFilter!);
        var errors = peer.StandardError.ReadToEndAsync(token);
        try
        {
            using var connection = await listener.AcceptTcpClientAsync(token);
            await using var stream = connection.GetStream();
            var connect = await MqttPacketStream.ReadAsync(stream, 4096, token);
            await Assert.That(connect![0]).IsEqualTo((byte)0x10);
            await stream.WriteAsync(new byte[] { 0x20, 3, 0, 0, 0 }, token);
            var frame = await MqttPacketStream.ReadAsync(stream, 4096, token);
            var packet = new MqttPacketStream.Cursor(frame!);
            await Assert.That(packet.Byte()).IsEqualTo((byte)0x82);
            await Assert.That(packet.VariableInteger()).IsEqualTo(packet.Remaining);
            var id = packet.UInt16();
            await Assert.That(packet.VariableInteger()).IsZero();
            await Assert.That(packet.Text()).IsEqualTo("$share/west/orders/a%2Fb/+/#");
            await Assert.That(packet.Byte()).IsEqualTo((byte)1);
            await Assert.That(packet.Remaining).IsZero();
            await stream.WriteAsync(new byte[] { 0x90, 4, (byte)(id >> 8), (byte)id, 0, 1 }, token);
        }
        finally
        {
            await peer.WaitForExitAsync(CancellationToken.None);
        }
        await Assert.That(peer.ExitCode).IsZero().Because(await errors);
    }

    private static System.Diagnostics.Process StartIndependentPeer(string packages, params string[] arguments)
    {
        var start = new System.Diagnostics.ProcessStartInfo("python")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MqttIndependentResponder.py"));
        foreach (var argument in arguments) { start.ArgumentList.Add(argument); }
        start.Environment["PYTHONPATH"] = packages;
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        return System.Diagnostics.Process.Start(start) ??
            throw new InvalidOperationException("The independent MQTT peer did not start.");
    }

    private sealed class CountingReadSource(IFederationReadSource inner) : IFederationReadSource
    {
        internal List<FederationOperation> Reads { get; } = [];
        public NativeRegistryContext Context => inner.Context;
        public JsonElement Capabilities => inner.Capabilities;
        public RegistryModel? Model => inner.Model;
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken)
        {
            Reads.Add(request.Operation);
            return inner.ReadAsync(request, cancellationToken);
        }
    }

    [Test]
    [Arguments(false, "doc", false)]
    [Arguments(true, "doc", true)]
    [Arguments(true, "versioned-doc", true)]
    [Arguments(true, "incompatible-doc", false)]
    [Arguments(true, "no-version-evidence", false)]
    [Arguments(true, "page", false)]
    [Arguments(true, "api", false)]
    public async Task NativeCollectionServingRequiresOptInAndExplicitUnpaginatedDocumentView(bool enabled,
        string form, bool success)
    {
        var source = new Source
        {
            Capabilities = form is "versioned-doc" or "incompatible-doc"
                ? RegistryJson.Parse("""{"specversions":["1.0-rc4"]}""").RootElement : default
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var payload = form switch
        {
            "doc" => """{"operation":"read","target":"/gs/g/rs","flags":{"doc":true}}"""u8.ToArray(),
            "versioned-doc" or "no-version-evidence" =>
                """{"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"specversion":"1.0.42-RC4"}}"""u8.ToArray(),
            "incompatible-doc" =>
                """{"operation":"read","target":"/gs/g/rs","flags":{"doc":true,"specversion":"2.0"}}"""u8.ToArray(),
            "page" => """{"operation":"read","target":"/gs/g/rs","flags":{"doc":true},"page":{"limit":1}}"""u8.ToArray(),
            _ => """{"operation":"read","target":"/gs/g/rs"}"""u8.ToArray()
        };
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(publish, payload, 42),
            "registry/req", 19, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
            source, _ => "local", CancellationToken.None, enableNativeDocumentViewCollections: enabled);
        var reply = MqttPublishPacket.Decode(exchange.Reply!, 4096, 2);
        var request = MqttNativeRequest.Parse(payload, new());
        var outcome = MqttNativeCollectionReply.Parse(reply.Payload.Span, request, new(), sortedByDefault: true);
        var versionError = form is "no-version-evidence" or "incompatible-doc";
        if (success)
        {
            var value = outcome.Result.GetProperty("value").GetProperty("r~1");
            await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("#/r~01");
            await Assert.That(outcome.Result.GetProperty("order")[0].GetString()).IsEqualTo("r~1");
            await Assert.That(outcome.Result.GetProperty("memberorigins").GetProperty("r~1").GetProperty("source").GetString())
                .IsEqualTo("local");
        }
        else
        {
            await Assert.That(outcome.Error.GetProperty("code").GetString())
                .IsEqualTo(versionError ? "unsupported_specversion" : "unsupported_operation");
        }
        await Assert.That(source.ReadCalls).IsEqualTo(success || versionError ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MinimumReadsSurviveOptionalRouteConfiguration(bool configureDeletion)
    {
        var source = new Source
        {
            Capabilities = RegistryJson.Parse("""{"specversions":["1.0-rc4"],"pagination":true,"flags":["limit"]}""").RootElement,
            MetadataOverride = """{"entity":{"xid":"/","self":"#/entity","registryid":"example","specversion":"1.0-rc4"}}"""
        };
        var route = configureDeletion ? new MqttNativeMutationReplyTests.MqttDispatchFixture(false).Route : null;
        async Task<JsonElement> Read(string suffix)
        {
            var reply = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send(suffix, "{}", source, route);
            return reply.GetProperty("result").GetProperty("value");
        }
        var root = await Read("read/");
        await Assert.That(root.GetProperty("registryid").GetString()).IsEqualTo("example");
        await Assert.That(root.GetProperty("self").GetString()).IsEqualTo("mqtts://broker.example.test:8884/tenant/registry/read/");
        await Assert.That((await Read("model/read")).GetProperty("groups").TryGetProperty("gs", out _)).IsTrue();
        var profile = await Read("capabilities/read");
        await Assert.That(profile.GetProperty("specversions")[0].GetString()).IsEqualTo("1.0-rc4");
        await Assert.That(profile.GetProperty("pagination").GetBoolean()).IsFalse();
        await Assert.That(profile.GetProperty("flags").EnumerateArray().Any(flag => flag.GetString() == "limit")).IsFalse();
        await Assert.That(source.Capabilities.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(source.ReadCalls).IsEqualTo(3);
    }

    [Test]
    [Arguments(false, "read", "model", 1)]
    [Arguments(true, "read", "model", 1)]
    [Arguments(true, "catalog-read", "model", 1)]
    [Arguments(true, "changed-context", "inconsistent_snapshot", 1)]
    [Arguments(true, "options", "options", 0)]
    [Arguments(true, "replace", "bad_request", 0)]
    [Arguments(true, "valid-mutation", "unsupported_operation", 0)]
    public async Task PacketDispatchAlwaysServesTheMandatoryNativeModelRead(bool enabled, string operation,
        string expected, int sourceReads)
    {
        var fromCatalog = operation == "catalog-read";
        const string descriptionXid = "/catalogs/c/registries/r/versions/v2";
        var catalog = new NativeRegistryContext("git", "https://catalog.example.test/repo", "catalog-pin", true);
        var advertisement = RegistryJson.Parse("""{"binding":"http","endpoint":"https://selected.example.test/registry/"}""");
        var source = new Source
        {
            ResultContext = operation == "changed-context" ? new("http", "https://different.example/") : null,
            Context = new("http", "https://selected.example.test/registry/", "source-pin", true)
            {
                CatalogOrigin = fromCatalog ? new(catalog, descriptionXid, new(advertisement.RootElement, 0, false)) : null
            }
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var payload = System.Text.Encoding.UTF8.GetBytes(operation == "valid-mutation"
            ? """{"operation":"replace","target":"/","surface":"modelsource","body":{"groups":{}}}"""
            : $$"""{"operation":"{{(fromCatalog || operation == "changed-context" ? "read" : operation)}}","target":"/","surface":"model"}""");
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(publish, payload, 42),
            "registry/req", 19, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
            source, context => operation == "changed-context"
                ? throw new InvalidOperationException("The substituted source must not receive an origin label.")
                : context == catalog ? "catalog-label" : "source-label", CancellationToken.None,
            enableNativeModelReads: enabled);
        var reply = MqttPublishPacket.Decode(exchange.Reply!, 4096, 2);
        var root = RegistryJson.Parse(reply.Payload.Span).RootElement;
        if (expected == "model")
        {
            var request = MqttNativeRequest.Parse(payload, new());
            var result = MqttNativeReadReply.Parse(reply.Payload.Span, request, new()).Result;
            var value = result.GetProperty("value");
            await Assert.That(value.GetProperty("groups").TryGetProperty("gs", out _)).IsTrue();
            await Assert.That(value.TryGetProperty("model", out _)).IsFalse();
            var origin = result.GetProperty("origin");
            await Assert.That(origin.GetProperty("source").GetString()).IsEqualTo("source-label");
            await Assert.That(origin.GetProperty("selectedxid").GetString()).IsEqualTo("/");
            await Assert.That(origin.GetProperty("revision").GetString()).IsEqualTo("source-pin");
            await Assert.That(origin.TryGetProperty("catalog", out var catalogOrigin)).IsEqualTo(fromCatalog);
            if (fromCatalog)
            {
                await Assert.That(catalogOrigin.GetProperty("source").GetString()).IsEqualTo("catalog-label");
                await Assert.That(catalogOrigin.GetProperty("selectedxid").GetString()).IsEqualTo(descriptionXid);
                await Assert.That(catalogOrigin.GetProperty("advertisement").GetRawText())
                    .IsEqualTo(advertisement.RootElement.GetRawText());
            }
        }
        else if (expected == "options")
        {
            var operations = root.GetProperty("result").GetProperty("value").GetProperty("operations");
            await Assert.That(operations.EnumerateArray().Select(static item => item.GetString()).SequenceEqual(["read", "options"]))
                .IsTrue();
        }
        else
        {
            await Assert.That(root.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(expected);
        }
        await Assert.That(source.ReadCalls).IsEqualTo(sourceReads);
    }

    [Test]
    [Arguments("1.0.42-RC4", """{"specversions":["1.0-rc4"]}""", true)]
    [Arguments("2.0", """{"specversions":["1.0-rc4"]}""", false)]
    [Arguments("1.0-rc4", "{}", false)]
    [Arguments("1.0-rc4", """{"specversions":["1.0-rc4","2.0"]}""", false)]
    public async Task SourceBackedModelNegotiationRequiresVersionEvidence(string version, string capabilities, bool supported)
    {
        var source = new Source { Capabilities = RegistryJson.Parse(capabilities).RootElement };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var payload = System.Text.Encoding.UTF8.GetBytes($$$"""
            {"operation":"read","target":"/","surface":"model","flags":{"specversion":"{{{version}}}"}}
            """);
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(publish, payload, 42),
            "registry/req", 19, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
            source, static _ => "local", CancellationToken.None, enableNativeModelReads: true);
        var reply = MqttPublishPacket.Decode(exchange.Reply!, 4096, 2);
        var result = MqttNativeReadReply.Parse(reply.Payload.Span, MqttNativeRequest.Parse(payload, new()), new());
        if (supported)
        {
            await Assert.That(result.Result.GetProperty("value").GetProperty("groups").TryGetProperty("gs", out _)).IsTrue();
        }
        else
        {
            await Assert.That(result.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
            await Assert.That(result.Error.GetProperty("code").GetString()).IsEqualTo("unsupported_specversion");
        }
    }

    [Test]
    public async Task ProducerViewRejectsLocalReadOverridesBeforeBrokerConnection()
    {
        var source = new Source { Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement };
        var route = new MqttNativeMutationReplyTests.MqttDispatchFixture(false).Route with
        {
            EnableMetadataReads = true, EnableRegistryServiceReads = false
        };
        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await MqttRegistryReadHost.OpenAsync(new Uri("mqtts://not-contacted.invalid"), "host", "test/root",
                source, (_, _) => ValueTask.FromResult(true), _ => "local", versionDeletion: route));
        await Assert.That(error!.Message).Contains("producer-resolved");
        await Assert.That(source.ReadCalls).IsZero();
        var disabled = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await MqttRegistryReadHost.OpenAsync(new Uri("mqtts://not-contacted.invalid"), "host", "test/root",
                source, (_, _) => ValueTask.FromResult(true), _ => "local", enableNativeDocumentViewCollections: false));
        await Assert.That(disabled!.ParamName).IsEqualTo("enableNativeDocumentViewCollections");
        var response = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("capabilities/read", "{}", source, route);
        await Assert.That(response.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
    }

    [Test]
    [Arguments("/gs/g/rs/r", "/upstream/g/rs/r", false)]
    [Arguments("/gs/g/rs/r", "/upstream/g/rs/r/versions/v1", true)]
    [Arguments("/gs/g/rs/r/versions/v1", "/upstream/g/rs/r/versions/v2", false)]
    [Arguments("/gs/g/rs/r/versions/v1", "/upstream/g/rs/r/versions/v1", true)]
    public async Task DocumentServingRequiresTheSupplyingExactVersion(string target, string selected, bool accepted)
    {
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}""")),
            Document = new([1, 2, 3]),
            SelectedXid = selected
        };
        var request = new MqttShortReadRequest("document", RegistryPath.Parse(target), null, null);
        if (!accepted)
        {
            await Check.Error(async () => await MqttShortReadSource.ReadAsync(source, request, new(), _ => "view", default),
                FederationErrorCode.InvalidPackage);
            return;
        }
        var (reply, _) = await MqttShortReadSource.ReadAsync(source, request, new(), _ => "view", default);
        await Assert.That(reply.RootElement.GetProperty("origin").GetProperty("selectedxid").GetString()).IsEqualTo(selected);
    }

    [Test]
    [Arguments("complete")]
    [Arguments("missing")]
    [Arguments("extra")]
    [Arguments("kind")]
    [Arguments("case")]
    public async Task MixedProducerMembersRetainTheirOwnSelectedPathsPinsAndDisclosure(string scenario)
    {
        var view = new NativeRegistryContext("view", "urn:test:view", "view-pin", true);
        var first = new NativeRegistryContext("git", "https://example.test/repo", "source-pin", true)
        {
            RegistryUri = "urn:test:shared"
        };
        var second = new NativeRegistryContext("http", "https://example.test/live", "observation")
        {
            RegistryUri = "urn:test:shared"
        };
        var origins = new Dictionary<string, FederationMemberOrigin>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new("/upstream/g/rs/local-a", first),
            ["b"] = new("/others/g/assets/local-b", second)
        };
        if (scenario == "missing") { origins.Remove("b"); }
        if (scenario == "extra") { origins.Add("c", new("/others/g/assets/c", second)); }
        if (scenario == "kind") { origins["b"] = new("/others/g", second); }
        if (scenario == "case") { origins.Remove("b"); origins.Add("B", new("/others/g/assets/b", second)); }
        var source = new Source
        {
            Context = view,
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement,
            CollectionMetadata = """
                {"complete":true,"entities":{"a":{"xid":"/gs/g/rs/a","self":"#/entities/a","metaurl":"https://example.test/a/meta"},
                  "b":{"xid":"/gs/g/rs/b","self":"#/entities/b","metaurl":"https://example.test/b/meta"}}}
                """,
            Origins = origins
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var payload = """{"operation":"read","target":"/gs/g/rs","flags":{"doc":true}}"""u8.ToArray();
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(publish, payload, 42),
            "registry/req", 19, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
            source, context => context.Binding, default, enableNativeDocumentViewCollections: true,
            discloseRegistryUri: (_, context) => context == first);
        var reply = MqttPublishPacket.Decode(exchange.Reply!, 4096, 2);
        var request = MqttNativeRequest.Parse(payload, new());
        var outcome = MqttNativeCollectionReply.Parse(reply.Payload.Span, request, new());
        if (scenario != "complete")
        {
            await Assert.That(outcome.Error.GetProperty("code").GetString()).IsEqualTo("invalid_package");
            return;
        }
        var result = outcome.Result;
        MqttCatalogOriginExpectation.ValidateIdentities(result, request.Target, null, true, default);
        await Assert.That(result.GetProperty("origin").GetProperty("revision").GetString()).IsEqualTo("view-pin");
        var a = result.GetProperty("memberorigins").GetProperty("a");
        var b = result.GetProperty("memberorigins").GetProperty("b");
        await Assert.That(a.GetProperty("source").GetString()).IsEqualTo("git");
        await Assert.That(a.GetProperty("selectedxid").GetString()).IsEqualTo("/upstream/g/rs/local-a");
        await Assert.That(a.GetProperty("revision").GetString()).IsEqualTo("source-pin");
        await Assert.That(a.GetProperty("registryuri").GetString()).IsEqualTo("urn:test:shared");
        await Assert.That(b.GetProperty("source").GetString()).IsEqualTo("http");
        await Assert.That(b.GetProperty("selectedxid").GetString()).IsEqualTo("/others/g/assets/local-b");
        await Assert.That(b.GetProperty("revision").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(b.TryGetProperty("registryuri", out _)).IsFalse();
    }

    [Test]
    public async Task CompleteCollectionRebasesPointersToTheWireValueAndUsesAnOpaqueOriginLabel()
    {
        var source = new Source();
        var request = new MqttShortReadRequest("collection", RegistryPath.Parse("/gs/g/rs"), null, null);
        var (result, _) = await MqttShortReadSource.ReadAsync(source, request, new(), _ => "local-1", default);
        var value = result.RootElement.GetProperty("value").GetProperty("r~1");
        await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("#/r~01");
        await Assert.That(value.GetProperty("metaurl").GetString()).IsEqualTo("#/r~01/meta");
        var origin = result.RootElement.GetProperty("memberorigins").GetProperty("r~1");
        await Assert.That(origin.GetProperty("source").GetString()).IsEqualTo("local-1");
        await Assert.That(origin.GetProperty("selectedxid").GetString()).IsEqualTo("/gs/g/rs/r~1");
    }

    [Test]
    [Arguments("text/plain; charset=utf-8")]
    [Arguments("text/plain; charset=utf-8; profile=\"one,two\"")]
    [Arguments("text/plain; charset=utf-8; CHARSET=utf-16")]
    [Arguments("text/*")]
    public async Task ShortReadSourcePreservesSingleContentTypeStrings(string contentType)
    {
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}""")),
            Document = new(new byte[] { 0xff }, contentType)
        };
        var request = new MqttShortReadRequest("document", RegistryPath.Parse("/gs/g/rs/r/versions/v1"), null, null);
        var (result, _) = await MqttShortReadSource.ReadAsync(source, request, new(), _ => "local", default);
        await Assert.That(result.RootElement.GetProperty("value").GetProperty("contenttype").GetString()).IsEqualTo(contentType);
    }

    [Test]
    public async Task DocumentlessShortReadUsesTheEntityOperation()
    {
        var source = new Source();
        var request = new MqttShortReadRequest("document", RegistryPath.Parse("/gs/g/rs/r~1"), null, null);
        var (result, resource) = await MqttShortReadSource.ReadAsync(source, request, new(), _ => "local", default);
        await Assert.That(source.Operation).IsEqualTo(FederationOperation.Entity);
        await Assert.That(resource!.HasDocument).IsFalse();
        await Assert.That(result.RootElement.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
    }

    [Test]
    [Arguments("r", false)]
    [Arguments("rbase64", true)]
    [Arguments("rurl", false)]
    public async Task SourceBackedDocumentWrapperOmitsTheSeparateRepresentation(string field, bool projection)
    {
        const string xid = "/gs/g/rs/r/versions/v1";
        var metadata = new JsonObject
        {
            ["self"] = "#/entity", ["xid"] = xid, ["rid"] = "r", ["versionid"] = "v1",
            ["documenturl"] = "https://example.test/source",
            ["extension"] = new JsonObject { ["rbase64"] = "opaque" },
            [field] = field switch { "r" => "a", "rbase64" => "YQ==", _ => "https://example.test/source" }
        };
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}""")),
            Document = new("a"u8),
            MetadataOverride = new JsonObject { ["entity"] = metadata }.ToJsonString()
        };
        var request = MqttNativeRequest.Decode("test", "test/document/read" + xid,
            projection ? """{"flags":{"doc":true}}"""u8 : "{}"u8, new());
        var (reply, _) = await MqttShortReadSource.ReadAsync(source,
            new("document", request.Target, null, null), new(), _ => "view", default,
            native: request, broker: new("mqtts://broker.example"));
        var parsed = MqttNativeReadReply.Parse(Encoding.UTF8.GetBytes("{\"result\":" + reply.RootElement.GetRawText() + "}"),
            request, new(), request.ResolveAddress(source.Model));
        var result = parsed.Result.GetProperty("value").GetProperty("metadata");
        await Assert.That(parsed.Document!.ExactBytes.SequenceEqual("a"u8)).IsTrue();
        await Assert.That(result.TryGetProperty(field, out _)).IsFalse();
        await Assert.That(result.TryGetProperty("documenturl", out _)).IsEqualTo(!projection);
        await Assert.That(result.GetProperty("extension").GetProperty("rbase64").GetString()).IsEqualTo("opaque");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceBackedApiNavigationRewritesOnlyModelDefinedLinks(bool collection)
    {
        const string broker = "mqtts://broker.example";
        const string prefix = broker + "/registry/req/";
        const string target = "/gs/g/rs/a";
        const string metadata = """
            {"self":"#ROOT","metaurl":"#ROOT/meta","versionsurl":"#ROOT/versions",
             "extension":{"self":"opaque","versionsurl":"not-navigation"},
             "meta":{"self":"#ROOT/meta","defaultversionid":"v1","defaultversionurl":"#ROOT/versions/v1"},
             "versions":{"v1":{"self":"#ROOT/versions/v1"},
                         "v2":{"self":"#ROOT/versions/v2","rurl":"https://external.example/v2"}}}
            """;
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}""")),
            MetadataOverride = collection ? null : "{\"entity\":" + metadata.Replace("ROOT", "/entity", StringComparison.Ordinal) + "}",
            CollectionMetadata = "{\"complete\":true,\"entities\":{\"a\":" +
                metadata.Replace("ROOT", "/entities/a", StringComparison.Ordinal) + "}}"
        };
        var path = collection ? "/gs/g/rs" : target;
        var publish = new MqttPublishProperties("registry/req/read" + path, 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1, [new("__protVer", "1.0")]);
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(new(publish, 42, false, "{}"u8.ToArray()),
            "registry/req", 19, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true), source,
            static _ => "local", CancellationToken.None, enableNativeDocumentViewCollections: true, metadataBroker: new Uri(broker));
        var result = RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, 4096, 2).Payload.Span).RootElement;
        await Assert.That(result.TryGetProperty("error", out _)).IsFalse().Because(result.GetRawText());
        var value = result.GetProperty("result").GetProperty("value");
        var item = collection ? value.GetProperty("a") : value;
        var read = prefix + "read" + target;
        await Assert.That(item.GetProperty("self").GetString()).IsEqualTo(read);
        await Assert.That(item.GetProperty("metaurl").GetString()).IsEqualTo(read + "/meta");
        await Assert.That(item.GetProperty("versionsurl").GetString()).IsEqualTo(read + "/versions");
        var meta = item.GetProperty("meta");
        await Assert.That(meta.GetProperty("self").GetString()).IsEqualTo(read + "/meta");
        await Assert.That(meta.GetProperty("defaultversionurl").GetString()).IsEqualTo(read + "/versions/v1");
        var versions = item.GetProperty("versions");
        await Assert.That(versions.GetProperty("v1").GetProperty("self").GetString()).IsEqualTo(read + "/versions/v1");
        await Assert.That(versions.GetProperty("v1").GetProperty("documenturl").GetString())
            .IsEqualTo(prefix + "document/read" + target + "/versions/v1");
        await Assert.That(versions.GetProperty("v2").GetProperty("documenturl").GetString()).IsEqualTo("https://external.example/v2");
        await Assert.That(item.GetProperty("extension").GetProperty("self").GetString()).IsEqualTo("opaque");
        await Assert.That(item.GetProperty("extension").GetProperty("versionsurl").GetString()).IsEqualTo("not-navigation");
    }

    [Test]
    [Arguments("read", "local")]
    [Arguments("read", "external")]
    [Arguments("read", "long-topic")]
    [Arguments("document/read", "external")]
    [Arguments("document/read", "missing")]
    public async Task NativeSourceRepliesDistinguishMetadataLocatorsFromMissingDocumentBytes(string operation, string scenario)
    {
        const string xid = "/gs/g/rs/r/versions/v1";
        const string uri = "https://documents.example/item";
        var topicBase = scenario == "long-topic" ? new string('a', ushort.MaxValue - "/read".Length - xid.Length) : "registry/req";
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}
                """)),
            MetadataOverride = scenario == "external" ? """{"entity":{"self":"#/entity","rurl":"https://documents.example/item"}}""" : null,
            ExternalDocument = scenario == "external" ? RegistryJson.Parse("""{"kind":"external","uri":"https://documents.example/item"}""").RootElement : default,
            ReadError = scenario == "missing" ? FederationErrorCode.NotFound : null
        };
        var publish = new MqttPublishProperties(topicBase + "/" + operation + xid, 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1, [new("__protVer", "1.0")]);
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(new(publish, 42, false, "{}"u8.ToArray()),
            topicBase, 19, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true), source,
            static _ => "local", CancellationToken.None, metadataBroker: new Uri("mqtts://broker.example"));
        var reply = RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, 4096, 2).Payload.Span).RootElement;
        if (operation == "read" && scenario != "long-topic")
        {
            var metadata = reply.GetProperty("result").GetProperty("value");
            await Assert.That(metadata.GetProperty("self").GetString()).IsEqualTo("mqtts://broker.example/registry/req/read" + xid);
            await Assert.That(metadata.GetProperty("documenturl").GetString()).IsEqualTo(scenario == "external"
                ? uri : "mqtts://broker.example/registry/req/document/read" + xid);
        }
        else
        {
            await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(scenario switch
            {
                "long-topic" => "unsupported_operation",
                "missing" => "not_found",
                _ => "data_retrieval_error"
            });
        }
        await Assert.That(source.ReadCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments("external", "unavailable")]
    [Arguments("missing", "not_found")]
    [Arguments("denied", "policy_denied")]
    [Arguments("unavailable", "unavailable")]
    [Arguments("integrity", "integrity_error")]
    [Arguments("empty", null)]
    public async Task ShortDocumentRepliesPreserveRetrievalOutcomesWithoutSubstitutingLocators(
        string scenario, string? errorCode)
    {
        const string xid = "/gs/g/rs/r/versions/v1";
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}""")),
            Document = scenario == "empty" ? new([], "application/octet-stream") : null,
            ExternalDocument = scenario == "external"
                ? RegistryJson.Parse("""{"kind":"external","uri":"https://documents.example/item"}""").RootElement
                : default,
            ReadError = scenario switch
            {
                "missing" => FederationErrorCode.NotFound,
                "denied" => FederationErrorCode.PolicyDenied,
                "unavailable" => FederationErrorCode.Unavailable,
                "integrity" => FederationErrorCode.IntegrityError,
                _ => null
            }
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req",
            """{"operation":"document","target":"/gs/g/rs/r/versions/v1"}"""u8.ToArray(),
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);

        await Assert.That(source.ReadCalls).IsEqualTo(1);
        await Assert.That(source.Operation).IsEqualTo(FederationOperation.Document);
        var envelope = reply!.RootElement;
        if (errorCode is not null)
        {
            await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(errorCode);
            await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
            await Assert.That(envelope.GetRawText()).DoesNotContain("documents.example");
        }
        else
        {
            var result = envelope.GetProperty("result");
            await Assert.That(result.GetProperty("value").GetProperty("base64").GetString()).IsEqualTo("");
            await Assert.That(result.GetProperty("origin").GetProperty("selectedxid").GetString()).IsEqualTo(xid);
        }
    }

    [Test]
    [Arguments("full")]
    [Arguments("bounded-json")]
    [Arguments("oversized-request")]
    [Arguments("empty-status")]
    [Arguments("no-room")]
    [Arguments("denied")]
    [Arguments("retained")]
    public async Task PacketDispatchSeparatesAckFromAuthorizedSizeBoundedReply(string scenario)
    {
        var source = new Source();
        var publish = new MqttPublishProperties("registry/req/read/gs/g/rs", 1, scenario == "retained", "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var limitError = """{"error":{"code":"limit_exceeded"}}"""u8.ToArray();
        var bound = scenario switch
        {
            "bounded-json" => MqttPublishPacket.EncodeReply(publish, 19, 5, "200", limitError, 4096).Length,
            "empty-status" => MqttPublishPacket.EncodeReply(publish, 19, 5, "503", [], 4096).Length,
            "no-room" => 2,
            _ => 4096
        };
        var authorizationCalls = 0;
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(new(publish, 42, false,
                """{"flags":{"doc":true}}"""u8.ToArray()),
            "registry/req", 19, 5, bound, scenario == "oversized-request" ? new() { MaxBytes = 1 } : new(), new(), (topic, _) =>
            {
                authorizationCalls++;
                return ValueTask.FromResult(scenario != "denied" && topic == "client/reply");
            }, source, _ => "source-1", CancellationToken.None, enableNativeDocumentViewCollections: true);
        await Assert.That(MqttPubAckPacket.Decode(exchange.Acknowledgment!, 42, 4, 0).Accepted).IsTrue();
        await Assert.That(authorizationCalls).IsEqualTo(scenario == "retained" ? 0 : 1);
        await Assert.That(source.ReadCalls != 0).IsEqualTo(scenario is "full" or "bounded-json");
        await Assert.That(exchange.ReplyLimitExceeded).IsEqualTo(scenario is "empty-status" or "no-room");
        if (scenario is "no-room" or "denied" or "retained")
        {
            await Assert.That(exchange.Reply).IsNull();
            return;
        }
        var reply = MqttPublishPacket.Decode(exchange.Reply!, bound, 2);
        var usable = MqttEnvelope.TryValidateReply(reply.Properties, "client/reply", publish.CorrelationData.Span,
            reply.Payload.Length, out var status);
        await Assert.That(usable).IsTrue();
        await Assert.That(status).IsEqualTo(scenario == "empty-status" ? "503" : "200");
        await Assert.That(reply.Properties.UserProperties.Any(static item => item.Key == "xregtxid")).IsFalse();
        if (scenario is "bounded-json" or "oversized-request")
        {
            await Assert.That(reply.Payload.Span.SequenceEqual(limitError)).IsTrue();
        }
    }

    [Test]
    public async Task AuthorizedDeliveryReadsAndValidatesACompleteSourceResult()
    {
        var source = new Source();
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req",
            """{"operation":"collection","target":"/gs/g/rs"}"""u8.ToArray(),
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);

        await Assert.That(reply!.RootElement.GetProperty("result").GetProperty("value").GetProperty("r~1")
            .GetProperty("self").GetString()).IsEqualTo("#/r~01");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShortReadRejectsAResultFromAnotherContextWithoutReportingItsOrigin(bool collection)
    {
        var source = new Source { ResultContext = new("test", "https://different.example/") };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var labels = 0;
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req", collection
                ? """{"operation":"collection","target":"/gs/g/rs"}"""u8.ToArray()
                : """{"operation":"entity","target":"/gs/g/rs/r~1"}"""u8.ToArray(),
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source,
            _ => { labels++; return "source-1"; }, default);

        await Assert.That(source.ReadCalls).IsEqualTo(1);
        var envelope = reply!.RootElement;
        await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
        await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("inconsistent_snapshot");
        await Assert.That(labels).IsEqualTo(0);
    }

    [Test]
    [Arguments("entity", "/gs/other/rs/r~1", false)]
    [Arguments("collection", "/gs/other/rs", false)]
    [Arguments("selector", "/gs/other/rs/r~1", false)]
    [Arguments("selector", "/gs/g/rs/r~1", true)]
    public async Task ShortMetadataReplyRequiresTheAddressedTargetOrDirectMember(
        string form, string selectedXid, bool accepted)
    {
        var source = new Source
        {
            SelectedXid = selectedXid,
            CollectionMetadata = form == "selector" ? ResourceMetadata : null
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var request = form switch
        {
            "entity" => """{"operation":"entity","target":"/gs/g/rs/r~1"}"""u8.ToArray(),
            "selector" => """{"operation":"collection","target":"/gs/g/rs","selector":{"label":"region","value":"north"}}"""u8.ToArray(),
            _ => """{"operation":"collection","target":"/gs/g/rs"}"""u8.ToArray()
        };
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req", request,
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);
        var envelope = reply!.RootElement;

        if (accepted)
        {
            var result = envelope.GetProperty("result");
            await Assert.That(result.GetProperty("value").GetProperty("r~1").GetProperty("self").GetString())
                .IsEqualTo("#/r~01");
            await Assert.That(result.GetProperty("memberorigins").GetProperty("r~1").GetProperty("selectedxid").GetString())
                .IsEqualTo(selectedXid);
        }
        else
        {
            await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
            await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("invalid_package");
        }
    }

    [Test]
    [Arguments("entity", """{"entity":{"xid":"/gs/other/rs/r~1","self":"#/entity"}}""")]
    [Arguments("collection", """{"xid":"/gs/other/rs","complete":true,"entities":{}}""")]
    [Arguments("collection", """{"complete":true,"entities":{"r~1":{"xid":"/gs/g/rs/other","self":"#/entities/r~01"}}}""")]
    [Arguments("collection", """{"complete":true,"entities":{"r~1":{"xid":null,"self":"#/entities/r~01"}}}""")]
    public async Task ShortMetadataReplyRejectsConflictingPayloadIdentity(string operation, string metadata)
    {
        var source = new Source { MetadataOverride = metadata };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var path = operation == "entity" ? "/gs/g/rs/r~1" : "/gs/g/rs";
        var payload = System.Text.Encoding.UTF8.GetBytes($$"""{"operation":"{{operation}}","target":"{{path}}"}""");
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req", payload,
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);

        await Assert.That(source.ReadCalls).IsEqualTo(1);
        var envelope = reply!.RootElement;
        await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
        await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("entity", """{"entity":{"self":"#/entity","rs":[]}}""")]
    [Arguments("entity", """{"entity":{"self":"#/entity","rs":{},"rscount":1}}""")]
    [Arguments("entity", """{"entity":{"self":"#/entity","rs":{"r":{"xid":"/gs/g/rs/other","self":"#/entity/rs/r"}}}}""")]
    [Arguments("entity", """{"entity":{"self":"#/entity","rs":{"-bad":{}}}}""")]
    [Arguments("collection", """{"complete":true,"entities":{"-bad":{}}}""")]
    public async Task ShortMetadataReplyRejectsMalformedCollectionMembers(string operation, string metadata)
    {
        var source = new Source { MetadataOverride = metadata };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var path = operation == "entity" ? "/gs/g" : "/gs/g/rs";
        var payload = System.Text.Encoding.UTF8.GetBytes($$"""{"operation":"{{operation}}","target":"{{path}}"}""");
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req", payload,
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);

        var envelope = reply!.RootElement;
        await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
        await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("""{"entity":{}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity"}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity","metaurl":"/gs/g/rs/r~1/meta"}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity","metaurl":"#/entity/meta"}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity","versionsurl":"#/entity/versions"}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity/missing"}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity","metaurl":"#/entity/meta","meta":{"self":"#/entity/meta","defaultversionid":"v1","defaultversionurl":"#/entity/versions/v1"}}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity","metaurl":"#/entity/meta","meta":{"self":"#/entity/meta","defaultversionid":"v1"}}}""", false)]
    [Arguments("""{"entity":{"self":"#/entity","metaurl":"https://registry.example/gs/g/rs/r~1/meta"}}""", true)]
    public async Task ShortMetadataReplyNeverEmitsPointersToOmittedTargets(string metadata, bool absolute)
    {
        var source = new Source { MetadataOverride = metadata };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req",
            """{"operation":"entity","target":"/gs/g/rs/r~1"}"""u8.ToArray(),
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);
        var envelope = reply!.RootElement;

        if (absolute)
        {
            var value = envelope.GetProperty("result").GetProperty("value");
            await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("#");
            await Assert.That(value.GetProperty("metaurl").GetString()).IsEqualTo("https://registry.example/gs/g/rs/r~1/meta");
        }
        else
        {
            await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
            await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_operation");
        }
        await Assert.That(source.ReadCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments("local", true)]
    [Arguments("remote", false)]
    [Arguments("wrong-type", false)]
    [Arguments("projected-state", false)]
    [Arguments("expanded-versions", false)]
    public async Task ShortAliasMetadataRetainsItsLocalReferenceWithoutTargetState(string scenario, bool accepted)
    {
        const string xid = "/gs/g/rs/r~1";
        const string local = "/gs/other/rs/target";
        var target = scenario switch
        {
            "remote" => "https://different.example/gs/g/rs/target",
            "wrong-type" => "/gs/g/notes/target",
            _ => local
        };
        var projected = scenario == "projected-state" ? ""","readonly":false""" : "";
        var versions = scenario == "expanded-versions" ? ""","versions":{"v1":{}}""" : "";
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false},"notes":{"singular":"note","hasdocument":false}}}}}""")),
            MetadataOverride = $$$"""
                {"entity":{"xid":"{{{xid}}}","self":"#/entity","metaurl":"#/entity/meta",
                "meta":{"self":"#/entity/meta","xref":"{{{target}}}"{{{projected}}}}{{{versions}}}}}
                """
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req",
            """{"operation":"entity","target":"/gs/g/rs/r~1"}"""u8.ToArray(),
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);

        await Assert.That(source.ReadCalls).IsEqualTo(1);
        var envelope = reply!.RootElement;
        if (accepted)
        {
            var value = envelope.GetProperty("result").GetProperty("value");
            await Assert.That(value.GetProperty("xid").GetString()).IsEqualTo(xid);
            await Assert.That(value.GetProperty("meta").GetProperty("xref").GetString()).IsEqualTo(local);
            await Assert.That(value.TryGetProperty("versions", out _)).IsFalse();
        }
        else
        {
            await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("invalid_package");
            await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
        }
    }

    [Test]
    [Arguments("complete-empty", null)]
    [Arguments("incomplete", "invalid_package")]
    [Arguments("unavailable", "unavailable")]
    [Arguments("no-match", "not_found")]
    [Arguments("ambiguous", "ambiguous")]
    public async Task ShortCollectionRepliesDistinguishEmptyFromIncompleteOrFailedSelection(string scenario,
        string? errorCode)
    {
        var source = new Source
        {
            CollectionMetadata = scenario == "incomplete"
                ? """{"complete":false,"entities":{}}""" : """{"complete":true,"entities":{}}""",
            ReadError = scenario switch
            {
                "unavailable" => FederationErrorCode.Unavailable,
                "no-match" => FederationErrorCode.NotFound,
                "ambiguous" => FederationErrorCode.Ambiguous,
                _ => null
            }
        };
        var selector = scenario is "no-match" or "ambiguous";
        var payload = selector
            ? """{"operation":"collection","target":"/gs/g/rs","selector":{"label":"region","value":"*"}}"""u8.ToArray()
            : """{"operation":"collection","target":"/gs/g/rs"}"""u8.ToArray();
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req", payload,
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "source-1", default);

        await Assert.That(source.ReadCalls).IsEqualTo(1);
        if (selector)
        {
            await Assert.That(source.Selector?.Matches(RegistryJson.Parse("""{"region":"*"}""").RootElement)).IsTrue();
            await Assert.That(source.Selector?.Matches(RegistryJson.Parse("""{"region":"north"}""").RootElement)).IsFalse();
        }
        var envelope = reply!.RootElement;
        if (errorCode is not null)
        {
            await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(errorCode);
            await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
        }
        else
        {
            var result = envelope.GetProperty("result");
            await Assert.That(result.GetProperty("value").GetRawText()).IsEqualTo("{}");
            await Assert.That(result.GetProperty("memberorigins").GetRawText()).IsEqualTo("{}");
            await Assert.That(result.GetProperty("origin").GetProperty("selectedxid").GetString()).IsEqualTo("/gs/g/rs");
        }
    }

    [Test]
    [Arguments("stable-producer", true)]
    [Arguments("changed-owner", false)]
    [Arguments("changed-model", false)]
    public async Task ShortReadUsesTheSelectedModelAndResolutionOwner(string scenario, bool accepted)
    {
        var source = new Source
        {
            Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"producer"}}""").RootElement,
            CollectionMetadata = """{"complete":true,"entities":{}}""",
            ReadStarted = fixture =>
            {
                if (scenario == "changed-owner")
                {
                    fixture.Capabilities = RegistryJson.Parse("""{"federation":{"resolution":"consumer"}}""").RootElement;
                }
                else if (scenario == "changed-model")
                {
                    fixture.Model = RegistryModel.Compile(RegistryJson.Parse(
                        """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""));
                }
            }
        };
        var publish = new MqttPublishProperties("registry/req", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var reply = await MqttShortReadDispatcher.DispatchAsync(publish, "registry/req",
            """{"operation":"collection","target":"/gs/g/rs"}"""u8.ToArray(),
            new(), new(), (topic, _) => ValueTask.FromResult(topic == "client/reply"), source, _ => "local", default);

        await Assert.That(source.ReadCalls).IsEqualTo(1);
        var envelope = reply!.RootElement;
        if (accepted)
        {
            await Assert.That(envelope.GetProperty("result").GetProperty("value").GetRawText()).IsEqualTo("{}");
        }
        else
        {
            await Assert.That(envelope.TryGetProperty("result", out _)).IsFalse();
            await Assert.That(envelope.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("inconsistent_snapshot");
        }
    }

    private sealed class Source : IFederationReadSource
    {
        public NativeRegistryContext Context { get; init; } = new("test", "https://not-a-wire-origin.test");
        internal NativeRegistryContext? ResultContext { get; init; }
        internal string? SelectedXid { get; init; }
        public JsonElement Capabilities { get; set; }
        public RegistryModel Model { get; set; } = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}
            """));
        internal FederationOperation Operation { get; private set; }
        internal int ReadCalls { get; private set; }
        internal FederationDocument? Document { get; init; }
        internal JsonElement ExternalDocument { get; init; }
        internal FederationLabelSelector? Selector { get; private set; }
        internal FederationErrorCode? ReadError { get; init; }
        internal string? CollectionMetadata { get; init; }
        internal IReadOnlyDictionary<string, FederationMemberOrigin>? Origins { get; init; }
        internal string? MetadataOverride { get; init; }
        internal Action<Source>? ReadStarted { get; init; }

        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            Operation = request.Operation;
            Selector = request.Selector;
            ReadStarted?.Invoke(this);
            if (request.Operation == FederationOperation.Capabilities && Capabilities.ValueKind == JsonValueKind.Object)
            {
                return ValueTask.FromResult(FederationReadResult.FromMetadata(request.Target, Context, Capabilities));
            }
            if (ReadError is { } error)
            {
                return ValueTask.FromException<FederationReadResult>(new FederationException(error, "Fixture read failure."));
            }
            if (request.Operation == FederationOperation.Document && Document is { } document)
            {
                return ValueTask.FromResult(FederationReadResult.FromDocument(SelectedXid ?? request.Target, Context, document));
            }
            if (request.Operation == FederationOperation.Document && ExternalDocument.ValueKind == JsonValueKind.Object)
            {
                return ValueTask.FromResult(FederationReadResult.FromExternalDocument(request.Target, Context, ExternalDocument));
            }
            var metadata = request.Operation != FederationOperation.Model && MetadataOverride is { } json ? RegistryJson.Parse(json)
                : request.Operation == FederationOperation.Model
                ? RegistryJson.Parse("""{"model":{"groups":{"gs":{}}},"modelsource":{"groups":{}}}""")
                : request.Operation == FederationOperation.Collection
                ? RegistryJson.Parse(CollectionMetadata ?? """
                    {"complete":true,"entities":{"r~1":{"self":"#/entities/r~01",
                     "meta":{"self":"#/entities/r~01/meta"},"metaurl":"#/entities/r~01/meta"}}}
                    """)
                : RegistryJson.Parse(request.Operation == FederationOperation.Entity &&
                    RegistryPath.Parse(request.Target).Kind == RegistryPathKind.Resource
                        ? ResourceMetadata : """{"entity":{"self":"#/entity"}}""");
            if (request.Operation == FederationOperation.Collection && Origins is not null)
            {
                return ValueTask.FromResult(FederationReadResult.FromCollection(request.Target, Context, metadata.RootElement, Origins));
            }
            return ValueTask.FromResult(FederationReadResult.FromMetadata(SelectedXid ?? request.Target, ResultContext ?? Context,
                metadata.RootElement));
        }

    }

    [Test]
    [Arguments("model/read/", "{}", "bad_request")]
    [Arguments("model/read/x", "{}", "bad_request")]
    [Arguments("model/delete", "{}", "bad_request")]
    [Arguments("capabilities/update", """{"body":{}}""", "unsupported_operation")]
    public Task MqttDispatchNativeTopicBeforeSupport(string suffix, string arguments, string expected) =>
        CheckDispatchModes(suffix, arguments, expected);

    [Test]
    [Arguments("""{"body":1}""", "bad_request")]
    [Arguments(MqttNativeMutationReplyTests.MqttDispatchFixture.Replacement, "malformed_xid")]
    public Task MqttDispatchDocumentBodyBeforeXid(string arguments, string expected) =>
        CheckDispatchModes("document/replace", arguments, expected);

    private static async Task CheckDispatchModes(string suffix, string arguments, string expected)
    {
        var fixture = new MqttNativeMutationReplyTests.MqttDispatchFixture(false);
        foreach (var route in new MqttVersionDeletion?[] { fixture.Route, null })
        {
            var source = new Source();
            var reply = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send(suffix, arguments, source, route);
            await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(expected);
            await Assert.That(source.ReadCalls).IsEqualTo(0);
        }
        await Assert.That(fixture.Resolutions).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MqttDispatchSourceOnlyModelOptions(bool enabled)
    {
        var source = new Source();
        var reply = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("model/options", "{}", source, modelReads: enabled);
        await Assert.That(source.ReadCalls).IsEqualTo(0);
        if (!enabled)
        {
            await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
            return;
        }
        var operations = reply.GetProperty("result").GetProperty("value").GetProperty("operations");
        await Assert.That(operations.EnumerateArray().Select(item => item.GetString()).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read"])).IsTrue();
    }

    [Test]
    [Arguments("read/unknown/g", "{}", "unknown_group_type")]
    [Arguments("read/gs/g/unknown", "{}", "unknown_resource_type")]
    [Arguments("options/gs/g/unknown/r", "{}", "unknown_resource_type")]
    [Arguments("update/gs/g/unknown/r", """{"body":{"name":"test"}}""", "unknown_resource_type")]
    [Arguments("upsert/unknown/g", """{"body":{}}""", "unknown_group_type")]
    [Arguments("update/gs/g/rs/r", """{"body":{"name":"test"}}""", "unsupported_operation")]
    [Arguments("replace/gs/g/rs/r/versions/v", """{"body":{}}""", "unsupported_operation")]
    public async Task NativeMetadataValidatesModelBeforeCheckingDisabledRoutes(string topic, string arguments, string code)
    {
        var fixture = new MqttNativeMutationReplyTests.MqttDispatchFixture(false);
        foreach (var route in new MqttVersionDeletion?[] { null, fixture.Route })
        {
            var source = new Source();
            var reply = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send(topic, arguments, source, route);
            await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(code)
                .Because(route is null ? "source-backed" : "engine-backed");
            await Assert.That(source.ReadCalls).IsZero();
        }
        await fixture.AssertUnchanged("/gs/g");
    }

    [Test]
    [Arguments("/unknown/g/rs/r", "unknown_group_type")]
    [Arguments("/gs/g/unknown/r", "unknown_resource_type")]
    public async Task MqttDispatchRejectsUnknownDocumentTypesBeforeSourceOnlyFallback(string target, string expected)
    {
        var source = new Source();
        var reply = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("document/options" + target, "{}", source);
        await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(expected);
        await Assert.That(source.ReadCalls).IsZero();
    }

    [Test]
    [Arguments("options", "{}")]
    [Arguments("replace", MqttNativeMutationReplyTests.MqttDispatchFixture.Replacement)]
    [Arguments("upsert", MqttNativeMutationReplyTests.MqttDispatchFixture.Replacement)]
    public async Task MqttDispatchSourceOnlyDocumentFallback(string operation, string arguments)
    {
        var source = new Source();
        var topic = "document/" + operation + "/gs/g";
        var group = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send(topic, arguments, source);
        await Assert.That(group.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
        var metadataOnly = source.Model;
        var documents = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""));
        foreach (var suffix in new[] { "/rs/r", "/rs/r/versions/v" })
        {
            source.Model = metadataOnly;
            var rejected = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send(topic + suffix, arguments, source);
            await Assert.That(rejected.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
            source.Model = documents;
            var unsupported = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send(topic + suffix, arguments, source);
            await Assert.That(unsupported.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo(operation == "upsert" && suffix != "/rs/r" ? "bad_request" : "unsupported_operation");
        }
        await Assert.That(source.ReadCalls).IsEqualTo(0);
    }

    [Test]
    [Arguments("r")]
    [Arguments("rurl")]
    [Arguments("rbase64")]
    [Arguments("contenttype")]
    public async Task MqttDispatchRejectsMisplacedDocumentFieldsBeforeSourceOnlyFallback(string field)
    {
        var source = new Source
        {
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""))
        };
        var response = await MqttNativeMutationReplyTests.MqttDispatchFixture.Send("document/replace/gs/g/rs/r",
            $$$$"""{"body":{"metadata":{"{{{{field}}}}":"a"},"document":{"base64":"YQ=="}}}""", source);
        await Assert.That(response.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
        await Assert.That(source.ReadCalls).IsZero();
    }
}
