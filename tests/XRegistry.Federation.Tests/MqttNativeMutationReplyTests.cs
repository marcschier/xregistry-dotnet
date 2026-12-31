// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativeMutationReplyTests
{
    private static readonly Uri s_broker = new("mqtts://broker.example.test:8884");
    private static readonly MqttPublishProperties s_request = new("tenant/registry", 1, false, "client/reply",
        Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
        [new("__protVer", "1.0")]);
    private static readonly MqttNativeRequest s_process = MqttNativeRequest.Parse("""
        {"operation":"upsert","target":"/gs/g/rs/r","body":{"versionid":"new"}}
        """u8, new());

    [Test]
    [Arguments("disabled")]
    [Arguments("route-denied")]
    [Arguments("no-caller")]
    [Arguments("stale")]
    [Arguments("epoch-disabled")]
    [Arguments("authorized")]
    public async Task BrokerDeleteRequiresOptInRouteAndAuthenticatedCaller(string scenario)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test"),
            AllowCapabilityUpdates = scenario == "epoch-disabled",
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        }, persistence, new AllowPolicy());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test"));
        const string xid = "/gs/g/rs/r/versions/new";
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(xid))
        {
            Metadata = RegistryJson.Parse("""{"name":"existing"}""")
        }, new(caller));
        if (scenario == "epoch-disabled")
        {
            await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
            {
                Metadata = RegistryJson.Parse("""{"flags":[]}""")
            }, new(caller));
        }
        int existingEvents;
        using (var before = await persistence.ReadSnapshotAsync())
        {
            existingEvents = before.GetChildren("$events").Count();
        }
        var resolutionCalls = 0;
        var deletion = new MqttVersionDeletion(engine, (topic, _) =>
        {
            if (topic != "client/reply") { throw new InvalidOperationException("The selected reply route changed."); }
            resolutionCalls++;
            return ValueTask.FromResult(scenario == "no-caller" ? null : caller);
        });
        var payload = scenario is "stale" or "epoch-disabled"
            ? """{"operation":"delete","target":"/gs/g/rs/r/versions/new","flags":{"epoch":999}}"""u8.ToArray()
            : """{"operation":"delete","target":"/gs/g/rs/r/versions/new"}"""u8.ToArray();
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(s_request, payload),
            "tenant/registry", 23, 5, 4096, new(), new(),
            (_, _) => ValueTask.FromResult(scenario != "route-denied"),
            scenario == "disabled" ? new ModelOnlySource() : new NoReadSource(),
            static _ => throw new InvalidOperationException("The native write does not consult the short-read source."),
            CancellationToken.None, versionDeletion: scenario == "disabled" ? null : deletion, metadataBroker: s_broker);
        await Assert.That(MqttPubAckPacket.Decode(exchange.Acknowledgment!, 17, 4, 0).Accepted).IsTrue();
        if (scenario is "route-denied" or "no-caller")
        {
            await Assert.That(exchange.Reply).IsNull();
        }
        else
        {
            var reply = MqttPublishPacket.Decode(exchange.Reply!, 4096, 3);
            var outcome = RegistryJson.Parse(reply.Payload.Span).RootElement;
            if (scenario == "authorized")
            {
                await Assert.That(outcome.GetProperty("result").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
            }
            else
            {
                await Assert.That(outcome.TryGetProperty("error", out var error)).IsTrue();
                var code = error.GetProperty("code").GetString();
                await Assert.That(code).IsEqualTo(scenario == "stale" ? "mismatched_epoch" : "unsupported_operation");
            }
        }
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find(xid) is null).IsEqualTo(scenario == "authorized");
        await Assert.That(snapshot.GetChildren("$events").Count()).IsEqualTo(existingEvents + (scenario == "authorized" ? 1 : 0));
        await Assert.That(resolutionCalls).IsEqualTo(scenario is "disabled" or "route-denied" ? 0 : 1);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task BrokerOptionsDescribesTheEnabledDeleteAddressWithoutLookingUpTheVersion(
        bool documentView, bool allowRead)
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        }, persistence, new AllowPolicy(allowRead));
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test"));
        var deletion = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller));
        var view = documentView ? "document" : "metadata";
        var payload = System.Text.Encoding.UTF8.GetBytes($$"""
            {"operation":"options","target":"/gs/missing/rs/absent/versions/never-created","view":"{{view}}"}
            """);
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(s_request, payload),
            "tenant/registry", 23, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
            new NoReadSource(), static _ => throw new InvalidOperationException("Version options does not consult the short-read source."),
            CancellationToken.None, versionDeletion: deletion, metadataBroker: s_broker);
        var reply = MqttPublishPacket.Decode(exchange.Reply!, 4096, 2);
        var outcome = MqttNativeReadReply.Parse(reply.Payload.Span, MqttNativeRequest.Parse(payload, new()), new());
        if (documentView || !allowRead)
        {
            await Assert.That(outcome.Error.GetProperty("code").GetString())
                .IsEqualTo(documentView ? "bad_request" : "forbidden");
        }
        else
        {
            var names = outcome.Result.GetProperty("value").GetProperty("operations").EnumerateArray()
                .Select(static name => name.GetString()!);
            await Assert.That(names.Order(StringComparer.Ordinal).SequenceEqual(["delete", "options"])).IsTrue();
        }
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.GetChildren("$events").Any()).IsFalse();
    }

    [Test]
    [Arguments(false, "metadata")]
    [Arguments(true, "metadata")]
    [Arguments(true, "document")]
    public async Task BrokerCanServeNativeVersionMetadataNavigation(bool enableReads, string view)
    {
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        }, new InMemoryRegistryPersistence(), new AllowPolicy());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-reader")], "test"));
        const string xid = "/gs/g/rs/r/versions/v";
        const string authoredUrl = "https://registry.example.test/catalog/not-navigation";
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(xid))
        {
            Metadata = RegistryJson.Parse($$"""{"description":"{{authoredUrl}}"}""")
        }, new(caller));
        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = enableReads
        };
        async ValueTask<MqttNativeReadReply> Dispatch(string operation, string target, string selectedView)
        {
            var payload = System.Text.Encoding.UTF8.GetBytes($$"""
                {"operation":"{{operation}}","target":"{{target}}","view":"{{selectedView}}"}
                """);
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(s_request, payload),
                "tenant/registry", 23, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The read is on the trusted Core route."),
                CancellationToken.None, versionDeletion: route, metadataBroker: s_broker);
            return MqttNativeReadReply.Parse(MqttPublishPacket.Decode(exchange.Reply!, 4096, 2).Payload.Span,
                MqttNativeRequest.Parse(payload, new()), new());
        }

        var options = await Dispatch("options", xid, "metadata");
        var operations = options.Result.GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).ToArray();
        string[] expected = enableReads ? ["delete", "read", "options"] : ["delete", "options"];
        await Assert.That(operations.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal))).IsTrue();
        var read = await Dispatch("read", xid, view);
        if (!enableReads)
        {
            await Assert.That(read.Error.GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
            return;
        }
        var metadata = read.Result.GetProperty("value");
        await Assert.That(metadata.GetProperty("description").GetString()).IsEqualTo(authoredUrl);
        await Assert.That(metadata.GetProperty("xid").GetString()).IsEqualTo(xid);
        var self = MqttNavigationAddress.Parse(metadata.GetProperty("self").GetString()!);
        await Assert.That(self.Read.AuthoredTarget).IsEqualTo(xid);
        await Assert.That(self.RequestTopic).IsEqualTo("tenant/registry");
        await Assert.That(self.Broker.Port).IsEqualTo(s_broker.Port);
        await Assert.That(self.Read.DocumentView).IsFalse();
        var direct = await Dispatch("read", self.Read.AuthoredTarget, "metadata");
        await Assert.That(direct.Result.GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo("v");
    }

    [Test]
    [Arguments("bytes")]
    [Arguments("empty")]
    [Arguments("url")]
    [Arguments("denied-url")]
    [Arguments("oversize")]
    public async Task BrokerDocumentReadReturnsExactContentAndSeparatesMetadata(string scenario)
    {
        const string xid = "/gs/g/rs/r/versions/v";
        const string external = "https://documents.example/%7easset";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-reader")], "test"));
        var model = RegistryModel.Compile(RegistryJson.Parse(
            """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""));
        var references = new DocumentReferencePolicy();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = model,
            DocumentReferencePolicy = references
        }, new InMemoryRegistryPersistence(), new AllowPolicy());
        var base64 = scenario switch
        {
            "empty" => "",
            "oversize" => Convert.ToBase64String(new byte[4096]),
            _ => "/wAK"
        };
        var hasUrl = scenario is "url" or "denied-url";
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(xid + "$details"))
        {
            Metadata = RegistryJson.Parse(hasUrl
                ? $$"""{"rurl":"{{external}}","contenttype":"application/octet-stream"}"""
                : $$"""{"rbase64":"{{base64}}","contenttype":"application/octet-stream"}""")
        }, new(caller));
        references.Deny = scenario == "denied-url";

        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableDocumentReads = true
        };
        async ValueTask<MqttNativeReadReply> Dispatch(string operation, string view)
        {
            var payload = System.Text.Encoding.UTF8.GetBytes($$"""
                {"operation":"{{operation}}","target":"{{xid}}","view":"{{view}}"}
                """);
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(s_request, payload),
                "tenant/registry", 23, 5, 4096, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The read is on the trusted Core route."),
                CancellationToken.None, versionDeletion: route, metadataBroker: s_broker);
            var request = MqttNativeRequest.Parse(payload, new());
            return MqttNativeReadReply.Parse(MqttPublishPacket.Decode(exchange.Reply!, 4096, 2).Payload.Span,
                request, new(), request.ResolveAddress(model));
        }

        var read = await Dispatch("read", "document");
        if (references.Deny || scenario == "oversize")
        {
            await Assert.That(read.Error.GetProperty("code").GetString())
                .IsEqualTo(references.Deny ? "forbidden" : "limit_exceeded");
            return;
        }

        var value = read.Result.GetProperty("value");
        var metadata = value.GetProperty("metadata");
        var document = value.GetProperty("document");
        await Assert.That(document.GetProperty("contenttype").GetString()).IsEqualTo("application/octet-stream");
        await Assert.That(metadata.TryGetProperty("rurl", out _) || metadata.TryGetProperty("rbase64", out _)).IsFalse();
        if (hasUrl)
        {
            await Assert.That(document.GetProperty("url").GetString()).IsEqualTo(external);
            await Assert.That(read.Document).IsNull();
        }
        else
        {
            await Assert.That(Convert.ToBase64String(read.Document!.ExactBytes)).IsEqualTo(base64);
        }
        var self = MqttNavigationAddress.Parse(metadata.GetProperty("self").GetString()!);
        await Assert.That(self.Read.AuthoredTarget).IsEqualTo(xid);
        await Assert.That(self.Read.DocumentView).IsFalse();
        var direct = await Dispatch("read", "metadata");
        await Assert.That(direct.Result.GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo("v");
        var options = await Dispatch("options", "document");
        await Assert.That(options.Result.GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read"])).IsTrue();
    }

    [Test]
    public async Task BrokerMetadataWritesReturnRetrievableCreationLinksAndRejectUnsendableRepliesBeforeCommit()
    {
        const string xid = "/gs/g/rs/r/versions/new";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test"));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        }, persistence, new AllowPolicy());
        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableMetadataWrites = true
        };
        async ValueTask<JsonElement> Dispatch(string payload, int maxPacketBytes = 4096,
            bool enableWrites = true)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(
                MqttTestPacket.Request(s_request, System.Text.Encoding.UTF8.GetBytes(payload)), "tenant/registry", 23, 5,
                maxPacketBytes, new(), new(), static (_, _) => ValueTask.FromResult(true), new NoReadSource(),
                static _ => throw new InvalidOperationException("The selected source is the native Version route."),
                CancellationToken.None, versionDeletion: route with { EnableMetadataWrites = enableWrites },
                metadataBroker: s_broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, maxPacketBytes, 3).Payload.Span).RootElement;
        }

        const string create = """
            {"operation":"replace","target":"/gs/g/rs/r/versions/new","flags":{"doc":true},"body":{"name":"original","description":"keep"}}
            """;
        var disabled = await Dispatch(create, enableWrites: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var wrongView = await Dispatch("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/new","view":"document","body":{"document":{"base64":""}}}
            """, enableWrites: false);
        await Assert.That(wrongView.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
        var limited = await Dispatch(create, maxPacketBytes: 192);
        await Assert.That(limited.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find(xid)).IsNull();
            await Assert.That(before.GetChildren("$events").Any()).IsFalse();
        }

        var creation = await Dispatch(create);
        var created = MqttNativeMutationReply.ParseMetadataWrite(System.Text.Encoding.UTF8.GetBytes(creation.GetRawText()),
            RegistryPath.Parse(xid), new(), documentProjection: true).Result;
        await Assert.That(created.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
        foreach (var member in new[] { "location", "contentlocation" })
        {
            var address = MqttNavigationAddress.Parse(created.GetProperty(member).GetString()!);
            await Assert.That(address.Read.AuthoredTarget).IsEqualTo(xid);
            await Assert.That(address.RequestTopic).IsEqualTo("tenant/registry");
            var read = (await Dispatch($$"""{"operation":"read","target":"{{address.Read.AuthoredTarget}}"}"""))
                .GetProperty("result").GetProperty("value");
            await Assert.That(read.GetProperty("self").GetString()).IsEqualTo(created.GetProperty(member).GetString());
            await Assert.That(read.GetProperty("name").GetString()).IsEqualTo("original");
        }

        var patchReply = await Dispatch("""
            {"operation":"update","target":"/gs/g/rs/r/versions/new","flags":{"doc":true},"body":{"name":"updated"}}
            """);
        var patched = MqttNativeMutationReply.ParseMetadataWrite(System.Text.Encoding.UTF8.GetBytes(patchReply.GetRawText()),
            RegistryPath.Parse(xid), new(), documentProjection: true).Result;
        await Assert.That(patched.EnumerateObject().Select(static member => member.Name).SequenceEqual(["value"])).IsTrue();
        await Assert.That(patched.GetProperty("value").GetProperty("description").GetString()).IsEqualTo("keep");
        await Assert.That(patched.GetProperty("value").GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(patched.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
        var stale = await Dispatch("""
            {"operation":"update","target":"/gs/g/rs/r/versions/new","body":{"epoch":999,"name":"rejected"}}
            """);
        await Assert.That(stale.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        var options = await Dispatch("""{"operation":"options","target":"/gs/g/rs/r/versions/new"}""");
        await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["delete", "options", "read", "replace", "update"])).IsTrue();
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Find(xid)!.Metadata.RootElement.GetProperty("attributes").GetProperty("name").GetString())
            .IsEqualTo("updated");
        await Assert.That(after.GetChildren("$events").Count()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, "/source/g/rs/r/versions/v1", true)]
    [Arguments(false, "/source/g/rs/r/versions/v2", false)]
    [Arguments(true, "/source/g/rs/r/versions/v1", true)]
    [Arguments(true, "/source/g/rs/r", false)]
    [Arguments(true, "/source/g/rs/r/versions/v2", false)]
    public async Task NativeDocumentMutationChecksTheSuppliedByteOrigin(bool resource, string origin, bool valid)
    {
        var xid = resource ? "/gs/g/rs/r" : "/gs/g/rs/r/versions/v1";
        var version = resource ? "" : ""","versionid":"v1" """;
        var links = resource ? """
            ,"location":"mqtts://broker.example.test/tenant/registry/read/gs/g/rs/r","contentlocation":"mqtts://broker.example.test/tenant/registry/read/gs/g/rs/r/versions/v1"
            """ : "";
        var payload = System.Text.Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"document":{"base64":""},"metadata":{"xid":"{{{xid}}}","self":"#"{{{version}}}}},"origin":{"source":"supplier","selectedxid":"{{{origin}}}","revision":null}{{{links}}}}}
            """);
        var target = RegistryPath.Parse(xid);
        FederationDocument? Parse() => resource
            ? MqttNativeMutationReply.ParseResourceMutation(payload, target, new(),
                documentView: true, delete: false, documentProjection: true).Document
            : MqttNativeMutationReply.ParseDocumentWrite(payload, target, new(), documentProjection: true).Document;
        if (valid)
        {
            await Assert.That(Parse()).IsNotNull();
        }
        else
        {
            var error = await Assert.That(Parse).Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    public async Task BrokerDocumentReplaceCommitsExactBytesOrAuthorizedUrlOnlyAfterPreparingReply()
    {
        const string xid = "/gs/g/rs/r/versions/v";
        const string external = "https://documents.example/%7easset";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test"));
        var persistence = new InMemoryRegistryPersistence();
        var references = new DocumentReferencePolicy();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}""")),
            DocumentReferencePolicy = references
        }, persistence, new AllowPolicy());
        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableDocumentReads = true,
            EnableDocumentWrites = true
        };
        async ValueTask<JsonElement> Dispatch(string payload, int maxPacketBytes = 4096, bool enabled = true)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(
                MqttTestPacket.Request(s_request, System.Text.Encoding.UTF8.GetBytes(payload)), "tenant/registry", 23, 5,
                maxPacketBytes, new(), new(), static (_, _) => ValueTask.FromResult(true), new NoReadSource(),
                static _ => throw new InvalidOperationException("The selected source is the native Version route."),
                CancellationToken.None, versionDeletion: route with { EnableDocumentWrites = enabled },
                metadataBroker: s_broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, maxPacketBytes, 3).Payload.Span).RootElement;
        }

        const string create = """
            {"operation":"replace","target":"/gs/g/rs/r/versions/v","view":"document","flags":{"doc":true},"body":{"document":{"base64":"/wAK","contenttype":"application/octet-stream"},"metadata":{"name":"original","description":"remove","labels":{"old":"drop","keep":"before"}}}}
            """;
        var disabled = await Dispatch(create, enabled: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var wrongType = await Dispatch(create.Replace("\"application/octet-stream\"", "null", StringComparison.Ordinal), enabled: false);
        await Assert.That(wrongType.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
        var opaque = await Dispatch(create.Replace("application/octet-stream", "vendor text", StringComparison.Ordinal));
        await Assert.That(opaque.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("invalid_attribute");
        foreach (var name in new[] { "contenttype", "r", "rurl", "rbase64" })
        {
            var invalid = await Dispatch($$$"""
                {"operation":"replace","target":"/gs/g/rs/r/versions/v","view":"document",
                 "body":{"document":{"base64":""},"metadata":{"{{{name}}}":"wrong"}} }
                """, enabled: false);
            await Assert.That(invalid.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
        }
        var limited = await Dispatch(create, maxPacketBytes: 192);
        await Assert.That(limited.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find(xid)).IsNull();
            await Assert.That(before.GetChildren("$events").Any()).IsFalse();
        }

        var createdReply = await Dispatch(create);
        var created = MqttNativeMutationReply.ParseDocumentWrite(System.Text.Encoding.UTF8.GetBytes(createdReply.GetRawText()),
            RegistryPath.Parse(xid), new(), documentProjection: true).Result;
        var value = created.GetProperty("value");
        await Assert.That(value.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("/wAK");
        await Assert.That(value.GetProperty("metadata").TryGetProperty("rbase64", out _)).IsFalse();
        await Assert.That(value.GetProperty("metadata").GetProperty("self").GetString()).IsEqualTo("#");
        foreach (var member in new[] { "location", "contentlocation" })
        {
            var link = MqttNavigationAddress.Parse(created.GetProperty(member).GetString()!);
            await Assert.That(link.Read.AuthoredTarget).IsEqualTo(xid);
            await Assert.That(link.Read.DocumentView).IsFalse();
        }
        var stale = await Dispatch("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/v","view":"document","body":{"document":{"base64":""},"metadata":{"epoch":999}}}
            """);
        await Assert.That(stale.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        var misplaced = await Dispatch("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/v","view":"document","body":{"document":{"base64":""},"metadata":{"rurl":"https://documents.example/not-used"}}}
            """);
        await Assert.That(misplaced.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");

        var reference = $$$"""
            {"operation":"replace","target":"{{{xid}}}","view":"document","flags":{"doc":true},"body":{"document":{"url":"{{{external}}}","contenttype":"text/plain"} } }
            """;
        references.Deny = true;
        var denied = await Dispatch(reference);
        await Assert.That(denied.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("forbidden");
        references.Deny = false;
        var stillBytes = await Dispatch("""{"operation":"read","target":"/gs/g/rs/r/versions/v","view":"document"}""");
        await Assert.That(stillBytes.GetProperty("result").GetProperty("value").GetProperty("document").GetProperty("base64")
            .GetString()).IsEqualTo("/wAK");
        var updated = (await Dispatch(reference)).GetProperty("result");
        await Assert.That(updated.TryGetProperty("location", out _) || updated.TryGetProperty("contentlocation", out _)).IsFalse();
        await Assert.That(updated.GetProperty("value").GetProperty("document").GetProperty("url").GetString()).IsEqualTo(external);
        await Assert.That(updated.GetProperty("value").GetProperty("metadata").TryGetProperty("rurl", out _)).IsFalse();
        await Assert.That(updated.GetProperty("value").GetProperty("metadata").GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(updated.GetProperty("value").GetProperty("metadata").GetProperty("name").GetString()).IsEqualTo("original");
        var empty = (await Dispatch("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/v","view":"document","flags":{"doc":true,"binary":true,"inline":["r"]},"body":{"document":{"base64":""},"metadata":{"description":null,"labels":{"keep":"after"}}}}
            """)).GetProperty("result").GetProperty("value");
        await Assert.That(empty.GetProperty("metadata").GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(empty.GetProperty("metadata").TryGetProperty("rbase64", out _)).IsFalse();
        await Assert.That(empty.GetProperty("metadata").TryGetProperty("contenttype", out _)).IsFalse();
        empty = empty.GetProperty("document");
        await Assert.That(empty.GetProperty("base64").GetString()).IsEqualTo("");
        await Assert.That(empty.TryGetProperty("url", out _)).IsFalse();
        var stored = (await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(xid + "$details")),
            new(caller))).Metadata!.RootElement;
        await Assert.That(stored.GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(stored.TryGetProperty("description", out _)).IsFalse();
        await Assert.That(stored.GetProperty("labels").GetRawText()).IsEqualTo("""{"keep":"after"}""");
        await Assert.That(stored.TryGetProperty("contenttype", out _)).IsFalse();
        var options = await Dispatch("""{"operation":"options","target":"/gs/g/rs/r/versions/v","view":"document"}""");
        await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read", "replace"])).IsTrue();
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.GetChildren("$events").Count()).IsEqualTo(3);
    }

    [Test]
    public async Task BrokerDocumentBearingVersionMetadataWritesPreserveBytesAndKeepOptionsScopedToView()
    {
        const string xid = "/gs/g/rs/r/versions/v";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test"));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""))
        }, persistence, new AllowPolicy());
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(xid + "$details"))
        {
            Metadata = RegistryJson.Parse("""{"name":"original","rbase64":"/wAK","contenttype":"application/octet-stream"}""")
        }, new(caller));
        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableDocumentReads = true,
            EnableMetadataReads = true,
            EnableMetadataWrites = true,
            EnableDocumentMetadataWrites = true
        };
        async ValueTask<JsonElement> Dispatch(string payload, bool enabled = true)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(
                MqttTestPacket.Request(s_request, System.Text.Encoding.UTF8.GetBytes(payload)), "tenant/registry", 23, 5,
                4096, new(), new(), static (_, _) => ValueTask.FromResult(true), new NoReadSource(),
                static _ => throw new InvalidOperationException("The selected source is the native Version route."),
                CancellationToken.None, versionDeletion: route with { EnableDocumentMetadataWrites = enabled },
                metadataBroker: s_broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, 4096, 3).Payload.Span).RootElement;
        }

        const string patch = """
            {"operation":"update","target":"/gs/g/rs/r/versions/v","body":{"name":"updated"}}
            """;
        var disabled = await Dispatch(patch, enabled: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var edited = (await Dispatch(patch)).GetProperty("result").GetProperty("value");
        await Assert.That(edited.GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(edited.TryGetProperty("document", out _) || edited.TryGetProperty("rbase64", out _)).IsFalse();
        var self = MqttNavigationAddress.Parse(edited.GetProperty("self").GetString()!);
        await Assert.That(self.Read.AuthoredTarget).IsEqualTo(xid);
        await Assert.That(self.Read.DocumentView).IsFalse();
        var replaced = (await Dispatch("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/v","body":{"name":"replaced"}}
            """)).GetProperty("result").GetProperty("value");
        await Assert.That(replaced.GetProperty("name").GetString()).IsEqualTo("replaced");
        var document = (await Dispatch("""
            {"operation":"read","target":"/gs/g/rs/r/versions/v","view":"document"}
            """)).GetProperty("result").GetProperty("value").GetProperty("document");
        await Assert.That(document.GetProperty("base64").GetString()).IsEqualTo("/wAK");
        foreach (var view in new[] { "metadata", "document" })
        {
            var options = await Dispatch($$"""{"operation":"options","target":"{{xid}}","view":"{{view}}"}""");
            string[] expected = view == "metadata" ? ["delete", "read", "replace", "update", "options"] : ["read", "options"];
            await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
                .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Order(StringComparer.Ordinal))).IsTrue();
        }

        const string delete = """{"operation":"delete","target":"/gs/g/rs/r/versions/v"}""";
        var deniedDelete = await Dispatch(delete, enabled: false);
        await Assert.That(deniedDelete.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var deleted = await Dispatch(delete);
        await Assert.That(deleted.GetProperty("result").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.Find(xid)).IsNull();
        await Assert.That(after.GetChildren("$events").Count()).IsEqualTo(4);
    }

    [Test]
    public async Task CorePrecommitPreparationFailureLeavesVersionAndOutboxUnchanged()
    {
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        }, persistence, new AllowPolicy());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-writer")], "test"));
        var native = MqttNativeRequest.Parse("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/new","body":{"name":"new Version"}}
            """u8, new());
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableMetadataWrites = true
        };
        ValueTask<byte[]> Execute(int limit) => MqttNativeResourceRoute.ExecuteAsync(configuration, caller, native, s_broker,
            s_request, 17, 5, limit, new(), CancellationToken.None);

        var rejected = await Assert.That(async () => await Execute(160)).Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("byte_limit");
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Find(native.AuthoredTarget)).IsNull();
            await Assert.That(snapshot.GetChildren("$events").Any()).IsFalse();
        }
        var frame = await Execute(4096);
        var reply = MqttPublishPacket.Decode(frame, frame.Length, 3);
        var transaction = reply.Properties.UserProperties.Single(static item => item.Key == "xregtxid").Value;
        await Assert.That(transaction).IsNotEmpty();
        var events = (await engine.ReadEventBatchesAsync(new(caller))).Single().Events.RootElement.EnumerateArray().ToArray();
        await Assert.That(events).IsNotEmpty();
        foreach (var item in events)
        {
            await Assert.That(item.GetProperty("xregtxid").GetString()).IsEqualTo(transaction);
            await Assert.That(item.GetProperty("data").GetProperty("txid").GetString()).IsEqualTo(transaction);
        }
        var result = RegistryJson.Parse(reply.Payload.Span).RootElement.GetProperty("result");
        await Assert.That(MqttNavigationAddress.Parse(result.GetProperty("contentlocation").GetString()!).Read.AuthoredTarget)
            .IsEqualTo(native.AuthoredTarget);
        using var committed = await persistence.ReadSnapshotAsync();
        await Assert.That(committed.Find(native.AuthoredTarget)).IsNotNull();
        await Assert.That(committed.GetChildren("$events").Count()).IsEqualTo(1);
    }

    [Test]
    public async Task NativeBridgeCannotBypassCoreVersionMutationPolicy()
    {
        var persistence = new InMemoryRegistryPersistence();
        var native = MqttNativeRequest.Parse("""
            {"operation":"replace","target":"/gs/g/rs/r/versions/new","body":{"name":"denied"}}
            """u8, new());
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
        }, persistence, new AllowPolicy(false));
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "denied-writer")], "test"));
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableMetadataWrites = true
        };
        var denied = await Assert.That(async () => await MqttNativeResourceRoute.ExecuteAsync(configuration, caller, native,
            s_broker, s_request, 17, 5, 4096, new(), CancellationToken.None)).Throws<RegistryException>();
        await Assert.That(denied!.Diagnostic.Code).IsEqualTo("forbidden");
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find(native.AuthoredTarget)).IsNull();
        await Assert.That(snapshot.GetChildren("$events").Any()).IsFalse();
    }

    [Test]
    public async Task BeforeCommitReplyFitsExactBoundAndCarriesNativeMetadataNavigation()
    {
        var result = Created();
        var prepared = Prepare(result, 4096);
        var exact = Prepare(result, prepared.Length);
        var tooSmall = await Assert.That(() => Prepare(result, prepared.Length - 1)).Throws<RegistryException>();
        await Assert.That(tooSmall!.Diagnostic.Code).IsEqualTo("byte_limit");
        var reply = MqttPublishPacket.Decode(exact, exact.Length, 2);
        var outcome = RegistryJson.Parse(reply.Payload.Span).RootElement.GetProperty("result");
        var location = MqttNavigationAddress.Parse(outcome.GetProperty("location").GetString()!);
        var contentLocation = MqttNavigationAddress.Parse(outcome.GetProperty("contentlocation").GetString()!);
        await Assert.That(location.Read.AuthoredTarget).IsEqualTo("/gs/g/rs/r/versions/new");
        await Assert.That(location.RequestTopic).IsEqualTo("tenant/registry");
        await Assert.That(contentLocation.Read.AuthoredTarget).IsEqualTo("/gs/g/rs/r/versions/new");
        await Assert.That(contentLocation.Read.DocumentView).IsFalse();
    }

    [Test]
    [Arguments("missing-entity")]
    [Arguments("missing-version")]
    [Arguments("wrong-version")]
    [Arguments("wrong-entity")]
    [Arguments("wrong-broker")]
    public async Task RequiredButUnrepresentableNavigationRejectsTheCandidate(string scenario)
    {
        var result = Created();
        result = scenario switch
        {
            "missing-entity" => result with { EntityLocation = null },
            "missing-version" => result with { VersionLocation = null },
            "wrong-version" => result with { VersionLocation = RegistryPath.Parse("/gs/g/rs/r") },
            "wrong-entity" => result with { EntityLocation = RegistryPath.Parse("/gs/g/rs") },
            _ => result
        };
        var failure = await Assert.That(() => MqttNativeMutationReply.Prepare(s_process, result,
                scenario == "wrong-broker" ? new Uri("https://broker.example.test") : s_broker,
                s_request, 17, 5, 4096, new()))
            .Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("unsupported_operation");
    }

    [Test]
    public async Task DocumentRequesterRejectsNoncanonicalBytesBeforeConnecting()
    {
        var reader = new MqttRegistryReader(s_broker, "tenant/registry", "client/reply");
        var malformed = RegistryJson.Parse("""{"base64":"AB=="}""");
        var rejected = await Assert.That(async () =>
            await reader.ReplaceVersionDocumentAsync(RegistryPath.Parse("/gs/g/rs/r/versions/v"), malformed))
            .Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("bad_request");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ExactVersionMutationReplyRejectsIncompleteOrMismatchedCreationNavigation(bool includeContentLocation)
    {
        const string xid = "/gs/g/rs/r/versions/v";
        const string self = "https://registry.example.test/catalog/gs/g/rs/r/versions/v";
        var reply = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WriteStartObject("value");
            writer.WriteString("xid", xid);
            writer.WriteString("versionid", "v");
            writer.WriteString("self", self);
            writer.WriteEndObject();
            writer.WriteString("location", self);
            if (includeContentLocation) { writer.WriteString("contentlocation", self + "-other"); }
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        var bytes = System.Text.Encoding.UTF8.GetBytes(reply.RootElement.GetRawText());
        var error = await Assert.That(() => MqttNativeMutationReply.ParseMetadataWrite(bytes, RegistryPath.Parse(xid), new()))
            .Throws<RegistryException>();
        await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments("v1", true)]
    [Arguments("V1", false)]
    public async Task NativeMutationReplyRequiresVersionIdToMatchItsXidCase(string versionId, bool valid)
    {
        const string xid = "/gs/g/rs/r/versions/v1";
        var target = RegistryPath.Parse(xid);
        var body = System.Text.Encoding.UTF8.GetBytes($$"""
            {"result":{"value":{"xid":"{{xid}}","versionid":"{{versionId}}","self":"#"} } }
            """);
        if (valid)
        {
            var result = MqttNativeMutationReply.ParseMetadataWrite(body, target, new(), documentProjection: true);
            await Assert.That(result.Result.GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo("v1");
        }
        else
        {
            var error = await Assert.That(() =>
                MqttNativeMutationReply.ParseMetadataWrite(body, target, new(), documentProjection: true))
                .Throws<RegistryException>();
            await Assert.That(error!.Diagnostic.Code).IsEqualTo("invalid_package");
        }
    }

    [Test]
    public async Task DeleteReplyContainsOnlyNullAndNeverCreationNavigation()
    {
        var request = MqttNativeRequest.Parse("""{"operation":"delete","target":"/gs/g/rs/r"}"""u8, new());
        var result = new MqttNativeMutationResult(RegistryJson.Parse("null").RootElement, false, false);
        var frame = MqttNativeMutationReply.Prepare(request, result, s_broker, s_request, 17, 5, 4096, new());
        var reply = MqttPublishPacket.Decode(frame, frame.Length, 2);
        var success = RegistryJson.Parse(reply.Payload.Span).RootElement.GetProperty("result");
        await Assert.That(success.GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(success.EnumerateObject().Count()).IsEqualTo(1);
    }

    private static MqttNativeMutationResult Created() => new(
        RegistryJson.Parse("""{"versionid":"new"}""").RootElement, true, true,
        RegistryPath.Parse("/gs/g/rs/r/versions/new$details"), RegistryPath.Parse("/gs/g/rs/r/versions/new$details"));

    private static byte[] Prepare(MqttNativeMutationResult result, int limit) =>
        MqttNativeMutationReply.Prepare(s_process, result, s_broker, s_request, 17, 5, limit, new());

    private sealed class AllowPolicy(bool allowed = true) : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(allowed);
    }

    private sealed class DocumentReferencePolicy : IRegistryDocumentReferencePolicy
    {
        internal bool Deny { get; set; }

        public ValueTask AuthorizeAsync(ClaimsPrincipal caller, Uri reference, CancellationToken cancellationToken = default)
        {
            if (Deny)
            {
                throw new RegistryException(new("forbidden", "", "Document reference not authorized."));
            }
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class ModelOnlySource : IFederationReadSource
    {
        public RegistryModel Model { get; } = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}
            """));
        public NativeRegistryContext Context => throw new InvalidOperationException("Unexpected source access.");
        public JsonElement Capabilities => throw new InvalidOperationException("Unexpected source access.");
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Model inspection must not issue any source reads.");
    }

    private sealed class NoReadSource : IFederationReadSource
    {
        public NativeRegistryContext Context => throw new InvalidOperationException("Unexpected source access.");
        public JsonElement Capabilities => throw new InvalidOperationException("Unexpected source access.");
        public RegistryModel Model => throw new InvalidOperationException("Unexpected source access.");
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected source access.");
    }

    [Test]
    [Arguments("/gs/g/rs/r", false, true)]
    [Arguments("/gs/g/rs/r", false, false)]
    [Arguments("/gs/g/rs/r", true, false)]
    [Arguments("/gs/g/rs/r/versions/v", false, true)]
    [Arguments("/gs/g/rs/r/versions/v", false, false)]
    [Arguments("/gs/g/rs/r/versions/v", true, false)]
    public async Task MqttDispatchDocumentApplicabilityBeforeSwitches(string xid, bool hasDocument, bool enabled)
    {
        var fixture = new MqttDispatchFixture(hasDocument);
        var resource = RegistryPath.Parse(xid).Kind == RegistryPathKind.Resource;
        var route = fixture.Route with
        {
            EnableResourceReads = !resource || enabled,
            EnableResourceMutations = !resource || enabled,
            EnableDocumentReads = resource || enabled,
            EnableDocumentWrites = resource || enabled,
            EnableMetadataReads = true
        };
        foreach (var operation in new[] { "options", "replace" })
        {
            var reply = await MqttDispatchFixture.Send("document/" + operation + xid,
                operation == "options" ? "{}" : MqttDispatchFixture.Replacement, new NoReadSource(), route);
            await Assert.That(reply.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo(hasDocument ? "unsupported_operation" : "bad_request");
        }
        await Assert.That(fixture.Resolutions).IsEqualTo(2);
        await fixture.AssertUnchanged(xid);
    }

    [Test]
    [Arguments(false, true, true, null, null)]
    [Arguments(true, false, false, "options,read", "options,read")]
    [Arguments(true, true, false, "options,read,replace", "options,read")]
    [Arguments(true, false, true, "options,read", "delete,options,read,replace,update")]
    public async Task MqttDispatchAuthorizedVersionOptions(bool reads, bool writes, bool metadataWrites,
        string? document, string? metadata)
    {
        const string xid = "/gs/g/rs/r/versions/v";
        var fixture = new MqttDispatchFixture(true);
        var route = fixture.Route with
        {
            EnableMetadataReads = true,
            EnableMetadataWrites = true,
            EnableDocumentReads = reads,
            EnableDocumentWrites = writes,
            EnableDocumentMetadataWrites = metadataWrites
        };
        await Check("document/options", document);
        await Check("options", metadata);
        await fixture.AssertUnchanged(xid);

        async Task Check(string topic, string? expected)
        {
            var before = fixture.Resolutions;
            var reply = await MqttDispatchFixture.Send(topic + xid, "{}", new NoReadSource(), route);
            await Assert.That(fixture.Resolutions).IsEqualTo(before + 1);
            if (expected is null)
            {
                await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
                return;
            }
            var operations = reply.GetProperty("result").GetProperty("value").GetProperty("operations");
            await Assert.That(operations.EnumerateArray().Select(item => item.GetString()).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Split(','))).IsTrue();
        }
    }

    [Test]
    [Arguments("replace/gs/g/rs/r", """{"epoch":0}""")]
    [Arguments("update/gs/g/rs/r/versions/v", """{"epoch":0}""")]
    [Arguments("upsert/gs/g/rs/r", """{"epoch":0,"versionid":"v"}""")]
    [Arguments("update/gs/g/rs", """{"r":{"epoch":0}}""")]
    [Arguments("delete/gs/g/rs", """{"r":{"meta":{"epoch":0}}}""")]
    [Arguments("document/replace/gs/g/rs/r/versions/v", """{"metadata":{"epoch":0},"document":{"base64":"AQ=="}}""")]
    public async Task EpochFlagNeverCompetesWithBodyPreconditions(string topic, string body)
    {
        var fixture = new MqttDispatchFixture(topic.StartsWith("document/", StringComparison.Ordinal));
        var reply = await MqttDispatchFixture.Send(topic, $$$"""{"flags":{"epoch":42},"body":{{{body}}}}""",
            new NoReadSource(), fixture.Route);
        await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_flag");
        await Assert.That(reply.TryGetProperty("result", out _)).IsFalse();
        await Assert.That(fixture.Resolutions).IsZero();
        await fixture.AssertUnchanged("/gs/g");
    }

    [Test]
    public async Task NestedMetadataMutationsDistinguishOmissionNullAndReplacement()
    {
        var fixture = new MqttDispatchFixture(false);
        var route = fixture.Route with
        {
            EnableMetadataReads = true, EnableDocumentReads = true, EnableResourceReads = true,
            EnableGroupReads = true, EnableGroupMutations = true, EnableResourceUpsert = true
        };
        async Task<JsonElement> Send(string topic, string arguments)
        {
            var reply = await MqttDispatchFixture.Send(topic, arguments, new NoReadSource(), route);
            await Assert.That(reply.TryGetProperty("error", out _)).IsFalse().Because(reply.GetRawText());
            return reply.GetProperty("result").GetProperty("value");
        }
        const string resource = "/gs/g/rs/r";
        await Send("upsert/gs/g", """
            {"body":{"rs":{"r":{"name":"first","description":"retain","labels":{"a":"one","b":"two"}}}}}
            """);
        var first = await Send("read" + resource, "{}");
        await Assert.That(first.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Send("update/gs/g", """
            {"body":{"rs":{"r":{"name":null,"labels":{"b":"changed"}}}}}
            """);
        var updated = await Send("read" + resource, "{}");
        await Assert.That(updated.TryGetProperty("name", out _)).IsFalse();
        await Assert.That(updated.GetProperty("description").GetString()).IsEqualTo("retain");
        await Assert.That(updated.GetProperty("labels").GetRawText()).IsEqualTo("""{"b":"changed"}""");
        var replaced = await Send("upsert" + resource, """{"body":{"versionid":"1","name":"replaced"}}""");
        await Assert.That(replaced.GetProperty("versionid").GetString()).IsEqualTo("1");
        await Assert.That(replaced.TryGetProperty("description", out _) || replaced.TryGetProperty("labels", out _)).IsFalse();
        var assigned = await Send("upsert" + resource, """{"body":{"name":"assigned"}}""");
        await Assert.That(assigned.GetProperty("versionid").GetString()).IsEqualTo("2");
        var retained = await Send("read" + resource + "/versions/1", "{}");
        await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("replaced");
    }

    internal sealed class MqttDispatchFixture
    {
        internal const string Replacement = """{"body":{"document":{"base64":"/wAK"}}}""";
        private readonly InMemoryRegistryPersistence _store = new();
        internal ClaimsPrincipal Alice { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "test"));
        internal MqttVersionDeletion Route { get; }
        internal int Resolutions { get; private set; }

        internal MqttDispatchFixture(bool hasDocument)
        {
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(hasDocument
                    ? """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""
                    : """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            }, _store, new AllowPolicy());
            Route = new(engine, (_, _) =>
            {
                Resolutions++;
                return ValueTask.FromResult<ClaimsPrincipal?>(Alice);
            });
        }

        internal static async Task<JsonElement> Send(string suffix, string arguments, IFederationReadSource source,
            MqttVersionDeletion? route = null, bool modelReads = false)
        {
            var packet = new MqttPublishPacket(s_request with { Topic = s_request.Topic + "/" + suffix },
                42, false, System.Text.Encoding.UTF8.GetBytes(arguments));
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(packet, s_request.Topic, 23, 5,
                4096, new(), new(), static (_, _) => ValueTask.FromResult(true), source, static _ => "source",
                CancellationToken.None, enableNativeModelReads: modelReads, versionDeletion: route, metadataBroker: s_broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, 4096, 3).Payload.Span).RootElement;
        }

        internal async Task AssertUnchanged(string xid)
        {
            using var snapshot = await _store.ReadSnapshotAsync();
            await Assert.That(snapshot.Find(xid)).IsNull();
            await Assert.That(snapshot.GetChildren("$events").Any()).IsFalse();
        }
    }
}
