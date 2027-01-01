// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttTlsConnectionTests
{
    [Test]
    [Arguments("mqtts://other.example:8883", "request/topic")]
    [Arguments("mqtts://broker.example:8883", "Request/topic")]
    public async Task PublicationBindingCannotSubstituteTheConfiguredBrokerOrTopic(string endpoint, string topic)
    {
        var access = new PublicationRegistryAccess("mqtt", endpoint,
            new Dictionary<string, string> { ["topicbase"] = topic });
        var reader = new MqttRegistryReader(new Uri("mqtts://broker.example:8883"), "request/topic", "reply/topic");
        var model = RegistryModel.Compile(RegistryJson.Parse("{}"));
        var failure = await Assert.That(() => new MqttPublicationReadBinding(access, reader, model)).Throws<FederationException>();
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    [Arguments("trusted")]
    [Arguments("requester")]
    [Arguments("document")]
    [Arguments("document-no-model")]
    [Arguments("document-stale-model")]
    [Arguments("native-page")]
    [Arguments("native-invalid-order")]
    [Arguments("native-empty-page")]
    [Arguments("native-invalid-page-offset")]
    [Arguments("native-options")]
    [Arguments("native-url")]
    [Arguments("native-url-denied")]
    [Arguments("native-navigation")]
    [Arguments("native-navigation-no-model")]
    [Arguments("native-publication-channel")]
    [Arguments("native-publication-document")]
    [Arguments("native-publication-external")]
    [Arguments("native-delete")]
    [Arguments("native-delete-catalog-contradiction")]
    [Arguments("native-delete-stale")]
    [Arguments("native-delete-no-reply")]
    [Arguments("native-write-replace")]
    [Arguments("native-write-update")]
    [Arguments("native-write-doc")]
    [Arguments("native-write-bad-reply")]
    [Arguments("native-write-no-reply")]
    [Arguments("native-write-non200")]
    [Arguments("native-write-stale")]
    [Arguments("native-document-write-bytes")]
    [Arguments("native-document-write-url")]
    [Arguments("native-document-write-malformed")]
    [Arguments("native-document-write-no-reply")]
    [Arguments("native-process-metadata")]
    [Arguments("native-process-projected")]
    [Arguments("native-process-document")]
    [Arguments("native-process-wrong-version")]
    [Arguments("native-process-no-reply")]
    [Arguments("native-resource-replace")]
    [Arguments("native-resource-projected")]
    [Arguments("native-resource-update")]
    [Arguments("native-resource-document")]
    [Arguments("native-resource-delete")]
    [Arguments("native-resource-no-reply")]
    [Arguments("native-resource-meta-replace")]
    [Arguments("native-resource-meta-update")]
    [Arguments("native-container-process")]
    [Arguments("native-container-projected")]
    [Arguments("native-container-wrong-pointer")]
    [Arguments("native-container-extra-member")]
    [Arguments("native-container-group")]
    [Arguments("native-container-wrong-location")]
    [Arguments("native-container-delete-no-reply")]
    [Arguments("native-modelsource-replace")]
    [Arguments("native-modelsource-bad-reply")]
    [Arguments("native-modelsource-no-reply")]
    [Arguments("native-capabilities-replace")]
    [Arguments("native-capabilities-update")]
    [Arguments("serve-denied")]
    [Arguments("deployment-sender")]
    [Arguments("deployment-receiver")]
    [Arguments("deployment-denied")]
    [Arguments("deployment-untrusted")]
    [Arguments("wrong-host")]
    [Arguments("untrusted")]
    public async Task BrokerCertificateAndHostAreVerifiedBeforeMqttConnect(string scenario)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyCertSign, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        if (OperatingSystem.IsWindows())
        {
            // Schannel cannot serve this ephemeral private key. Use the repository's existing Python prerequisite.
            await VerifyWithPythonBrokerAsync(scenario, certificate, key);
            return;
        }
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var broker = RunBrokerAsync();
        try { await VerifyClientAsync(scenario, certificate, port, timeout.Token); }
        finally { await broker; }
        await Assert.That(await broker).IsEqualTo(scenario is not ("wrong-host" or "untrusted" or "deployment-untrusted"));

        async Task<bool> RunBrokerAsync()
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = new SslStream(client.GetStream());
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, timeout.Token);
                var frame = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                if (frame is null) { return false; }
                if (scenario.StartsWith("deployment-", StringComparison.Ordinal))
                {
                    var suffix = scenario == "deployment-receiver" ? "\0\u0008receiver\0\u0002B2"u8 : "\0\u0006sender\0\u0002A1"u8;
                    if (frame[0] != 0x10 || frame[9] != 0xc2 || !frame.AsSpan().EndsWith(suffix))
                    {
                        throw new InvalidDataException("The scripted broker did not receive the expected deployment credentials.");
                    }
                    var denied = scenario == "deployment-denied";
                    await stream.WriteAsync(Convert.FromHexString(denied ? "2003008600" : "2003000000"), timeout.Token);
                    var subscription = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                    if (denied ? subscription is not null : !subscription.AsSpan().SequenceEqual(
                        MqttSubscribePacket.Encode("deployment/topic", 1, 4096, retainAsPublished: true)))
                    {
                        throw new InvalidDataException("The deployment subscription did not follow authentication.");
                    }
                    if (!denied) { await stream.WriteAsync(Convert.FromHexString("900400010001"), timeout.Token); }
                    if (scenario == "deployment-receiver")
                    {
                        var operation = new DeploymentRequest.Limits();
                        var payload = MqttDeploymentRequest.Encode(operation, new(), 1);
                        var (delivery, correlation) = MqttPublishPacket.EncodeDeploymentRequest("deployment/topic",
                            "deployment/reply", 17, 10, payload, 4096);
                        await stream.WriteAsync(delivery, timeout.Token);
                        var deliveryAck = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                        _ = MqttPubAckPacket.Decode(deliveryAck!, 17, 4096, 0);
                        var result = MqttPublishPacket.Decode(
                            (await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token))!, 4096, 0);
                        if (MqttDeploymentReply.Decode(operation, result.Properties, "deployment/reply", correlation, 10,
                            result.Payload.Span, new()) is not HttpsDeploymentReply.Limits)
                        {
                            throw new InvalidDataException("The scripted broker did not receive deployment limits.");
                        }
                        await stream.WriteAsync(MqttPubAckPacket.EncodeSuccess(result.PacketIdentifier!.Value), timeout.Token);
                    }
                    else if (scenario == "deployment-sender")
                    {
                        var delivery = MqttPublishPacket.Decode(
                            (await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token))!, 4096, 0);
                        if (!MqttDeploymentRequest.IsAdmitted(delivery.Properties, "deployment/request", "deployment/topic") ||
                            MqttDeploymentRequest.Decode(delivery.Payload.Span, new(), 1) is not DeploymentRequest.Limits)
                        {
                            throw new InvalidDataException("Expected a deployment limits request.");
                        }
                        await stream.WriteAsync(MqttPubAckPacket.EncodeSuccess(delivery.PacketIdentifier!.Value), timeout.Token);
                        var error = HttpsDeploymentResponse.EncodeMqtt(new HttpsDeploymentReply.Error("policy_denied", null, null, null), new());
                        await stream.WriteAsync(MqttPublishPacket.EncodeDeploymentReply(delivery.Properties,
                            "deployment/request", "deployment/topic", 17, 5, error, 4096), timeout.Token);
                        var ack = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                        _ = MqttPubAckPacket.Decode(ack!, 17, 4096, 0);
                        if (await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token) is not null)
                        {
                            throw new InvalidDataException("The sender dispatched another operation after limits was denied.");
                        }
                    }
                    return true;
                }
                if (scenario is "requester" or "document" or "document-no-model" or "document-stale-model" ||
                    scenario.StartsWith("native-", StringComparison.Ordinal))
                {
                    if (frame[0] != 0x10) { throw new InvalidDataException("Expected CONNECT."); }
                    await stream.WriteAsync(Convert.FromHexString("2003000000"), timeout.Token);
                    var subscription = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                    if (!subscription.AsSpan().SequenceEqual(MqttSubscribePacket.Encode("reply/topic", 1, 4096)))
                    {
                        throw new InvalidDataException("Expected the configured response subscription.");
                    }
                    await stream.WriteAsync(Convert.FromHexString("900400010001"), timeout.Token);
                    var requestFrame = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                    var publish = MqttPublishPacket.Decode(requestFrame!, 4096, 8);
                    if (MqttEnvelope.ValidateRequest(publish.Properties, publish.Properties.Topic) != MqttEnvelopeDisposition.Admitted)
                    {
                        throw new InvalidDataException("Expected a conforming requester envelope.");
                    }
                    var routed = MqttNativeRequest.Decode("request/topic", publish.Properties.Topic, publish.Payload.Span, new());
                    if (scenario.StartsWith("native-navigation", StringComparison.Ordinal) &&
                        (publish.Properties.Topic != "request/topic/document/read/gs/g/rs/r/versions/v%31" ||
                        !publish.Payload.Span.SequenceEqual("{}"u8)))
                    {
                        throw new InvalidDataException("Navigation must publish only empty arguments at the exact authorized topic.");
                    }
                    await stream.WriteAsync(MqttPubAckPacket.EncodeSuccess(publish.PacketIdentifier!.Value), timeout.Token);
                    if (scenario.StartsWith("native-delete", StringComparison.Ordinal))
                    {
                        var deletion = routed;
                        if (deletion.Operation != "delete" || deletion.Body.ValueKind != JsonValueKind.Undefined ||
                            deletion.Flags.GetProperty("epoch").GetRawText() != "18446744073709551616" ||
                            scenario == "native-delete-stale" &&
                                deletion.Flags.GetProperty("specversion").GetString() != "1.0-rc4")
                        {
                            throw new InvalidDataException("Expected an exact native delete epoch without a body.");
                        }
                        if (scenario == "native-delete-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-write", StringComparison.Ordinal))
                    {
                        var mutation = routed;
                        var correctFlags = scenario == "native-write-doc"
                            ? mutation.Flags.ValueKind == JsonValueKind.Object &&
                                mutation.Flags.EnumerateObject().Count() == 1 &&
                                mutation.Flags.TryGetProperty("doc", out var doc) && doc.ValueKind == JsonValueKind.True
                            : mutation.Flags.ValueKind == JsonValueKind.Undefined;
                        if (mutation.Operation != (scenario == "native-write-replace" ? "replace" : "update") ||
                            mutation.AuthoredTarget != "/gs/g/rs/r/versions/v1" ||
                            mutation.Body.GetProperty("epoch").GetInt32() != 3 ||
                            !correctFlags)
                        {
                            throw new InvalidDataException("Expected the native Version metadata body and its epoch.");
                        }
                        if (scenario == "native-write-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-document-write", StringComparison.Ordinal))
                    {
                        var mutation = routed;
                        var document = mutation.Body.GetProperty("document");
                        if (mutation.Operation != "replace" || !mutation.DocumentView ||
                            mutation.AuthoredTarget != "/gs/g/rs/r/versions/v1" ||
                            mutation.Body.GetProperty("metadata").GetProperty("epoch").GetInt32() != 3 ||
                            (scenario == "native-document-write-url"
                                ? document.GetProperty("url").GetString() != "https://documents.example/%7easset" ||
                                    !mutation.Flags.GetProperty("doc").GetBoolean()
                                : document.GetProperty("base64").GetString() != "/wAK"))
                        {
                            throw new InvalidDataException("Expected the native Document replace wrapper and metadata epoch.");
                        }
                        if (scenario == "native-document-write-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-process", StringComparison.Ordinal))
                    {
                        var mutation = routed;
                        var documentView = scenario == "native-process-document";
                        var projected = scenario == "native-process-projected";
                        var metadata = documentView ? mutation.Body.GetProperty("metadata") : mutation.Body;
                        if (mutation.Operation != "upsert" || mutation.AuthoredTarget != "/gs/g/rs/r" ||
                            mutation.DocumentView != documentView || metadata.GetProperty("name").GetString() != "process" ||
                            (documentView ? metadata.GetProperty("versionid").GetString() != "v1" ||
                                mutation.Body.GetProperty("document").GetProperty("base64").GetString() != "/wAK"
                                : metadata.TryGetProperty("versionid", out _) != (projected || scenario == "native-process-wrong-version")) ||
                            ((projected || documentView) && (!mutation.Flags.GetProperty("doc").GetBoolean() ||
                                mutation.Flags.GetProperty("setdefaultversionid").GetString() != "request")))
                        {
                            throw new InvalidDataException("Expected Resource process with its supplied Version metadata.");
                        }
                        if (scenario == "native-process-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-resource", StringComparison.Ordinal))
                    {
                        var mutation = routed;
                        var operation = scenario switch
                        {
                            "native-resource-delete" or "native-resource-no-reply" => "delete",
                            "native-resource-update" or "native-resource-meta-update" => "update",
                            _ => "replace"
                        };
                        var target = scenario.StartsWith("native-resource-meta", StringComparison.Ordinal) ? "/gs/g/rs/r/meta" : "/gs/g/rs/r";
                        if (mutation.AuthoredTarget != target || mutation.Operation != operation ||
                            mutation.DocumentView != (scenario == "native-resource-document") ||
                            scenario == "native-resource-projected" && !mutation.Flags.GetProperty("doc").GetBoolean() ||
                            scenario == "native-resource-delete" &&
                                mutation.Flags.GetProperty("ignore")[0].GetString() != "epoch" ||
                            (operation == "delete" ? mutation.Flags.GetProperty("epoch").GetInt32() != 3
                                : mutation.DocumentView ? mutation.Body.GetProperty("document").GetProperty("base64").GetString() != "/wAK"
                                    : mutation.Body.GetProperty("name").GetString() != "resource"))
                        {
                            throw new InvalidDataException("Expected Resource mutation with the supplied body or epoch.");
                        }
                        if (scenario == "native-resource-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-container", StringComparison.Ordinal))
                    {
                        var expected = MqttNativeRequest.Encode("request/topic", ContainerRequest(scenario), new());
                        if (publish.Properties.Topic != expected.Topic || !publish.Payload.Span.SequenceEqual(expected.Payload))
                        {
                            throw new InvalidDataException("Expected the exact native container mutation.");
                        }
                        if (scenario == "native-container-delete-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-modelsource", StringComparison.Ordinal))
                    {
                        var mutation = routed;
                        if (mutation is not { Operation: "replace", Surface: "modelsource", AuthoredTarget: "/" } ||
                            !mutation.Body.GetProperty("groups").TryGetProperty("entries", out _) ||
                            scenario == "native-modelsource-replace" &&
                                mutation.Flags.GetProperty("specversion").GetString() != "1.0-rc4")
                        {
                            throw new InvalidDataException("Expected a native model source replacement.");
                        }
                        if (scenario == "native-modelsource-no-reply") { return true; }
                    }
                    if (scenario.StartsWith("native-capabilities", StringComparison.Ordinal))
                    {
                        var mutation = routed;
                        if (mutation is not { Surface: "capabilities", AuthoredTarget: "/" } ||
                            mutation.Operation != (scenario == "native-capabilities-replace" ? "replace" : "update") ||
                            mutation.Body.GetProperty("flags")[0].GetString() != "doc" ||
                            scenario == "native-capabilities-update" &&
                                mutation.Flags.GetProperty("specversion").GetString() != "1.0-rc4")
                        {
                            throw new InvalidDataException("Expected a native capability mutation.");
                        }
                    }
                    await stream.WriteAsync(MqttPublishPacket.EncodeReply(publish.Properties, 42, 5,
                        scenario == "native-write-non200" ? "500" : "200",
                        ReplyFor(scenario), 4096),
                        timeout.Token);
                    return (await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token)).AsSpan()
                        .SequenceEqual(MqttPubAckPacket.EncodeSuccess(42));
                }
                if (frame.AsSpan().SequenceEqual(MqttConnectHandshake.Encode("xreg1", 30, 4096)))
                {
                    await stream.WriteAsync(Convert.FromHexString("2003000000"), timeout.Token);
                    var subscription = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                    if (!subscription.AsSpan().SequenceEqual(MqttSubscribePacket.Encode("request/topic", 1, 4096,
                        serveRegistry: scenario == "serve-denied")))
                    {
                        throw new InvalidDataException("The scripted broker did not receive the exact subscription.");
                    }
                    await stream.WriteAsync(Convert.FromHexString("900400010001"), timeout.Token);
                    if (scenario == "serve-denied")
                    {
                        await stream.WriteAsync(DeniedDelivery(), timeout.Token);
                        return (await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token)).AsSpan()
                            .SequenceEqual(MqttPubAckPacket.EncodeSuccess(42)) &&
                            await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token) is null;
                    }
                    var ping = await MqttPacketStream.ReadAsync(stream, 4096, timeout.Token);
                    if (!ping.AsSpan().SequenceEqual(Convert.FromHexString("C000")))
                    {
                        throw new InvalidDataException("The scripted broker did not receive PINGREQ.");
                    }
                    await stream.WriteAsync(Convert.FromHexString("D000"), timeout.Token);
                    return true;
                }
                throw new InvalidDataException("The scripted broker did not receive CONNECT.");
            }
            catch (Exception exception) when (scenario is "wrong-host" or "untrusted" or "deployment-untrusted" &&
                exception is AuthenticationException or IOException)
            {
                return false;
            }
        }
    }

    private static async Task VerifyWithPythonBrokerAsync(string scenario, X509Certificate2 certificate, RSA key)
    {
        var directory = Directory.CreateTempSubdirectory("xregistry-mqtt-tls-");
        try
        {
            var certificatePath = Path.Combine(directory.FullName, "certificate.pem");
            var keyPath = Path.Combine(directory.FullName, "key.pem");
            await File.WriteAllTextAsync(certificatePath, certificate.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, key.ExportPkcs8PrivateKeyPem());
            var start = new ProcessStartInfo("python") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in new[] { "-u", "-c", PythonBroker, certificatePath, keyPath, scenario,
                scenario == "serve-denied" ? Convert.ToHexString(DeniedDelivery()) : "" })
            {
                start.ArgumentList.Add(argument);
            }
            using var broker = Process.Start(start) ?? throw new InvalidOperationException("The scripted MQTT TLS broker did not start.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var port = int.Parse((await broker.StandardOutput.ReadLineAsync(timeout.Token))!, CultureInfo.InvariantCulture);
                await VerifyClientAsync(scenario, certificate, port, timeout.Token);
                await Assert.That(await broker.StandardOutput.ReadLineAsync(timeout.Token))
                    .IsEqualTo(scenario is "wrong-host" or "untrusted" or "deployment-untrusted" ? "no-connect" : "connect");
            }
            finally { await broker.WaitForExitAsync(); }
            await Assert.That(broker.ExitCode).IsEqualTo(0);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task VerifyClientAsync(string scenario, X509Certificate2 certificate, int port, CancellationToken token)
    {
        var host = scenario == "wrong-host" ? "127.0.0.1" : "localhost";
        var endpoint = new Uri($"mqtts://{host}:{port}");
        if (scenario.StartsWith("deployment-", StringComparison.Ordinal))
        {
            var credentials = scenario == "deployment-receiver"
                ? new MqttConnectCredentials("receiver", "B2"u8.ToArray())
                : new MqttConnectCredentials("sender", "A1"u8.ToArray());
            ValueTask<(Stream Connection, MqttShortReadSession Session)> Open() =>
                MqttShortReadSession.OpenAuthenticatedDeploymentAsync(endpoint, "xreg1", "deployment/topic",
                    credentials, TimeSpan.FromSeconds(10), scenario == "deployment-untrusted" ? null : certificate, 4096, 30, token);
            if (scenario == "deployment-untrusted")
            {
                _ = await Assert.That(async () => await Open()).Throws<AuthenticationException>();
            }
            else if (scenario == "deployment-denied")
            {
                var failure = await Assert.That(async () => await Open()).Throws<FederationException>();
                await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            }
            else if (scenario == "deployment-receiver")
            {
                await VerifyDeploymentHostAsync(endpoint, certificate, token);
            }
            else
            {
                await VerifyDeploymentSenderAsync(endpoint, certificate, token);
            }
        }
        else if (scenario == "serve-denied")
        {
            var source = new NoReadSource();
            string? observedTopic = null;
            await using var serving = await MqttRegistryReadHost.OpenAsync(endpoint, "xreg1", "request/topic", source,
                (topic, _) =>
                {
                    observedTopic = topic;
                    return ValueTask.FromResult(false);
                }, _ => throw new InvalidOperationException("Denied requests must not label a source."),
                certificate, maxPacketBytes: 4096, cancellationToken: token);
            var outcome = await serving.ProcessNextAsync(5, token);
            await Assert.That(observedTopic).IsEqualTo("denied/topic");
            await Assert.That(outcome.Acknowledged).IsTrue();
            await Assert.That(outcome.Replied).IsFalse();
        }
        else if (scenario.StartsWith("native-delete", StringComparison.Ordinal))
        {
            var catalog = CatalogDescription.Parse(
                """{"federationprofiles":[{"binding":"http","endpoint":"https://target.example/"}]}"""u8.ToArray(),
                cancellationToken: token);
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096)
            {
                CatalogOriginExpectation = scenario == "native-delete-catalog-contradiction"
                    ? (_, _) => MqttCatalogOriginExpectation.ForCatalog("/categories/public/registries/schemas/versions/v1",
                        catalog.Select(new(["http"]))) : null
            };
            const string xid = "/gs/g/rs/r/versions/v1";
            var target = RegistryPath.Parse(xid);
            ValueTask<MqttVersionDeletionOutcome> Delete() => scenario == "native-delete-stale"
                ? reader.DeleteVersionWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"delete","target":"/gs/g/rs/r/versions/v1","flags":{"epoch":18446744073709551616,"specversion":"1.0-rc4"}}
                    """), certificate, token)
                : reader.DeleteVersionAsync(target, (BigInteger)ulong.MaxValue + 1, certificate, token);
            if (scenario is "native-delete-no-reply" or "native-delete-catalog-contradiction")
            {
                var unknown = await Assert.That(async () => await Delete()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.ToXid()).IsEqualTo(xid);
                if (scenario == "native-delete-catalog-contradiction")
                {
                    await Assert.That((unknown.InnerException as FederationException)?.Code)
                        .IsEqualTo(FederationErrorCode.InconsistentSnapshot);
                }
            }
            else
            {
                var deletion = await Delete();
                await Assert.That(deletion.Status).IsEqualTo("200");
                await Assert.That(deletion.ConfirmedDeleted).IsEqualTo(scenario == "native-delete");
                if (scenario == "native-delete-stale")
                {
                    await Assert.That(deletion.Error.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
                }
            }
        }
        else if (scenario.StartsWith("native-write", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            const string xid = "/gs/g/rs/r/versions/v1";
            var target = RegistryPath.Parse(xid);
            var body = RegistryJson.Parse("""{"epoch":3,"name":"updated"}""");
            ValueTask<MqttVersionMetadataMutationOutcome> Write() => scenario switch
            {
                "native-write-replace" => reader.ReplaceVersionMetadataAsync(target, body, certificate, token),
                "native-write-doc" => reader.MutateVersionMetadataAsync(RegistryJson.Parse("""
                    {"operation":"update","target":"/gs/g/rs/r/versions/v1","flags":{"doc":true},"body":{"epoch":3,"name":"updated"}}
                    """), certificate, token),
                _ => reader.UpdateVersionMetadataAsync(target, body, certificate, token)
            };
            if (scenario is "native-write-no-reply" or "native-write-bad-reply")
            {
                var unknown = await Assert.That(async () => await Write()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.ToXid()).IsEqualTo(xid);
            }
            else
            {
                var outcome = await Write();
                await Assert.That(outcome.Status).IsEqualTo(scenario == "native-write-non200" ? "500" : "200");
                if (scenario == "native-write-non200")
                {
                    await Assert.That(outcome.Result.ValueKind).IsEqualTo(JsonValueKind.Undefined);
                    await Assert.That(outcome.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
                }
                else if (scenario == "native-write-stale")
                {
                    await Assert.That(outcome.Error.GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
                }
                else
                {
                    await Assert.That(outcome.Result.GetProperty("value").GetProperty("xid").GetString()).IsEqualTo(xid);
                    if (scenario == "native-write-doc")
                    {
                        await Assert.That(outcome.Result.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
                    }
                    await Assert.That(outcome.Result.TryGetProperty("contentlocation", out _))
                        .IsEqualTo(scenario == "native-write-replace");
                }
            }
        }
        else if (scenario.StartsWith("native-document-write", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            const string xid = "/gs/g/rs/r/versions/v1";
            var target = RegistryPath.Parse(xid);
            var url = scenario == "native-document-write-url";
            var document = RegistryJson.Parse(url ? """{"url":"https://documents.example/%7easset","contenttype":"text/plain"}""" :
                """{"base64":"/wAK","contenttype":"application/octet-stream"}""");
            var metadata = RegistryJson.Parse("""{"epoch":3}""");
            ValueTask<MqttVersionDocumentMutationOutcome> Write() => url
                ? reader.ReplaceVersionDocumentWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"replace","target":"/gs/g/rs/r/versions/v1","view":"document","flags":{"doc":true},"body":{"document":{"url":"https://documents.example/%7easset","contenttype":"text/plain"},"metadata":{"epoch":3}}}
                    """), certificate, token)
                : reader.ReplaceVersionDocumentAsync(target, document, metadata, certificate, token);
            if (scenario is "native-document-write-no-reply" or "native-document-write-malformed")
            {
                var unknown = await Assert.That(async () => await Write()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.ToXid()).IsEqualTo(xid);
            }
            else
            {
                var outcome = await Write();
                await Assert.That(outcome.Status).IsEqualTo("200");
                var value = outcome.Result.GetProperty("value");
                await Assert.That(value.GetProperty("metadata").GetProperty("xid").GetString()).IsEqualTo(xid);
                if (url)
                {
                    await Assert.That(outcome.Document).IsNull();
                    await Assert.That(value.GetProperty("metadata").GetProperty("self").GetString()).IsEqualTo("#");
                    await Assert.That(value.GetProperty("document").GetProperty("url").GetString())
                        .IsEqualTo("https://documents.example/%7easset");
                    await Assert.That(outcome.Result.TryGetProperty("location", out _)).IsFalse();
                    await Assert.That(outcome.Result.TryGetProperty("contentlocation", out _)).IsTrue();
                }
                else
                {
                    await Assert.That(Convert.ToBase64String(outcome.Document!.ExactBytes)).IsEqualTo("/wAK");
                }
            }
        }
        else if (scenario.StartsWith("native-process", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            const string xid = "/gs/g/rs/r";
            var target = RegistryPath.Parse(xid);
            var doc = scenario == "native-process-document";
            var metadata = RegistryJson.Parse(doc || scenario == "native-process-wrong-version"
                ? """{"name":"process","versionid":"v1"}""" : """{"name":"process"}""");
            ValueTask<MqttResourceUpsertOutcome> Process() => scenario switch
            {
                "native-process-document" => reader.UpsertResourceDocumentWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"upsert","target":"/gs/g/rs/r","view":"document","flags":{"doc":true,"setdefaultversionid":"request"},"body":{"document":{"base64":"/wAK"},"metadata":{"name":"process","versionid":"v1"}}}
                    """), certificate, token),
                "native-process-projected" => reader.UpsertResourceMetadataWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"upsert","target":"/gs/g/rs/r","flags":{"doc":true,"setdefaultversionid":"request"},"body":{"name":"process","versionid":"v1"}}
                    """), certificate, token),
                _ => reader.UpsertResourceMetadataAsync(target, metadata, certificate, token)
            };
            if (scenario is "native-process-no-reply" or "native-process-wrong-version")
            {
                var unknown = await Assert.That(async () => await Process()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.ToXid()).IsEqualTo(xid);
            }
            else
            {
                var outcome = await Process();
                await Assert.That(outcome.Status).IsEqualTo("200");
                var value = outcome.Result.GetProperty("value");
                var returned = doc ? value.GetProperty("metadata") : value;
                await Assert.That(returned.GetProperty("versionid").GetString()).IsEqualTo("v1");
                await Assert.That(outcome.Result.TryGetProperty("location", out _)).IsEqualTo(!doc);
                await Assert.That(outcome.Result.TryGetProperty("contentlocation", out _)).IsEqualTo(!doc);
                if (doc || scenario == "native-process-projected")
                {
                    await Assert.That(returned.GetProperty("self").GetString()).IsEqualTo("#");
                }
                if (doc)
                {
                    await Assert.That(Convert.ToBase64String(outcome.Document!.ExactBytes)).IsEqualTo("/wAK");
                }
            }
        }
        else if (scenario.StartsWith("native-resource", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            var xid = scenario.StartsWith("native-resource-meta", StringComparison.Ordinal) ? "/gs/g/rs/r/meta" : "/gs/g/rs/r";
            var target = RegistryPath.Parse(xid);
            var metadata = RegistryJson.Parse("""{"name":"resource"}""");
            ValueTask<MqttResourceMutationOutcome> Mutate() => scenario switch
            {
                "native-resource-delete" => reader.DeleteResourceWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"delete","target":"/gs/g/rs/r","flags":{"epoch":3,"ignore":["epoch"]}}
                    """), certificate, token),
                "native-resource-no-reply" => reader.DeleteResourceAsync(target, 3, certificate, token),
                "native-resource-update" => reader.UpdateResourceMetadataAsync(target, metadata, certificate, token),
                "native-resource-projected" => reader.MutateResourceMetadataAsync(RegistryJson.Parse("""
                    {"operation":"replace","target":"/gs/g/rs/r","flags":{"doc":true},"body":{"name":"resource"}}
                    """), certificate, token),
                "native-resource-meta-replace" => reader.ReplaceResourceMetaAsync(target, metadata, certificate, token),
                "native-resource-meta-update" => reader.UpdateResourceMetaAsync(target, metadata, certificate, token),
                "native-resource-document" => reader.ReplaceResourceDocumentWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"replace","target":"/gs/g/rs/r","view":"document","flags":{"doc":true},"body":{"document":{"base64":"/wAK"},"metadata":{"name":"resource"}}}
                    """), certificate, token),
                _ => reader.ReplaceResourceMetadataAsync(target, metadata, certificate, token)
            };
            if (scenario == "native-resource-no-reply")
            {
                var unknown = await Assert.That(async () => await Mutate()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.ToXid()).IsEqualTo(xid);
            }
            else
            {
                var outcome = await Mutate();
                await Assert.That(outcome.Status).IsEqualTo("200");
                var value = outcome.Result.GetProperty("value");
                if (scenario == "native-resource-delete")
                {
                    await Assert.That(value.ValueKind).IsEqualTo(JsonValueKind.Null);
                }
                else
                {
                    var documentView = scenario == "native-resource-document";
                    await Assert.That((documentView ? value.GetProperty("metadata") : value).GetProperty("xid").GetString())
                        .IsEqualTo(xid);
                    await Assert.That(outcome.Result.TryGetProperty("location", out _))
                        .IsEqualTo(scenario is "native-resource-replace" or "native-resource-meta-replace" or "native-resource-projected");
                    if (scenario == "native-resource-projected")
                    {
                        await Assert.That(value.GetProperty("self").GetString()).IsEqualTo("#");
                        await Assert.That(MqttNavigationAddress.Parse(outcome.Result.GetProperty("location").GetString()!)
                            .Read.AuthoredTarget).IsEqualTo(xid);
                    }
                    if (documentView)
                    {
                        await Assert.That(value.GetProperty("metadata").GetProperty("self").GetString()).IsEqualTo("#");
                        await Assert.That(Convert.ToBase64String(outcome.Document!.ExactBytes)).IsEqualTo("/wAK");
                    }
                }
            }
        }
        else if (scenario.StartsWith("native-container", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            var request = RegistryJson.Parse(ContainerRequest(scenario));
            ValueTask<MqttContainerMutationOutcome> Mutate() => reader.MutateContainerAsync(request, certificate, token);
            if (scenario is "native-container-extra-member" or "native-container-delete-no-reply" or
                "native-container-wrong-pointer" or "native-container-wrong-location")
            {
                var unknown = await Assert.That(async () => await Mutate()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.EscapedPath)
                    .IsEqualTo(scenario == "native-container-wrong-location" ? "/gs/a" : "/gs");
            }
            else
            {
                var outcome = await Mutate();
                await Assert.That(outcome.Status).IsEqualTo("200");
                if (scenario == "native-container-group")
                {
                    await Assert.That(outcome.Result.GetProperty("value").GetProperty("rs").EnumerateObject().Any()).IsFalse();
                    await Assert.That(MqttNavigationAddress.Parse(outcome.Result.GetProperty("location").GetString()!)
                        .Read.AuthoredTarget).IsEqualTo("/gs/a");
                }
                else
                {
                    var member = outcome.Result.GetProperty("value").GetProperty("a");
                    await Assert.That(member.GetProperty("xid").GetString()).IsEqualTo("/gs/a");
                    if (scenario == "native-container-projected")
                    {
                        await Assert.That(member.GetProperty("self").GetString()).IsEqualTo("#/a");
                    }
                }
            }
        }
        else if (scenario.StartsWith("native-modelsource", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            var source = RegistryJson.Parse("""{"groups":{"entries":{"singular":"entry"}}}""");
            ValueTask<MqttRegistryServiceMutationOutcome> Replace() => scenario == "native-modelsource-replace"
                ? reader.MutateRegistryServiceWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"replace","target":"/","surface":"modelsource","flags":{"specversion":"1.0-rc4"},"body":{"groups":{"entries":{"singular":"entry"}}}}
                    """), certificate, token)
                : reader.ReplaceModelSourceAsync(source, certificate, token);
            if (scenario == "native-modelsource-replace")
            {
                var outcome = await Replace();
                await Assert.That(outcome.Status).IsEqualTo("200");
                await Assert.That(outcome.Result.GetProperty("value").GetRawText()).IsEqualTo(source.RootElement.GetRawText());
            }
            else
            {
                var unknown = await Assert.That(async () => await Replace()).Throws<MqttMutationOutcomeUnknownException>();
                await Assert.That(unknown!.Target.EscapedPath).IsEqualTo("/");
            }
        }
        else if (scenario.StartsWith("native-capabilities", StringComparison.Ordinal))
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            var capabilities = RegistryJson.Parse("""{"flags":["doc"]}""");
            var outcome = scenario == "native-capabilities-replace"
                ? await reader.ReplaceCapabilitiesAsync(capabilities, certificate, token)
                : await reader.MutateRegistryServiceWithFlagsAsync(RegistryJson.Parse("""
                    {"operation":"update","target":"/","surface":"capabilities","flags":{"specversion":"1.0-rc4"},"body":{"flags":["doc"]}}
                    """), certificate, token);
            await Assert.That(outcome.Status).IsEqualTo("200");
            await Assert.That(outcome.Result.GetProperty("value").GetProperty("flags")[0].GetString()).IsEqualTo("doc");
        }
        else if (scenario.StartsWith("native-publication-", StringComparison.Ordinal))
        {
            var model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"publications":{"singular":"publication","resources":{
                    "channels":{"singular":"channel","hasdocument":false},
                    "objects":{"singular":"object","hasdocument":true}}}}}
                """));
            var access = new PublicationRegistryAccess("mqtt", endpoint.OriginalString,
                new Dictionary<string, string> { ["topicbase"] = "request/topic" });
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            await using var binding = new MqttPublicationReadBinding(access, reader, model, certificate);
            if (scenario == "native-publication-channel")
            {
                var meta = await binding.ReadChannelMetadataAsync("/publications/team/channels/stable", token);
                await Assert.That(meta.Scope).IsEqualTo("urn:example:release");
                await Assert.That(meta.Epoch).IsEqualTo(new BigInteger(7));
                await Assert.That(meta.Head.Reference.Version).IsEqualTo("/publications/team/objects/item/versions/v1");
            }
            else if (scenario == "native-publication-document")
            {
                await using var stream = await binding.OpenVersionDocumentAsync("/publications/team/objects/item/versions/v1", token);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, token);
                await Assert.That(Convert.ToHexString(buffer.ToArray())).IsEqualTo("00FF");
            }
            else
            {
                var failure = await Assert.That(async () =>
                    await binding.OpenVersionDocumentAsync("/publications/team/objects/item/versions/v1", token)).Throws<FederationException>();
                await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            }
        }
        else if (scenario is "native-options" or "native-url" or "native-url-denied" or
            "native-navigation" or "native-navigation-no-model")
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096)
            {
                AuthorizeDocumentLocator = (path, url) => scenario != "native-url-denied" &&
                    path.VersionId?.Value == "v1" && url == "https://external.example.test/data"
            };
            var request = RegistryJson.Parse(scenario == "native-options"
                ? """{"operation":"options","target":"/","surface":"model"}"""
                : """{"operation":"read","target":"/gs/g/rs/r/versions/v1","view":"document"}""");
            var model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}
                """));
            ValueTask<MqttRegistryReadOutcome> ReadNative() => scenario.StartsWith("native-navigation", StringComparison.Ordinal)
                ? MqttRegistryReader.ReadNavigationAsync(endpoint.OriginalString + "/request/topic/document/read/gs/g/rs/r/versions/v%2531",
                    [new MqttRegistryReader(endpoint, "other/topic", "other/reply"), reader],
                    scenario == "native-navigation-no-model" ? null : model, certificate, token)
                : reader.ReadNativeAsync(request, model, certificate, token);
            if (scenario is "native-url-denied" or "native-navigation-no-model")
            {
                var failure = await Assert.That(async () => await ReadNative()).Throws<FederationException>();
                await Assert.That(failure!.Code).IsEqualTo(scenario == "native-url-denied"
                    ? FederationErrorCode.PolicyDenied : FederationErrorCode.UnsupportedOperation);
                return;
            }
            var result = await ReadNative();
            await Assert.That(result.Status).IsEqualTo("200");
            await Assert.That(result.Document).IsNull();
            var value = result.Result.GetProperty("value");
            if (scenario == "native-options")
            {
                await Assert.That(value.GetProperty("operations")[0].GetString()).IsEqualTo("read");
            }
            else
            {
                await Assert.That(value.GetProperty("document").GetProperty("url").GetString())
                    .IsEqualTo("https://external.example.test/data");
            }
        }
        else if (scenario is "native-page" or "native-invalid-order" or "native-empty-page" or "native-invalid-page-offset")
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            var request = RegistryJson.Parse("""{"operation":"read","target":"/gs/g/rs","page":{"limit":2}}""");
            if (scenario == "native-page")
            {
                var result = await reader.ReadNativeCollectionAsync(request, trustRoot: certificate, cancellationToken: token);
                await Assert.That(result.Result.GetProperty("order")[0].GetString()).IsEqualTo("b");
                await Assert.That(result.Result.GetProperty("page").GetProperty("links")[0].GetProperty("cursor").GetString())
                    .IsEqualTo("opaque");
            }
            else if (scenario == "native-empty-page")
            {
                var outcome = await reader.ReadNativeCollectionAsync(request, trustRoot: certificate, cancellationToken: token);
                await Assert.That(outcome.Result.GetProperty("order").GetArrayLength()).IsEqualTo(0);
                var next = outcome.Result.GetProperty("page").GetProperty("links")[0];
                await Assert.That(next.GetProperty("cursor").GetString()).IsEqualTo("opaque");
                await Assert.That(next.GetProperty("offset").GetUInt64()).IsEqualTo(0UL);
            }
            else
            {
                var failure = await Assert.That(async () =>
                    await reader.ReadNativeCollectionAsync(request, trustRoot: certificate, cancellationToken: token))
                    .Throws<RegistryException>();
                await Assert.That(failure!.Diagnostic.Code).IsEqualTo("invalid_package");
                await Assert.That(failure.Message).Contains(scenario == "native-invalid-order" ?
                    "order must list every returned member once" : "outside the advertised record set");
            }
        }
        else if (scenario is "document" or "document-no-model" or "document-stale-model")
        {
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096);
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v1");
            var model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""));
            var verificationCalls = 0;
            ValueTask<MqttRegistryReadOutcome> Read() => reader.ReadDocumentAsync(target, (path, result, _) =>
            {
                if (path.ToXid() != target.ToXid() ||
                    result.GetProperty("origin").GetProperty("selectedxid").GetString() != target.ToXid())
                {
                    throw new InvalidDataException("Model verification did not receive the selected reply.");
                }
                verificationCalls++;
                if (scenario == "document-stale-model")
                {
                    var origin = result.GetProperty("origin");
                    return ValueTask.FromResult(origin.GetProperty("source").GetString() == "local" &&
                        origin.GetProperty("revision").GetString() == "model-capture-v1" ? model : null);
                }
                return ValueTask.FromResult<RegistryModel?>(scenario == "document" ? model : null);
            }, certificate, token);
            if (scenario == "document")
            {
                var outcome = await Read();
                await Assert.That(Convert.ToHexString(outcome.Document!.CopyBytes())).IsEqualTo("00FF");
                await Assert.That(outcome.Document.ContentType).IsEqualTo("application/octet-stream");
            }
            else
            {
                var rejection = await Assert.That(async () => await Read()).Throws<FederationException>();
                await Assert.That(rejection!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
            }
            await Assert.That(verificationCalls).IsEqualTo(1);
        }
        else if (scenario == "requester")
        {
            var checkedOrigins = new List<(string Target, string? Member)>();
            var reader = new MqttRegistryReader(endpoint, "request/topic", "reply/topic", TimeSpan.FromSeconds(10),
                maxPacketBytes: 4096)
            {
                CatalogOriginExpectation = (path, member) =>
                {
                    checkedOrigins.Add((path.ToXid(), member));
                    return MqttCatalogOriginExpectation.NoCatalog;
                }
            };
            var outcome = await reader.ReadAsync(RegistryJson.Parse("""{"operation":"entity","target":"/gs/g"}"""),
                certificate, token);
            await Assert.That(outcome.Status).IsEqualTo("200");
            await Assert.That(outcome.Result.GetProperty("value").GetProperty("name").GetString()).IsEqualTo("selected");
            await Assert.That(checkedOrigins.SequenceEqual([("/gs/g", null)])).IsTrue();
        }
        else if (scenario == "trusted")
        {
            await using var connection = await MqttTlsConnection.ConnectAsync(endpoint, TimeSpan.FromSeconds(10), certificate, token);
            var session = await MqttShortReadSession.OpenAsync(connection, "xreg1", "request/topic", 30, 4096,
                4096, 16, token);
            await Assert.That(session.Limits.MaximumPacketBytes).IsEqualTo(4096U);
            await session.PingAsync(token);
        }
        else
        {
            await Assert.That(async () => await MqttTlsConnection.ConnectAsync(endpoint, TimeSpan.FromSeconds(10),
                scenario == "untrusted" ? null : certificate, token)).Throws<AuthenticationException>();
        }
    }

    private static async Task VerifyDeploymentSenderAsync(Uri endpoint, X509Certificate2 certificate, CancellationToken token)
    {
        var journal = Directory.CreateTempSubdirectory("xregistry-mqtt-public-sender-");
        try
        {
            var options = new MqttDeploymentSenderConnection(endpoint, "xreg1", "deployment/request", "deployment/topic", "sender")
            {
                MaxPacketBytes = 4096,
                Timeout = TimeSpan.FromSeconds(10),
                TrustRoot = certificate
            };
            using var sender = await MqttDeploymentSender.OpenAsync(options, "A1"u8.ToArray(), journal.FullName, "grant",
                static (_, left, right) => left.GetRawText() == right.GetRawText(), token);
            var source = RegistryPath.Parse("/gs/g/rs/r/versions/source");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/destination");
            var mapping = HttpsDeploymentMapping.FromCapturedVersion("mapping", source, target,
                new Dictionary<string, JsonElement>(), null, null, _ => ValueTask.FromResult(true));
            var result = await sender.RunAsync([mapping], token);
            await Assert.That(result.LimitsRejectionCode).IsEqualTo("policy_denied");
            await Assert.That(result.Items.Count).IsEqualTo(0);
        }
        finally
        {
            journal.Delete(recursive: true);
        }
    }

    private static async Task VerifyDeploymentHostAsync(Uri endpoint, X509Certificate2 certificate, CancellationToken token)
    {
        var staging = Directory.CreateTempSubdirectory("xregistry-mqtt-public-host-");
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
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(caller), token);
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "xreg-deploy/1:test",
                StagingDirectory = staging.FullName
            });
            var grant = await MqttDeploymentReceiverHost.ProvisionGrantAsync(receiver, endpoint, "deployment/topic",
                "deployment/reply", new("deployer", group, "rs", ["r"], []), token);
            var options = new MqttDeploymentReceiverConnection(endpoint, "xreg1", "deployment/topic", "receiver")
            {
                MaxPacketBytes = 4096,
                Timeout = TimeSpan.FromSeconds(10),
                TrustRoot = certificate
            };
            ValueTask<MqttDeploymentReceiverHost> Open(HttpsDeploymentGrantHandle handle) =>
                MqttDeploymentReceiverHost.OpenAsync(receiver, options, handle, "B2"u8.ToArray(),
                    _ => ValueTask.FromResult<ClaimsPrincipal?>(caller), token);
            var denied = await Assert.That(async () => await Open(grant with { Generation = "wrong" })).Throws<FederationException>();
            await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await using var host = await Open(grant);
            var outcome = await host.ProcessNextAsync(token);
            await Assert.That(outcome).IsEqualTo((true, true));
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

    private static ReadOnlySpan<byte> ContainerRequest(string scenario) => scenario switch
    {
        "native-container-group" or "native-container-wrong-location" =>
            """{"operation":"replace","target":"/gs/a","flags":{"collections":true},"body":{"name":"first"}}"""u8,
        "native-container-delete-no-reply" => """{"operation":"delete","target":"/gs","body":{"a":{"epoch":3}}}"""u8,
        "native-container-projected" or "native-container-wrong-pointer" =>
            """{"operation":"upsert","target":"/gs","flags":{"doc":true},"body":{"a":{"name":"first"}}}"""u8,
        _ => """{"operation":"upsert","target":"/gs","body":{"a":{"name":"first"}}}"""u8
    };

    private static ReadOnlySpan<byte> ReplyFor(string scenario) => scenario switch
    {
        "native-page" => """{"result":{"value":{"a":{},"b":{}},"order":["b","a"],"page":{"links":[{"rel":"next","cursor":"opaque","count":3}]}}}"""u8,
        "native-invalid-order" => """{"result":{"value":{"a":{},"b":{}},"order":["b","b"],"page":{"links":[]}}}"""u8,
        "native-empty-page" => """{"result":{"value":{},"order":[],"page":{"links":[{"rel":"next","cursor":"opaque","offset":0,"count":1}]}}}"""u8,
        "native-invalid-page-offset" => """{"result":{"value":{},"order":[],"page":{"links":[{"rel":"next","cursor":"opaque","offset":1,"count":1}]}}}"""u8,
        "native-options" => """{"result":{"value":{"operations":["read","options"]}}}"""u8,
        "native-url" or "native-url-denied" or "native-navigation" or "native-navigation-no-model" =>
            """{"result":{"value":{"document":{"url":"https://external.example.test/data"},"metadata":{"versionid":"v1"}}}}"""u8,
        "native-publication-channel" => """
            {"result":{"value":{"xid":"/publications/team/channels/stable/meta","scope":"urn:example:release","epoch":7,
              "head":{"reference":{"registry":{"binding":"http","endpoint":"https://publisher.example/"},"version":"/publications/team/objects/item/versions/v1"},
              "digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":2}}}}
            """u8,
        "native-publication-document" => """
            {"result":{"value":{"document":{"base64":"AP8="},"metadata":{"versionid":"v1","xid":"/publications/team/objects/item/versions/v1"}}}}
            """u8,
        "native-publication-external" => """
            {"result":{"value":{"document":{"url":"https://external.example.test/data"},"metadata":{"versionid":"v1","xid":"/publications/team/objects/item/versions/v1"}}}}
            """u8,
        "native-delete" => """{"result":{"value":null}}"""u8,
        "native-delete-catalog-contradiction" => """
            {"result":{"value":null,"origin":{"source":"local","selectedxid":"/gs/g/rs/r/versions/v1","revision":null}}}
            """u8,
        "native-delete-stale" => """{"error":{"code":"mismatched_epoch"}}"""u8,
        "native-write-replace" => """
            {"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"},"location":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1","contentlocation":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}
            """u8,
        "native-write-update" => """
            {"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}}
            """u8,
        "native-write-doc" => """{"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"#"}}}"""u8,
        "native-write-bad-reply" => """
            {"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/other"}}}
            """u8,
        "native-write-stale" => """{"error":{"code":"mismatched_epoch"}}"""u8,
        "native-write-non200" => [],
        "native-document-write-bytes" => """
            {"result":{"value":{"document":{"base64":"/wAK","contenttype":"application/octet-stream"},"metadata":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}}}
            """u8,
        "native-document-write-url" => """
            {"result":{"value":{"document":{"url":"https://documents.example/%7easset","contenttype":"text/plain"},"metadata":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"#"}},"contentlocation":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}
            """u8,
        "native-document-write-malformed" => """
            {"result":{"value":{"document":{"base64":"AB=="},"metadata":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}}}
            """u8,
        "native-process-metadata" => """
            {"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"},"location":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1","contentlocation":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}
            """u8,
        "native-process-projected" => """
            {"result":{"value":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"#"},"location":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1","contentlocation":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}
            """u8,
        "native-process-document" => """
            {"result":{"value":{"document":{"base64":"/wAK"},"metadata":{"versionid":"v1","xid":"/gs/g/rs/r/versions/v1","self":"#"}}}}
            """u8,
        "native-process-wrong-version" => """
            {"result":{"value":{"versionid":"v2","xid":"/gs/g/rs/r/versions/v2","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v2"}}}
            """u8,
        "native-resource-replace" => """
            {"result":{"value":{"xid":"/gs/g/rs/r","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r"},"location":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r","contentlocation":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}
            """u8,
        "native-resource-update" => """
            {"result":{"value":{"xid":"/gs/g/rs/r","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r"}}}
            """u8,
        "native-resource-projected" => """
            {"result":{"value":{"xid":"/gs/g/rs/r","self":"#"},
              "location":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r",
              "contentlocation":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/versions/v1"}}
            """u8,
        "native-resource-document" => """
            {"result":{"value":{"document":{"base64":"/wAK"},"metadata":{"xid":"/gs/g/rs/r","self":"#"}}}}
            """u8,
        "native-resource-delete" => """{"result":{"value":null}}"""u8,
        "native-container-process" => """
            {"result":{"value":{"a":{"xid":"/gs/a","self":"mqtts://broker.example.test/request/topic/read/gs/a"}},"order":["a"]}}
            """u8,
        "native-container-projected" => """{"result":{"value":{"a":{"xid":"/gs/a","self":"#/a"}}}}"""u8,
        "native-container-wrong-pointer" => """{"result":{"value":{"a":{"xid":"/gs/a","self":"#/gs/a"}}}}"""u8,
        "native-container-extra-member" => """
            {"result":{"value":{"b":{"xid":"/gs/b","self":"mqtts://broker.example.test/request/topic/read/gs/b"}}}}
            """u8,
        "native-container-group" => """
            {"result":{"value":{"rs":{}},"location":"mqtts://broker.example.test/request/topic/read/gs/a"}}
            """u8,
        "native-container-wrong-location" => """
            {"result":{"value":{"rs":{}},"location":"mqtts://broker.example.test/request/topic/read/gs/b"}}
            """u8,
        "native-modelsource-replace" => """{"result":{"value":{"groups":{"entries":{"singular":"entry"}}}}}"""u8,
        "native-capabilities-replace" or "native-capabilities-update" => """{"result":{"value":{"flags":["doc"]}}}"""u8,
        "native-modelsource-bad-reply" => """
            {"result":{"value":{"groups":{"entries":{"singular":"entry"}}},"location":"mqtts://broker.example.test/request/topic/read/"}}
            """u8,
        "native-resource-meta-replace" => """
            {"result":{"value":{"xid":"/gs/g/rs/r/meta","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/meta"},"location":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/meta"}}
            """u8,
        "native-resource-meta-update" => """
            {"result":{"value":{"xid":"/gs/g/rs/r/meta","self":"mqtts://broker.example.test/request/topic/read/gs/g/rs/r/meta"}}}
            """u8,
        "requester" => EntityReply,
        _ => DocumentReply
    };

    private static ReadOnlySpan<byte> EntityReply => """
        {"result":{"value":{"name":"selected"},"origin":{"source":"local","selectedxid":"/gs/g","revision":null}}}
        """u8;
    private static ReadOnlySpan<byte> DocumentReply => """
        {"result":{"value":{"document":{"base64":"AP8=","contenttype":"application/octet-stream"},"metadata":{"versionid":"v1"}},"origin":{"source":"local","selectedxid":"/gs/g/rs/r/versions/v1","revision":null}}}
        """u8;

    private static byte[] DeniedDelivery() => MqttPublishPacket.EncodeRequest("request/topic/read/gs/g", "denied/topic", 42, 5,
        "{}"u8, 4096).Frame;

    private sealed class NoReadSource : IFederationReadSource
    {
        public NativeRegistryContext Context => throw new InvalidOperationException("Denied requests must not inspect the source.");
        public JsonElement Capabilities => throw new InvalidOperationException("Denied requests must not inspect capabilities.");
        public RegistryModel Model => throw new InvalidOperationException("Denied requests must not inspect the model.");
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Denied requests must not read the Registry.");
    }

    private const string PythonBroker = """
        import socket, ssl, sys
        def packet(wire):
            header = wire.read(1)
            if not header:
                return b"", b""
            remaining = 0
            for index in range(4):
                digit = wire.read(1)[0]
                remaining += (digit & 127) << (7 * index)
                if digit < 128:
                    return header, wire.read(remaining)
            raise ValueError("invalid length")
        def text(value):
            return len(value).to_bytes(2, "big") + value
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(sys.argv[1], sys.argv[2])
        with socket.socket() as listener:
            listener.settimeout(12)
            listener.bind(("127.0.0.1", 0))
            listener.listen(1)
            print(listener.getsockname()[1])
            connection, _ = listener.accept()
            with connection:
                connection.settimeout(12)
                try:
                    with context.wrap_socket(connection, server_side=True) as tls:
                        with tls.makefile("rb") as wire:
                            header, connect = packet(wire)
                            if not header:
                                print("no-connect")
                            elif sys.argv[3].startswith("deployment-"):
                                receiver = sys.argv[3] == "deployment-receiver"
                                credentials = text(b"receiver") + text(b"B2") if receiver else text(b"sender") + text(b"A1")
                                assert header == b"\x10" and connect.startswith(bytes.fromhex("00044D51545405C2"))
                                assert connect.endswith(credentials)
                                if sys.argv[3] == "deployment-denied":
                                    tls.sendall(bytes.fromhex("2003008600"))
                                    assert packet(wire) == (b"", b"")
                                else:
                                    tls.sendall(bytes.fromhex("2003000000"))
                                    assert packet(wire) == (b"\x82", b"\x00\x01\x00" + text(b"deployment/topic") + b"\x29")
                                    tls.sendall(bytes.fromhex("900400010001"))
                                    if receiver:
                                        correlation = b"correlation-data"
                                        props = (b"\x02\x00\x00\x00\x0a\x09" + text(correlation) + b"\x01\x01\x03" +
                                                 text(b"application/json") + b"\x08" + text(b"deployment/reply"))
                                        body = (text(b"deployment/topic") + b"\x00\x11" + bytes([len(props)]) + props +
                                                b'{"profile":"xreg-deploy/1","operation":"limits","arguments":{}}')
                                        size = len(body)
                                        remaining = bytes([size]) if size < 128 else bytes([(size & 127) | 128, size >> 7])
                                        tls.sendall(b"\x32" + remaining + body)
                                        assert packet(wire) == (b"\x40", b"\x00\x11")
                                        header, result = packet(wire)
                                        topic = text(b"deployment/reply")
                                        assert header == b"\x32" and result.startswith(topic) and correlation in result
                                        assert b'"maxDocumentBytes"' in result and b'"profile":"xreg-deploy/1"' in result
                                        tls.sendall(b"\x40\x02" + result[len(topic):len(topic) + 2])
                                    else:
                                        header, request = packet(wire)
                                        topic = text(b"deployment/request")
                                        assert header == b"\x32" and request.startswith(topic) and b'"operation":"limits"' in request
                                        identifier = request[len(topic):len(topic) + 2]
                                        correlation = request[len(topic) + 11:len(topic) + 27]
                                        tls.sendall(b"\x40\x02" + identifier)
                                        props = b"\x02\x00\x00\x00\x05\x09" + text(correlation) + b"\x01\x01\x03" + text(b"application/json")
                                        body = (text(b"deployment/topic") + b"\x00\x11" + bytes([len(props)]) + props +
                                                b'{"profile":"xreg-deploy/1","error":{"code":"policy_denied"}}')
                                        size = len(body)
                                        remaining = bytes([size]) if size < 128 else bytes([(size & 127) | 128, size >> 7])
                                        tls.sendall(b"\x32" + remaining + body)
                                        assert packet(wire) == (b"\x40", b"\x00\x11")
                                        assert packet(wire) == (b"", b"")
                                print("connect")
                            elif sys.argv[3] in ("requester", "document", "document-no-model", "document-stale-model") or sys.argv[3].startswith("native-"):
                                assert header == b"\x10" and connect.startswith(bytes.fromhex("00044D5154540502"))
                                tls.sendall(bytes.fromhex("2003000000"))
                                assert packet(wire) == (b"\x82", b"\x00\x01\x00" + text(b"reply/topic") + b"\x21")
                                tls.sendall(bytes.fromhex("900400010001"))
                                header, request = packet(wire)
                                topic = request[:2 + int.from_bytes(request[:2], "big")]
                                assert header == b"\x32" and topic[2:].startswith(b"request/topic/")
                                route = topic[2 + len(b"request/topic/"):]
                                identifier = request[len(topic):len(topic) + 2]
                                properties = request[len(topic) + 3:]
                                assert properties[:1] == b"\x02" and properties[5:8] == b"\x09\x00\x10"
                                correlation = properties[8:24]
                                assert text(b"__protVer") + text(b"1.0") in properties
                                assert b'"operation"' not in request and b'"target"' not in request
                                tls.sendall(b"\x40\x02" + identifier)
                                result = b'{"result":{"value":{"name":"selected"},"origin":{"source":"local","selectedxid":"/gs/g","revision":null}}}'
                                if sys.argv[3].startswith("native-delete"):
                                    assert route == b"delete/gs/g/rs/r/versions/v1" and b'"epoch":18446744073709551616' in request
                                    assert b'"body"' not in request
                                    if sys.argv[3] == "native-delete-stale":
                                        assert b'"specversion":"1.0-rc4"' in request
                                    if sys.argv[3] == "native-delete-no-reply":
                                        print("connect")
                                        sys.exit(0)
                                    result = b'{"error":{"code":"mismatched_epoch"}}' if sys.argv[3] == "native-delete-stale" else b'{"result":{"value":null}}'
                                    if sys.argv[3] == "native-delete-catalog-contradiction":
                                        result = b'{"result":{"value":null,"origin":{"source":"local","selectedxid":"/gs/g/rs/r/versions/v1","revision":null}}}'
                                elif sys.argv[3] == "native-options":
                                    assert route == b"model/options"
                                    result = b'{"result":{"value":{"operations":["read","options"]}}}'
                                elif sys.argv[3].startswith("native-write"):
                                    operation = b"replace" if sys.argv[3] == "native-write-replace" else b"update"
                                    xid = b"/gs/g/rs/r/versions/v1"
                                    assert route == operation + xid
                                    assert b'"body":{"epoch":3,"name":"updated"}' in request
                                    if sys.argv[3] == "native-write-doc":
                                        assert b'"flags":{"doc":true}' in request
                                    else:
                                        assert b'"flags"' not in request
                                    if sys.argv[3] == "native-write-no-reply":
                                        print("connect")
                                        sys.exit(0)
                                    address = b"mqtts://broker.example.test/request/topic/read" + xid
                                    if sys.argv[3] == "native-write-bad-reply":
                                        address = address[:-2] + b"other"
                                    links = b',"location":"' + address + b'","contentlocation":"' + address + b'"' if operation == b"replace" else b""
                                    self_link = b"#" if sys.argv[3] == "native-write-doc" else address
                                    result = b'{"result":{"value":{"versionid":"v1","xid":"' + xid + b'","self":"' + self_link + b'"}' + links + b'}}'
                                    if sys.argv[3] == "native-write-stale":
                                        result = b'{"error":{"code":"mismatched_epoch"}}'
                                    if sys.argv[3] == "native-write-non200":
                                        result = b""
                                elif sys.argv[3].startswith("native-document-write"):
                                    xid = b"/gs/g/rs/r/versions/v1"
                                    assert route == b"document/replace" + xid and b'"metadata":{"epoch":3}' in request
                                    external = sys.argv[3] == "native-document-write-url"
                                    assert (b'"url":"https://documents.example/%7easset"' if external else b'"base64":"/wAK"') in request
                                    if external:
                                        assert b'"flags":{"doc":true}' in request
                                    if sys.argv[3] == "native-document-write-no-reply":
                                        print("connect")
                                        sys.exit(0)
                                    address = b"mqtts://broker.example.test/request/topic/read" + xid
                                    document = b'{"url":"https://documents.example/%7easset","contenttype":"text/plain"}' if external else b'{"base64":"/wAK","contenttype":"application/octet-stream"}'
                                    if sys.argv[3] == "native-document-write-malformed":
                                        document = b'{"base64":"AB=="}'
                                    link = b',"contentlocation":"' + address + b'"' if external else b""
                                    self_address = b"#" if external else address
                                    result = b'{"result":{"value":{"document":' + document + b',"metadata":{"versionid":"v1","xid":"' + xid + b'","self":"' + self_address + b'"}}' + link + b'}}'
                                elif sys.argv[3].startswith("native-process"):
                                    assert route in (b"upsert/gs/g/rs/r", b"document/upsert/gs/g/rs/r")
                                    assert b'"name":"process"' in request
                                    has_document = sys.argv[3] == "native-process-document"
                                    wrong_version = sys.argv[3] == "native-process-wrong-version"
                                    projected = sys.argv[3] == "native-process-projected"
                                    if has_document:
                                        assert route.startswith(b"document/") and b'"base64":"/wAK"' in request
                                    assert (b'"versionid":"v1"' in request) == (has_document or wrong_version or projected)
                                    if projected or has_document:
                                        assert b'"doc":true' in request and b'"setdefaultversionid":"request"' in request
                                    if sys.argv[3] == "native-process-no-reply":
                                        print("connect")
                                        sys.exit(0)
                                    version = b"v2" if wrong_version else b"v1"
                                    xid = b"/gs/g/rs/r/versions/" + version
                                    address = b"mqtts://broker.example.test/request/topic/read" + xid
                                    self_address = b"#" if projected or has_document else address
                                    metadata = b'{"versionid":"' + version + b'","xid":"' + xid + b'","self":"' + self_address + b'"}'
                                    value = b'{"document":{"base64":"/wAK"},"metadata":' + metadata + b'}' if has_document else metadata
                                    link = b',"location":"' + address + b'","contentlocation":"' + address + b'"' if not has_document and not wrong_version else b""
                                    result = b'{"result":{"value":' + value + link + b'}}'
                                elif sys.argv[3].startswith("native-resource"):
                                    scenario = sys.argv[3]
                                    operation = b"delete" if scenario in ("native-resource-delete", "native-resource-no-reply") else b"update" if scenario in ("native-resource-update", "native-resource-meta-update") else b"replace"
                                    xid = b"/gs/g/rs/r/meta" if scenario.startswith("native-resource-meta") else b"/gs/g/rs/r"
                                    assert route == (b"document/" if scenario == "native-resource-document" else b"") + operation + xid
                                    if operation == b"delete":
                                        assert b'"epoch":3' in request and b'"body"' not in request
                                        if scenario == "native-resource-delete":
                                            assert b'"ignore":["epoch"]' in request
                                        if scenario == "native-resource-no-reply":
                                            print("connect")
                                            sys.exit(0)
                                        result = b'{"result":{"value":null}}'
                                    else:
                                        resource_address = b"mqtts://broker.example.test/request/topic/read/gs/g/rs/r"
                                        address = b"mqtts://broker.example.test/request/topic/read" + xid
                                        self_link = b"#" if scenario in ("native-resource-projected", "native-resource-document") else address
                                        metadata = b'{"xid":"' + xid + b'","self":"' + self_link + b'"}'
                                        value = metadata
                                        if scenario == "native-resource-document":
                                            assert b'"document":{"base64":"/wAK"}' in request
                                            value = b'{"document":{"base64":"/wAK"},"metadata":' + metadata + b'}'
                                        else:
                                            assert b'"body":{"name":"resource"}' in request
                                        if scenario in ("native-resource-projected", "native-resource-document"):
                                            assert b'"flags":{"doc":true}' in request
                                        links = b',"location":"' + address + b'","contentlocation":"' + resource_address + b'/versions/v1"' if scenario in ("native-resource-replace", "native-resource-projected") else b""
                                        if scenario == "native-resource-meta-replace":
                                            links = b',"location":"' + address + b'"'
                                        result = b'{"result":{"value":' + value + links + b'}}'
                                elif sys.argv[3].startswith("native-publication-"):
                                    if sys.argv[3] == "native-publication-channel":
                                        assert route == b"read/publications/team/channels/stable/meta"
                                        result = b'{"result":{"value":{"xid":"/publications/team/channels/stable/meta","scope":"urn:example:release","epoch":7,"head":{"reference":{"registry":{"binding":"http","endpoint":"https://publisher.example/"},"version":"/publications/team/objects/item/versions/v1"},"digest":"sha256:' + b'a'*64 + b'","size":2}}}}'
                                    else:
                                        assert route == b"document/read/publications/team/objects/item/versions/v1"
                                        document = b'{"base64":"AP8="}' if sys.argv[3] == "native-publication-document" else b'{"url":"https://external.example.test/data"}'
                                        result = b'{"result":{"value":{"document":' + document + b',"metadata":{"versionid":"v1","xid":"/publications/team/objects/item/versions/v1"}}}}'
                                elif sys.argv[3] in ("native-url", "native-url-denied", "native-navigation", "native-navigation-no-model"):
                                    if sys.argv[3].startswith("native-navigation"):
                                        assert route == b"document/read/gs/g/rs/r/versions/v%31" and request.endswith(b"{}")
                                    else:
                                        assert route == b"document/read/gs/g/rs/r/versions/v1"
                                    result = b'{"result":{"value":{"document":{"url":"https://external.example.test/data"},"metadata":{"versionid":"v1"}}}}'
                                elif sys.argv[3].startswith("native-container"):
                                    scenario = sys.argv[3]
                                    if scenario == "native-container-delete-no-reply":
                                        assert route == b"delete/gs" and b'{"body":{"a":{"epoch":3}}}' in request
                                        print("connect")
                                        sys.exit(0)
                                    if scenario in ("native-container-group", "native-container-wrong-location"):
                                        assert route == b"replace/gs/a" and b'{"flags":{"collections":true},"body":{"name":"first"}}' in request
                                        group = b"b" if scenario == "native-container-wrong-location" else b"a"
                                        result = b'{"result":{"value":{"rs":{}},"location":"mqtts://broker.example.test/request/topic/read/gs/' + group + b'"}}'
                                    else:
                                        assert route == b"upsert/gs" and b'"body":{"a":{"name":"first"}}' in request
                                        projected = scenario in ("native-container-projected", "native-container-wrong-pointer")
                                        assert (b'"flags":{"doc":true}' in request) == projected
                                        member = b"b" if scenario == "native-container-extra-member" else b"a"
                                        self_link = b"#/gs/a" if scenario == "native-container-wrong-pointer" else b"#/a" if projected else b"mqtts://broker.example.test/request/topic/read/gs/" + member
                                        result = b'{"result":{"value":{"' + member + b'":{"xid":"/gs/' + member + b'","self":"' + self_link + b'"}}}}'
                                elif sys.argv[3].startswith("native-modelsource"):
                                    assert route == b"modelsource/replace"
                                    assert b'"body":{"groups":{"entries":{"singular":"entry"}}}' in request
                                    if sys.argv[3] == "native-modelsource-replace":
                                        assert b'"specversion":"1.0-rc4"' in request
                                    if sys.argv[3] == "native-modelsource-no-reply":
                                        print("connect")
                                        sys.exit(0)
                                    location = b',"location":"mqtts://broker.example.test/request/topic/read/"' if sys.argv[3] == "native-modelsource-bad-reply" else b""
                                    result = b'{"result":{"value":{"groups":{"entries":{"singular":"entry"}}}' + location + b'}}'
                                elif sys.argv[3].startswith("native-capabilities"):
                                    operation = b"replace" if sys.argv[3] == "native-capabilities-replace" else b"update"
                                    if operation == b"update":
                                        assert b'"specversion":"1.0-rc4"' in request
                                    assert route == b"capabilities/" + operation
                                    assert b'"body":{"flags":["doc"]}' in request
                                    result = b'{"result":{"value":{"flags":["doc"]}}}'
                                elif sys.argv[3] in ("native-empty-page", "native-invalid-page-offset"):
                                    assert route == b"read/gs/g/rs" and b'"page":{"limit":2}' in request
                                    offset = b'0' if sys.argv[3] == "native-empty-page" else b'1'
                                    result = b'{"result":{"value":{},"order":[],"page":{"links":[{"rel":"next","cursor":"opaque","offset":' + offset + b',"count":1}]}}}'
                                elif sys.argv[3] in ("native-page", "native-invalid-order"):
                                    assert route == b"read/gs/g/rs" and b'"page":{"limit":2}' in request
                                    order = b'["b","a"]' if sys.argv[3] == "native-page" else b'["b","b"]'
                                    result = b'{"result":{"value":{"a":{},"b":{}},"order":' + order + b',"page":{"links":[{"rel":"next","cursor":"opaque","count":3}]}}}'
                                elif sys.argv[3] != "requester":
                                    assert route == b"document/read/gs/g/rs/r/versions/v1"
                                    result = b'{"result":{"value":{"document":{"base64":"AP8=","contenttype":"application/octet-stream"},"metadata":{"versionid":"v1"}},"origin":{"source":"local","selectedxid":"/gs/g/rs/r/versions/v1","revision":null}}}'
                                status = b"500" if sys.argv[3] == "native-write-non200" else b"200"
                                representation = b"\x01\x01\x03" + text(b"application/json") if result else b""
                                props = (b"\x02\x00\x00\x00\x05\x09" + text(correlation) + representation +
                                         (b"\x26" + text(b"__protVer") + text(b"1.0") if result else b"") +
                                         b"\x26" + text(b"__stat") + text(status))
                                body = text(b"reply/topic") + b"\x00\x2A" + bytes([len(props)]) + props + result
                                size = len(body)
                                remaining = bytes([size]) if size < 128 else bytes([(size & 127) | 128, size >> 7])
                                tls.sendall(b"\x32" + remaining + body)
                                assert packet(wire) == (b"\x40", b"\x00\x2A")
                                print("connect")
                            else:
                                assert header == b"\x10" and connect == bytes.fromhex("00044D5154540502001E08210001270000100000057872656731")
                                tls.sendall(bytes.fromhex("2003000000"))
                                topic = b"request/topic/#" if sys.argv[3] == "serve-denied" else b"request/topic"
                                subscribe = b"\x82" + bytes([6 + len(topic)]) + b"\x00\x01\x00" + text(topic) + b"\x21"
                                assert wire.read(len(subscribe)) == subscribe
                                tls.sendall(bytes.fromhex("900400010001"))
                                if sys.argv[3] == "serve-denied":
                                    tls.sendall(bytes.fromhex(sys.argv[4]))
                                    assert packet(wire) == (b"\x40", b"\x00\x2A")
                                    assert packet(wire) == (b"", b"")
                                else:
                                    assert wire.read(2) == bytes.fromhex("C000")
                                    tls.sendall(bytes.fromhex("D000"))
                                print("connect")
                except (ssl.SSLError, ConnectionResetError):
                    print("no-connect")
        """;

    [Test]
    [Arguments("mqtts://broker.example", 8883)]
    [Arguments("mqtts://broker.example:1", 1)]
    [Arguments("mqtts://broker.example:65535", 65535)]
    public async Task SocketAddressUsesTheBrokerPortOrTlsDefault(string address, int port)
    {
        var destination = MqttTlsConnection.BrokerAddress(new Uri(address));
        await Assert.That(destination.Host).IsEqualTo("broker.example");
        await Assert.That(destination.Port).IsEqualTo(port);
    }

    [Test]
    [Arguments("mqtts://localhost:0")]
    [Arguments("mqtt://localhost")]
    [Arguments("mqtts://localhost/topic")]
    [Arguments("mqtts://user@localhost")]
    [Arguments("mqtts://localhost?profile=other")]
    public async Task OnlyConfiguredTlsBrokerAuthorityIsAccepted(string address)
    {
        await Assert.That(async () => await MqttTlsConnection.ConnectAsync(new Uri(address), TimeSpan.FromSeconds(1)))
            .Throws<ArgumentException>();
    }
}
