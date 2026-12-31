// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativeGroupReadTests
{
    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task GroupCollectionAndMixedResourceNavigationAreRetrievableWithoutPagination(bool enableGroupReads, bool configureDiscoveryPeer)
    {
        const string authoredUrl = "https://registry.example.test/catalog/not-navigation";
        const string discoveryPeer = "https://peer.example.test/registry";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "reader")], "test"));
        var policy = new AllowReadWrite();
        var effectiveModel = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"gs":{"singular":"g","attributes":{"outsideurl":{"type":"uri"}},"resources":{
                "rs":{"singular":"r","hasdocument":false},"docs":{"singular":"item","hasdocument":true}}}}}
            """));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = effectiveModel,
            QueryLimits = new() { MaxPageRecords = 1 },
            AllowCapabilityUpdates = true,
            DiscoveryRegistries = configureDiscoveryPeer ? [new Uri(discoveryPeer)] : []
        }, new InMemoryRegistryPersistence(), policy);
        var context = new RegistryOperationContext(caller);
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":true,"shortself":true}""")
        }, context);
        foreach (var id in new[] { "a", "b" })
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/" + id))
            {
                Metadata = RegistryJson.Parse($$"""{"outsideurl":"{{authoredUrl}}","name":"{{(id == "a" ? "zulu" : "alpha")}}"}""")
            }, context);
        }
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/a/rs/r/versions/v"))
        {
            Metadata = RegistryJson.Parse("""{"name":"record"}""")
        }, context);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/gs/a/docs/d/versions/v$details"))
        {
            Metadata = RegistryJson.Parse("""{"name":"document","itembase64":"AAE="}""")
        }, context);

        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableDocumentReads = true,
            EnableResourceReads = true,
            EnableGroupReads = enableGroupReads,
            EnableRegistryReads = enableGroupReads,
            EnableRegistryServiceReads = enableGroupReads
        };
        var broker = new Uri("mqtts://broker.example.test:8884");
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var pagination = configureDiscoveryPeer
            ? new MqttPaginationRoute(new MqttNativePagination(engine), (_, _) =>
                ValueTask.FromResult<MqttPaginationCaller?>(new(caller, "reader"))) : null;
        async ValueTask<JsonElement> Dispatch(string target, string operation = "read", string? surface = null,
            string? flags = null, int maxPacket = 8192, string? page = null)
        {
            var input = Encoding.UTF8.GetBytes(RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("operation", operation);
                writer.WriteString("target", target);
                if (surface is not null) { writer.WriteString("surface", surface); }
                if (flags is not null)
                {
                    writer.WritePropertyName("flags");
                    writer.WriteRawValue(flags);
                }
                if (page is not null)
                {
                    writer.WritePropertyName("page");
                    writer.WriteRawValue(page);
                }
                writer.WriteEndObject();
            }).RootElement.GetRawText());
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, input),
                envelope.Topic, 23, 5, maxPacket, new(), new(), static (_, _) => ValueTask.FromResult(true),
                operation == "capabilities" ? new CoreCapabilitiesSource(engine, context, effectiveModel) : new NoReadSource(),
                static _ => "local", CancellationToken.None, versionDeletion: route, metadataBroker: broker, pagination: pagination);
            var payload = MqttPublishPacket.Decode(exchange.Reply!, maxPacket, 2).Payload;
            if (surface is "export" or "discovery")
            {
                _ = MqttNativeReadReply.Parse(payload.Span, MqttNativeRequest.Parse(input, new()), new());
            }
            return RegistryJson.Parse(payload.Span).RootElement;
        }

        if (!enableGroupReads)
        {
            await Assert.That((await Dispatch("/", "options")).GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_operation");
            await Assert.That((await Dispatch("/gs")).GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_operation");
            await Assert.That((await Dispatch("/", surface: "discovery")).GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_operation");
            return;
        }
        var root = await Dispatch("/");
        var rootMetadata = root.GetProperty("result").GetProperty("value");
        var rootSelf = MqttNavigationAddress.Parse(rootMetadata.GetProperty("self").GetString()!);
        await Assert.That(rootSelf.Read.AuthoredTarget).IsEqualTo("/");
        var groupCollection = MqttNavigationAddress.Parse(rootMetadata.GetProperty("gsurl").GetString()!);
        await Assert.That(groupCollection.Read.AuthoredTarget).IsEqualTo("/gs");
        var groups = await Dispatch(groupCollection.Read.AuthoredTarget);
        var result = groups.GetProperty("result");
        await Assert.That(result.TryGetProperty("page", out _)).IsFalse();
        await Assert.That(result.GetProperty("order").EnumerateArray().Select(id => id.GetString())
            .SequenceEqual(result.GetProperty("value").EnumerateObject().Select(member => member.Name))).IsTrue();
        await Assert.That(result.GetProperty("value").EnumerateObject().Select(static member => member.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(["a", "b"])).IsTrue();
        var a = result.GetProperty("value").GetProperty("a");
        var group = MqttNavigationAddress.Parse(a.GetProperty("self").GetString()!);
        await Assert.That(group.Read.AuthoredTarget).IsEqualTo("/gs/a");
        var groupMetadata = (await Dispatch(group.Read.AuthoredTarget)).GetProperty("result").GetProperty("value");
        await Assert.That(groupMetadata.GetProperty("outsideurl").GetString()).IsEqualTo(authoredUrl);
        var collectionsOnly = (await Dispatch(group.Read.AuthoredTarget, flags: """{"collections":true}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(collectionsOnly.EnumerateObject().Select(static member => member.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(["docs", "rs"])).IsTrue();
        foreach (var (collection, id) in new[] { ("rs", "r"), ("docs", "d") })
        {
            var children = MqttNavigationAddress.Parse(groupMetadata.GetProperty(collection + "url").GetString()!);
            await Assert.That(children.Read.AuthoredTarget).IsEqualTo("/gs/a/" + collection);
            var members = (await Dispatch(children.Read.AuthoredTarget)).GetProperty("result").GetProperty("value");
            var member = MqttNavigationAddress.Parse(members.GetProperty(id).GetProperty("self").GetString()!);
            await Assert.That(member.Read.AuthoredTarget).IsEqualTo("/gs/a/" + collection + "/" + id);
            var resource = (await Dispatch(member.Read.AuthoredTarget)).GetProperty("result").GetProperty("value");
            await Assert.That(resource.GetProperty("self").GetString()).IsEqualTo(members.GetProperty(id).GetProperty("self").GetString());
        }
        foreach (var target in new[] { "/gs", "/gs/a/rs", "/gs/a/rs/r/versions" })
        {
            var ordinary = (await Dispatch(target)).GetProperty("result");
            var negotiated = (await Dispatch(target, flags: """{"specversion":"1.0.42-RC4"}""")).GetProperty("result");
            await Assert.That(negotiated.GetRawText()).IsEqualTo(ordinary.GetRawText());
            var unsupportedVersion = await Dispatch(target, flags: """{"specversion":"2.0"}""");
            await Assert.That(unsupportedVersion.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_specversion");
        }
        var options = await Dispatch("/gs/not-created", "options");
        await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read"])).IsTrue();
        foreach (var (target, surface) in new (string Target, string? Surface)[]
            { ("/gs/not-created", null), ("/gs", null), ("/gs/a/rs", null), ("/gs/a/rs/r/versions", null), ("/", "model") })
        {
            var ordinary = await Dispatch(target, "options", surface);
            var negotiated = await Dispatch(target, "options", surface, """{"specversion":"1.0.42-RC4"}""");
            await Assert.That(negotiated.GetProperty("result").GetRawText())
                .IsEqualTo(ordinary.GetProperty("result").GetRawText());
            var unsupportedVersion = await Dispatch(target, "options", surface, """{"specversion":"2.0"}""");
            await Assert.That(unsupportedVersion.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_specversion");
        }

        var exported = (await Dispatch("/", surface: "export")).GetProperty("result").GetProperty("value");
        await Assert.That(exported.GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(exported.GetProperty("gsurl").GetString()).IsEqualTo("#/gs");
        await Assert.That(exported.GetProperty("modelsource").ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(exported.GetProperty("capabilities").ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(exported.GetProperty("gs").GetProperty("a").GetProperty("outsideurl").GetString()).IsEqualTo(authoredUrl);
        var narrowed = (await Dispatch("/", surface: "export", flags: """{"inline":["gs"]}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(narrowed.TryGetProperty("modelsource", out _) || narrowed.TryGetProperty("capabilities", out _)).IsFalse();
        await Assert.That(narrowed.GetProperty("gs").GetProperty("a").GetProperty("self").GetString()).IsEqualTo("#/gs/a");
        var equivalent = (await Dispatch("/", flags: """{"doc":true,"inline":["*","capabilities","modelsource"]}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(equivalent.GetRawText()).IsEqualTo(exported.GetRawText());
        var exportOptions = await Dispatch("/", "options", "export");
        await Assert.That(exportOptions.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read"])).IsTrue();

        var limitedModel = await Dispatch("/", surface: "model", maxPacket: 192);
        await Assert.That(limitedModel.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        var model = (await Dispatch("/", surface: "model", maxPacket: 65536)).GetProperty("result").GetProperty("value");
        await Assert.That(model.GetProperty("groups").GetProperty("gs").GetProperty("resources").TryGetProperty("docs", out _)).IsTrue();
        var modelSource = (await Dispatch("/", surface: "modelsource")).GetProperty("result").GetProperty("value");
        foreach (var surface in new[] { "model", "modelsource", "capabilities", "capabilitiesoffered", "discovery" })
        {
            var unflagged = (await Dispatch("/", surface: surface, maxPacket: 65536)).GetProperty("result");
            var negotiated = (await Dispatch("/", surface: surface, flags: """{"specversion":"1.0.42-RC4"}""",
                maxPacket: 65536)).GetProperty("result");
            await Assert.That(negotiated.GetRawText()).IsEqualTo(unflagged.GetRawText());
            var unsupportedVersion = await Dispatch("/", surface: surface, flags: """{"specversion":"2.0"}""");
            await Assert.That(unsupportedVersion.GetProperty("error").GetProperty("code").GetString())
                .IsEqualTo("unsupported_specversion");
        }
        var unsupportedProjection = await Dispatch("/", surface: "model", flags: """{"specversion":"1.0-rc4","doc":true}""");
        await Assert.That(unsupportedProjection.GetProperty("error").GetProperty("code").GetString())
            .IsEqualTo("unsupported_operation");
        await Assert.That(modelSource.GetRawText()).IsEqualTo(exported.GetProperty("modelsource").GetRawText());
        var capabilities = (await Dispatch("/", surface: "capabilities")).GetProperty("result").GetProperty("value");
        await Assert.That(exported.GetProperty("capabilities").GetRawText()).IsEqualTo(capabilities.GetRawText());
        var enabledFlags = capabilities.GetProperty("flags").EnumerateArray().Select(static flag => flag.GetString()!).ToArray();
        await Assert.That(enabledFlags.Contains("limit") && enabledFlags.Contains("filter") && enabledFlags.Contains("sort"))
            .IsEqualTo(pagination is not null);
        await Assert.That(enabledFlags.Contains("ignore") && enabledFlags.Contains("setdefaultversionid")).IsTrue();
        await Assert.That(capabilities.GetProperty("pagination").GetBoolean()).IsEqualTo(pagination is not null);
        await Assert.That(capabilities.GetProperty("shortself").GetBoolean()).IsFalse();
        await Assert.That(capabilities.GetProperty("available").GetProperty("modelsource").GetProperty("mutable").GetBoolean())
            .IsFalse();
        var offered = (await Dispatch("/", surface: "capabilitiesoffered", maxPacket: 65536)).GetProperty("result").GetProperty("value");
        var offeredFlags = offered.GetProperty("flags").GetProperty("enum").EnumerateArray().Select(static flag => flag.GetString()!).ToArray();
        await Assert.That(offeredFlags.Order(StringComparer.Ordinal)
            .SequenceEqual(enabledFlags.Order(StringComparer.Ordinal))).IsTrue();
        await Assert.That(offered.GetProperty("shortself").GetProperty("enum").EnumerateArray().Single().GetBoolean()).IsFalse();
        var coreCapabilities = (await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/capabilities")), context))
            .Metadata!.RootElement;
        await Assert.That(coreCapabilities.GetProperty("pagination").GetBoolean()).IsTrue();
        await Assert.That(coreCapabilities.GetProperty("shortself").GetBoolean()).IsTrue();
        await Assert.That(coreCapabilities.GetProperty("flags").EnumerateArray().Any(static flag => flag.GetString() == "ignore")).IsTrue();
        if (pagination is not null)
        {
            var first = (await Dispatch("/gs", page: """{"limit":1}""")).GetProperty("result");
            await Assert.That(first.GetProperty("order")[0].GetString()).IsEqualTo("a");
            var firstGroup = first.GetProperty("value").GetProperty("a");
            var href = MqttNavigationAddress.Parse(firstGroup.GetProperty("self").GetString()!);
            await Assert.That((await Dispatch(href.Read.AuthoredTarget)).GetProperty("result").GetProperty("value")
                .GetProperty("xid").GetString()).IsEqualTo("/gs/a");
            await Assert.That(MqttNavigationAddress.Parse(firstGroup.GetProperty("rsurl").GetString()!).Read.AuthoredTarget)
                .IsEqualTo("/gs/a/rs");
            var cursor = first.GetProperty("page").GetProperty("links").EnumerateArray()
                .Single(link => link.GetProperty("rel").GetString() == "next").GetProperty("cursor").GetString()!;
            var continuation = $$"""{"cursor":"{{cursor}}"}""";
            var second = (await Dispatch("/gs", flags: "{}", page: continuation)).GetProperty("result");
            await Assert.That(second.GetProperty("order")[0].GetString()).IsEqualTo("b");
            var changedView = await Dispatch("/gs", flags: """{"doc":true}""", page: continuation);
            await Assert.That(changedView.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
            var filteredGroup = (await Dispatch("/gs", flags: """{"filter":[["rs.name=record"]]}""", page: """{"limit":1}"""))
                .GetProperty("result").GetProperty("value").GetProperty("a");
            await Assert.That(filteredGroup.GetProperty("docscount").GetInt32()).IsEqualTo(0);
            var docsAddress = MqttNavigationAddress.Parse(filteredGroup.GetProperty("docsurl").GetString()!);
            await Assert.That((await Dispatch(docsAddress.Read.AuthoredTarget)).GetProperty("result").GetProperty("value")
                .TryGetProperty("d", out _)).IsTrue();

            await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
            {
                Metadata = RegistryJson.Parse("""{"pagination":false}""")
            }, context);
            var changed = (await Dispatch("/", surface: "capabilities")).GetProperty("result").GetProperty("value");
            await Assert.That(changed.GetProperty("pagination").GetBoolean()).IsFalse();
            var flags = changed.GetProperty("flags").EnumerateArray().Select(static flag => flag.GetString()!).ToArray();
            await Assert.That(flags.Contains("limit")).IsFalse();
            await Assert.That(flags.Contains("sort") && flags.Contains("filter")).IsTrue();
            var unpaged = (await Dispatch("/gs", flags: """{"sort":"gid=desc"}"""))
                .GetProperty("result");
            await Assert.That(unpaged.TryGetProperty("page", out _)).IsFalse();
            await Assert.That(string.Join(",", unpaged.GetProperty("order").EnumerateArray().Select(static id => id.GetString())))
                .IsEqualTo("b,a");
            foreach (var (sort, expected) in new[] { ("name", "b,a"), ("name=asc", "b,a"), ("name=desc", "a,b") })
            {
                var sorted = (await Dispatch("/gs", flags: $$"""{"sort":"{{sort}}"}""")).GetProperty("result");
                await Assert.That(string.Join(",", sorted.GetProperty("order").EnumerateArray().Select(static id => id.GetString())))
                    .IsEqualTo(expected);
            }
            var unpagedChild = MqttNavigationAddress.Parse(unpaged.GetProperty("value").GetProperty("a")
                .GetProperty("rsurl").GetString()!);
            await Assert.That(unpagedChild.Read.AuthoredTarget).IsEqualTo("/gs/a/rs");
            var filtered = (await Dispatch("/gs/a/docs", flags: """{"filter":[["name=document"]]}"""))
                .GetProperty("result").GetProperty("value");
            await Assert.That(filtered.EnumerateObject().Select(static item => item.Name).SequenceEqual(["d"])).IsTrue();
            var oversizedQuery = await Dispatch("/gs", flags: """{"sort":"gid=desc"}""", maxPacket: 192);
            await Assert.That(oversizedQuery.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        }
        else
        {
            var unsupportedQuery = await Dispatch("/gs", flags: """{"sort":"gid=desc"}""");
            await Assert.That(unsupportedQuery.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        }
        var discovered = (await Dispatch("/", surface: "discovery")).GetProperty("result").GetProperty("value");
        var entry = discovered.GetProperty("registries").EnumerateArray().Single().GetString()!;
        if (configureDiscoveryPeer)
        {
            await Assert.That(entry).IsEqualTo(discoveryPeer);
        }
        else
        {
            await Assert.That(entry).IsEqualTo(rootMetadata.GetProperty("self").GetString());
            var address = MqttNavigationAddress.Parse(entry);
            await Assert.That((await Dispatch(address.Read.AuthoredTarget)).GetProperty("result").GetProperty("value").GetRawText())
                .IsEqualTo(rootMetadata.GetRawText());
        }
        policy.DenyModelSource = true;
        foreach (var operation in new[] { "read", "options" })
        {
            var denied = await Dispatch("/", operation, "modelsource");
            await Assert.That(denied.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("forbidden");
        }
    }

    [Test]
    [Arguments("update", """["DOC","INLINE"]""", null)]
    [Arguments("replace", """["inline","DoC"]""", null)]
    [Arguments("update", """["doc","doc"]""", "capability_value")]
    [Arguments("replace", """["DOC","inline","DoC"]""", "capability_value")]
    [Arguments("update", """["inline","doc","INLINE"]""", "capability_value")]
    [Arguments("update", """["DoC","*"]""", "capability_wildcard")]
    [Arguments("replace", """["doc","DoC","*"]""", "capability_wildcard")]
    [Arguments("update", """[false,"DOC"]""", "capability_value")]
    public async Task CapabilityFlagsAreUniqueBeforeRemovingTheMqttDocumentView(string action, string flags, string? error)
    {
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{}}""")),
            AllowCapabilityUpdates = true
        }, persistence, new AllowReadWrite());
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableDocumentReads = true,
            EnableResourceReads = true,
            EnableGroupReads = true,
            EnableRegistryReads = true,
            EnableRegistryServiceReads = true,
            EnableCapabilityMutations = true
        };
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var payload = $$$"""
            {"operation":"{{{action}}}","target":"/","surface":"capabilities","body":{"flags":{{{flags}}}}}
            """;
        using var before = await persistence.ReadSnapshotAsync();
        var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(
            MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(payload)), envelope.Topic, 23, 5, 8192,
            new(), new(), static (_, _) => ValueTask.FromResult(true), new NoReadSource(), static _ => "local",
            CancellationToken.None, versionDeletion: configuration, metadataBroker: new Uri("mqtts://broker.example.test:8884"));
        var reply = RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, 8192, 3).Payload.Span).RootElement;
        if (error is not null)
        {
            await Assert.That(reply.GetProperty("error").GetProperty("code").GetString()).IsEqualTo(error);
            using var after = await persistence.ReadSnapshotAsync();
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
            return;
        }

        var projected = reply.GetProperty("result").GetProperty("value").GetProperty("flags");
        await Assert.That(projected.GetRawText()).IsEqualTo("""["inline","doc"]""");
        var core = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/capabilities")), new(caller));
        await Assert.That(core.Metadata!.RootElement.GetProperty("flags").GetRawText()).IsEqualTo("""["inline"]""");
    }

    [Test]
    public async Task OwnerMutationsReturnProcessedMembersAndKeepServiceWritesSeparate()
    {
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var persistence = new InMemoryRegistryPersistence();
        var policy = new AllowReadWrite();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}""")),
            AllowCapabilityUpdates = true
        }, persistence, policy);
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableDocumentReads = true,
            EnableResourceReads = true,
            EnableGroupReads = true,
            EnableRegistryReads = true,
            EnableRegistryServiceReads = true,
            EnableGroupMutations = true,
            EnableCollectionMutations = true,
            EnableRegistryMutations = true,
            EnableModelSourceMutation = true,
            EnableCapabilityMutations = true
        };
        var broker = new Uri("mqtts://broker.example.test:8884");
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        async ValueTask<JsonElement> Dispatch(string payload, int maxPacket = 8192, bool enabled = true)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(payload)),
                envelope.Topic, 23, 5, maxPacket, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => "local", CancellationToken.None, versionDeletion: configuration with
                {
                    EnableGroupMutations = enabled,
                    EnableRegistryMutations = enabled,
                    EnableModelSourceMutation = enabled,
                    EnableCapabilityMutations = enabled
                }, metadataBroker: broker);
            var reply = MqttPublishPacket.Decode(exchange.Reply!, maxPacket, 3).Payload;
            var request = MqttNativeRequest.Parse(Encoding.UTF8.GetBytes(payload), new());
            if (request.Surface is null && request.Operation != "options")
            {
                _ = MqttNativeMutationReply.ParseContainerMutation(reply.Span, request, new());
            }
            return RegistryJson.Parse(reply.Span).RootElement;
        }

        const string replace = """{"operation":"replace","target":"/gs/a","flags":{"doc":true},"body":{"name":"original"}}""";
        var disabled = await Dispatch(replace, enabled: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var oversized = await Dispatch(replace, maxPacket: 192);
        await Assert.That(oversized.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find("/gs/a")).IsNull();
            await Assert.That(before.GetChildren("$events").Any()).IsFalse();
        }
        var created = (await Dispatch(replace)).GetProperty("result");
        var address = MqttNavigationAddress.Parse(created.GetProperty("location").GetString()!);
        await Assert.That(address.Read.AuthoredTarget).IsEqualTo("/gs/a");
        await Assert.That(created.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
        var registry = (await Dispatch("""{"operation":"upsert","target":"/","flags":{"doc":true},"body":{"gs":{"b":{"name":"second"}}}}"""))
            .GetProperty("result").GetProperty("value").GetProperty("gs");
        await Assert.That(registry.EnumerateObject().Select(static member => member.Name).SequenceEqual(["b"])).IsTrue();
        await Assert.That(registry.GetProperty("b").GetProperty("self").GetString()).IsEqualTo("#/gs/b");
        await Dispatch("""{"operation":"upsert","target":"/gs/a","body":{"rs":{"first":{"name":"first"}}}}""");
        var group = (await Dispatch("""{"operation":"upsert","target":"/gs/a","flags":{"doc":true},"body":{"rs":{"second":{"name":"second"}}}}"""))
            .GetProperty("result").GetProperty("value").GetProperty("rs");
        await Assert.That(group.EnumerateObject().Select(static member => member.Name).SequenceEqual(["second"])).IsTrue();
        await Assert.That(group.GetProperty("second").GetProperty("self").GetString()).IsEqualTo("#/rs/second");
        var collection = (await Dispatch("""{"operation":"upsert","target":"/gs/a/rs","flags":{"doc":true},"body":{"third":{"name":"third"}}}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(collection.EnumerateObject().Select(static member => member.Name).SequenceEqual(["third"])).IsTrue();
        await Assert.That(collection.GetProperty("third").GetProperty("self").GetString()).IsEqualTo("#/third");
        var refused = await Dispatch("""{"operation":"update","target":"/","body":{"capabilities":{"pagination":true}}}""");
        await Assert.That(refused.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var coreCapabilities = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/capabilities")), new(caller));
        await Assert.That(coreCapabilities.Metadata!.RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        foreach (var operation in new[] { "update", "replace" })
        {
            var rootMutation = (await Dispatch($$$"""
                {"operation":"{{{operation}}}","target":"/","flags":{"doc":true},"body":{"description":"{{{operation}}}"}}
                """)).GetProperty("result");
            await Assert.That(rootMutation.GetProperty("value").GetProperty("description").GetString()).IsEqualTo(operation);
            await Assert.That(rootMutation.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
            await Assert.That(rootMutation.TryGetProperty("location", out _)).IsFalse();
        }
        var updated = (await Dispatch("""{"operation":"update","target":"/gs/a","body":{"name":"updated"}}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(updated.GetProperty("name").GetString()).IsEqualTo("updated");
        var projected = (await Dispatch("""
            {"operation":"update","target":"/gs/a","flags":{"doc":true,"collections":true},"body":{"name":"projected"}}
            """)).GetProperty("result").GetProperty("value");
        await Assert.That(projected.EnumerateObject().Select(static member => member.Name).SequenceEqual(["rs"])).IsTrue();
        await Assert.That(projected.GetProperty("rs").GetProperty("first").GetProperty("self").GetString())
            .IsEqualTo("#/rs/first");
        var projectedCreate = (await Dispatch("""
            {"operation":"replace","target":"/gs/c","flags":{"collections":true},"body":{"name":"new group"}}
            """)).GetProperty("result");
        await Assert.That(projectedCreate.GetProperty("value").GetProperty("rs").EnumerateObject().Any()).IsFalse();
        await Assert.That(MqttNavigationAddress.Parse(projectedCreate.GetProperty("location").GetString()!)
            .Read.AuthoredTarget).IsEqualTo("/gs/c");
        foreach (var target in new[] { "/", "/gs/a" })
        {
            var options = await Dispatch($$"""{"operation":"options","target":"{{target}}"}""");
            string[] expected = target == "/" ? ["read", "replace", "update", "upsert", "options"]
                : ["read", "replace", "update", "upsert", "delete", "options"];
            await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
                .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
                .SequenceEqual(expected.Order(StringComparer.Ordinal))).IsTrue();
        }
        var deleted = await Dispatch("""{"operation":"delete","target":"/gs/a"}""");
        await Assert.That(deleted.GetProperty("result").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        using (var snapshot = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(snapshot.Find("/gs/a")).IsNull();
            await Assert.That(snapshot.Find("/gs/b")).IsNotNull();
        }

        const string modelWrite = """
            {"operation":"replace","target":"/","surface":"modelsource","flags":{"specversion":"1.0-rc4"},"body":{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}},"entries":{"singular":"entry","description":"An additional collection published through the native model source mutation."}}}}
            """;
        const string modelRead = """{"operation":"read","target":"/","surface":"modelsource"}""";
        var disabledModel = await Dispatch(modelWrite, enabled: false);
        await Assert.That(disabledModel.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        policy.DenyModelUpdate = true;
        var forbidden = await Dispatch(modelWrite);
        await Assert.That(forbidden.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("forbidden");
        policy.DenyModelUpdate = false;
        var limitedModel = await Dispatch(modelWrite, maxPacket: 192);
        await Assert.That(limitedModel.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        var wrongVersion = await Dispatch(modelWrite.Replace("1.0-rc4", "2.0", StringComparison.Ordinal));
        await Assert.That(wrongVersion.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_specversion");
        var unchanged = (await Dispatch(modelRead)).GetProperty("result").GetProperty("value");
        await Assert.That(unchanged.GetProperty("groups").TryGetProperty("entries", out _)).IsFalse();
        var written = (await Dispatch(modelWrite)).GetProperty("result");
        await Assert.That(written.EnumerateObject().Select(static member => member.Name).SequenceEqual(["value"])).IsTrue();
        await Assert.That(written.GetProperty("value").GetProperty("groups").GetProperty("entries").GetProperty("singular").GetString())
            .IsEqualTo("entry");
        await Assert.That((await Dispatch(modelRead)).GetProperty("result").GetProperty("value").GetRawText())
            .IsEqualTo(written.GetProperty("value").GetRawText());
        var modelOptions = (await Dispatch("""{"operation":"options","target":"/","surface":"modelsource"}"""))
            .GetProperty("result").GetProperty("value").GetProperty("operations");
        await Assert.That(modelOptions.EnumerateArray().Select(static name => name.GetString()!)
            .Order(StringComparer.Ordinal).SequenceEqual(["options", "read", "replace"])).IsTrue();
        var capabilities = (await Dispatch("""{"operation":"read","target":"/","surface":"capabilities"}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(capabilities.GetProperty("available").GetProperty("modelsource").GetProperty("mutable").GetBoolean())
            .IsTrue();
        await Assert.That(capabilities.GetProperty("available").GetProperty("capabilities").GetProperty("mutable").GetBoolean())
            .IsTrue();
        const string capWrite = """
            {"operation":"update","target":"/","surface":"capabilities","flags":{"specversion":"1.0-rc4"},"body":{"flags":["doc"]}}
            """;
        var noCapabilityRoute = await Dispatch(capWrite, enabled: false);
        await Assert.That(noCapabilityRoute.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        policy.DenyCapabilityUpdate = true;
        var deniedCapability = await Dispatch(capWrite);
        await Assert.That(deniedCapability.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("forbidden");
        policy.DenyCapabilityUpdate = false;
        var limitedCapability = await Dispatch(capWrite, maxPacket: 192);
        await Assert.That(limitedCapability.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        foreach (var unsupported in new[] { """{"pagination":true}""", """{"shortself":true}""", """{"flags":["unknown"]}""" })
        {
            var rejected = await Dispatch($$$"""
                {"operation":"update","target":"/","surface":"capabilities","body":{{{unsupported}}}}
                """);
            await Assert.That(rejected.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("capability_error");
        }
        const string capRead = """{"operation":"read","target":"/","surface":"capabilities"}""";
        await Assert.That((await Dispatch(capRead)).GetProperty("result").GetProperty("value").GetRawText())
            .IsEqualTo(capabilities.GetRawText());
        var patched = (await Dispatch(capWrite)).GetProperty("result").GetProperty("value");
        await Assert.That(patched.GetProperty("flags").EnumerateArray().Single().GetString()).IsEqualTo("doc");
        await Assert.That((await Dispatch(capRead)).GetProperty("result").GetProperty("value").GetRawText()).IsEqualTo(patched.GetRawText());
        var restored = (await Dispatch("""
            {"operation":"replace","target":"/","surface":"capabilities","body":{"flags":["*"]}}
            """)).GetProperty("result").GetProperty("value");
        await Assert.That(restored.GetProperty("flags").EnumerateArray().Select(static flag => flag.GetString()!)
            .Order(StringComparer.Ordinal)
            .SequenceEqual(["binary", "collections", "doc", "epoch", "filter", "ignore", "inline",
                "setdefaultversionid", "sort", "specversion"])).IsTrue();
        await Assert.That(restored.GetProperty("available").GetProperty("capabilities").GetProperty("mutable").GetBoolean())
            .IsFalse();
        var optionsReply = (await Dispatch("""{"operation":"options","target":"/","surface":"capabilities"}"""))
            .GetProperty("result").GetProperty("value").GetProperty("operations");
        await Assert.That(optionsReply.EnumerateArray().Select(static name => name.GetString()!)
            .Order(StringComparer.Ordinal).SequenceEqual(["options", "read"])).IsTrue();
    }

    [Test]
    [Arguments("/gs", "group")]
    [Arguments("/gs/g/rs", "resource")]
    [Arguments("/gs/g/rs/r/versions", "version")]
    public async Task CollectionMutationsReturnOnlySelectedMembersAndApplyEpochsAtomically(string target, string kind)
    {
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}""")),
            AllowCapabilityUpdates = true,
            QueryLimits = new() { MaxPageRecords = 1 }
        }, persistence, new AllowReadWrite());
        var context = new RegistryOperationContext(caller);
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":true}""")
        }, context);
        if (kind != "group")
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace,
                RegistryPath.Parse(kind == "version" ? "/gs/g/rs/r/versions/seed" : "/gs/g"))
            {
                Metadata = RegistryJson.Parse("{}")
            }, context);
        }
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableDocumentReads = true,
            EnableResourceReads = true,
            EnableGroupReads = true,
            EnableCollectionMutations = true
        };
        var broker = new Uri("mqtts://broker.example.test:8884");
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        async ValueTask<JsonElement> Dispatch(string operation, string? body = null, bool enabled = true, int packet = 8192,
            string? flags = null)
        {
            var input = RegistryJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("operation", operation);
                writer.WriteString("target", target);
                if (flags is not null)
                {
                    writer.WritePropertyName("flags");
                    writer.WriteRawValue(flags);
                }
                if (body is not null)
                {
                    writer.WritePropertyName("body");
                    writer.WriteRawValue(body);
                }
                writer.WriteEndObject();
            });
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(
                MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(input.RootElement.GetRawText())),
                envelope.Topic, 23, 5, packet, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => "local", CancellationToken.None,
                versionDeletion: configuration with { EnableCollectionMutations = enabled }, metadataBroker: broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, packet, 3).Payload.Span).RootElement;
        }

        const string create = """{"a":{"name":"first"},"b":{"name":"second"}}""";
        var disabled = await Dispatch("upsert", create, enabled: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var limited = await Dispatch("upsert", create, packet: 192);
        await Assert.That(limited.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find(target + "/a")).IsNull();
            await Assert.That(before.Find(target + "/b")).IsNull();
        }
        var created = (await Dispatch("upsert", create, flags: """{"sort":"name=desc"}""")).GetProperty("result");
        await Assert.That(created.EnumerateObject().Select(static member => member.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(["order", "value"])).IsTrue();
        await Assert.That(string.Join(",", created.GetProperty("order").EnumerateArray().Select(static id => id.GetString())))
            .IsEqualTo("b,a");
        await Assert.That(created.GetProperty("value").EnumerateObject().Select(static member => member.Name)
            .Order(StringComparer.Ordinal).SequenceEqual(["a", "b"])).IsTrue();
        var filtered = (await Dispatch("update", """{"a":{"name":"updated"},"b":{"name":"changed"}}""",
            flags: """{"filter":[["name=updated"]]}""")).GetProperty("result");
        await Assert.That(filtered.GetProperty("order").EnumerateArray().Single().GetString()).IsEqualTo("a");
        var updated = filtered.GetProperty("value");
        await Assert.That(updated.EnumerateObject().Select(static member => member.Name).SequenceEqual(["a"])).IsTrue();
        await Assert.That(updated.GetProperty("a").GetProperty("name").GetString()).IsEqualTo("updated");
        await Assert.That(MqttNavigationAddress.Parse(updated.GetProperty("a").GetProperty("self").GetString()!).Read.AuthoredTarget)
            .IsEqualTo(target + "/a");
        var options = (await Dispatch("options")).GetProperty("result").GetProperty("value");
        await Assert.That(options.GetProperty("operations").EnumerateArray().Select(static name => name.GetString()!)
            .Order(StringComparer.Ordinal).SequenceEqual(["delete", "options", "read", "update", "upsert"])).IsTrue();
        var beforeDelete = (await Dispatch("read")).GetProperty("result").GetProperty("value");
        await Assert.That(beforeDelete.GetProperty("b").GetProperty("name").GetString()).IsEqualTo("changed");
        var malformed = await Dispatch("delete", """{"a":{"unexpected":1}}""");
        await Assert.That(malformed.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_request");
        var deletion = kind == "resource" ? """{"a":{},"b":{"meta":{"epoch":999},"epoch":1}}""" : """{"a":{},"b":{"epoch":999}}""";
        var stale = await Dispatch("delete", deletion);
        await Assert.That(stale.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        var unchanged = (await Dispatch("read")).GetProperty("result").GetProperty("value");
        await Assert.That(unchanged.GetRawText()).IsEqualTo(beforeDelete.GetRawText());
        var comma = await Dispatch("delete", deletion, flags: """{"ignore":["epoch,id"]}""");
        await Assert.That(comma.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("bad_ignore");
        var wrongVersion = await Dispatch("delete", """{"a":{}}""", flags: """{"specversion":"9.0"}""");
        await Assert.That(wrongVersion.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_specversion");
        var stillUnchanged = (await Dispatch("read")).GetProperty("result").GetProperty("value");
        await Assert.That(stillUnchanged.GetRawText()).IsEqualTo(beforeDelete.GetRawText());
        var deleted = await Dispatch("delete", deletion,
            flags: """{"ignore":["epoch"],"specversion":"1.0-rc4"}""");
        await Assert.That(deleted.GetProperty("result").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find(target + "/a")).IsNull();
        await Assert.That(snapshot.Find(target + "/b")).IsNull();
    }

    private sealed class AllowReadWrite : IRegistryAuthorizationPolicy
    {
        internal bool DenyModelSource { get; set; }
        internal bool DenyModelUpdate { get; set; }
        internal bool DenyCapabilityUpdate { get; set; }

        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(
                (!DenyModelSource || path.Kind != RegistryPathKind.ModelSource) &&
                (!DenyModelUpdate || access != RegistryAccess.UpdateModel) &&
                (!DenyCapabilityUpdate || access != RegistryAccess.UpdateCapabilities));
    }

    private sealed class NoReadSource : IFederationReadSource
    {
        public NativeRegistryContext Context => throw new InvalidOperationException("Unexpected source access.");
        public JsonElement Capabilities => throw new InvalidOperationException("Unexpected source access.");
        public RegistryModel Model => throw new InvalidOperationException("Unexpected source access.");
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected source access.");
    }

    private sealed class CoreCapabilitiesSource(RegistryEngine engine, RegistryOperationContext context, RegistryModel model)
        : IFederationReadSource
    {
        public NativeRegistryContext Context { get; } = new("test", engine.PublicRoot.AbsoluteUri);
        public RegistryModel Model => model;
        public JsonElement Capabilities => throw new InvalidOperationException("Read capabilities through the authorized source.");

        public async ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Operation != FederationOperation.Capabilities || request.Target != "/")
            {
                throw new InvalidOperationException("Unexpected source access.");
            }
            var read = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/capabilities")), context, cancellationToken);
            return FederationReadResult.FromMetadata("/", Context, read.Metadata!.RootElement);
        }
    }
}
