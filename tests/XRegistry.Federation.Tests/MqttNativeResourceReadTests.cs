// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Server;

namespace XRegistry.Federation.Tests;

public sealed class MqttNativeResourceReadTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NativeResourceUpdateOnlyAdvertisesASurvivingVersion(bool survives)
    {
        const string xid = "/gs/g/rs/r";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"gs":{"singular":"g","resources":{"rs":{
                    "singular":"r","hasdocument":false,"versionmode":"semver","singleversionroot":true,"maxversions":2
                }}}}}
                """))
        }, new InMemoryRegistryPersistence(), new AllowReadWrite());
        var target = RegistryPath.Parse(xid);
        await engine.ExecuteAsync(new(RegistryAction.Replace, target)
        {
            Metadata = RegistryJson.Parse("""{"versions":{"8.0.0":{},"9.0.0":{}}}"""),
        }, new(caller));

        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = true,
            EnableResourceReads = true,
            EnableResourceMutations = true,
        };
        var broker = new Uri("mqtts://broker.example.test:8884");
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var candidate = survives ? "10.0.0" : "1.0.0";
        var request = $$"""
            {"operation":"update","target":"{{xid}}","flags":{"doc":true},
             "body":{"versions":{"{{candidate}}":{"name":"candidate"},"2.0.0":{"name":"pruned"} } } }
            """;
        var reply = await Dispatch(request);
        var result = MqttNativeMutationReply.ParseResourceMutation(Encoding.UTF8.GetBytes(reply.GetRawText()),
            target, new(), documentView: false, delete: false, documentProjection: true);
        await Assert.That(result.Error.ValueKind).IsEqualTo(JsonValueKind.Undefined);
        var pruned = await Dispatch($$"""{"operation":"read","target":"{{xid}}/versions/2.0.0"}""");
        await Assert.That(pruned.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("not_found");
        var hasLocation = result.Result.TryGetProperty("contentlocation", out var location);
        await Assert.That(hasLocation).IsEqualTo(survives);
        if (hasLocation)
        {
            var address = MqttNavigationAddress.Parse(location.GetString()!);
            await Assert.That(address.Read.AuthoredTarget).IsEqualTo(xid + "/versions/" + candidate);
            var navigated = await Dispatch($$"""{"operation":"read","target":"{{address.Read.AuthoredTarget}}"}""");
            await Assert.That(navigated.GetProperty("result").GetProperty("value").GetProperty("name").GetString())
                .IsEqualTo("candidate");
        }
        else
        {
            var absent = await Dispatch($$"""{"operation":"read","target":"{{xid}}/versions/{{candidate}}"}""");
            await Assert.That(absent.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("not_found");
        }

        async ValueTask<JsonElement> Dispatch(string payload)
        {
            const int packetBudget = 8192;
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(payload)),
                envelope.Topic, 23, 5, packetBudget, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The selected source is the native Resource route."),
                CancellationToken.None, versionDeletion: configuration, metadataBroker: broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, packetBudget, 3).Payload.Span).RootElement;
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task ResourceNavigationReadsTheSelectedDefaultMetaAndAllVersions(bool hasDocument, bool enableResources)
    {
        const string xid = "/gs/g/rs/r";
        const string authoredUrl = "https://registry.example.test/catalog/do-not-rewrite";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "reader")], "test"));
        var model = RegistryModel.Compile(RegistryJson.Parse(hasDocument
            ? """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""
            : """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = model,
            QueryLimits = new() { MaxPageRecords = 1 },
            AllowCapabilityUpdates = true
        }, new InMemoryRegistryPersistence(), new AllowReadWrite());
        var context = new RegistryOperationContext(caller);
        await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/capabilities"))
        {
            Metadata = RegistryJson.Parse("""{"pagination":true}""")
        }, context);
        foreach (var id in new[] { "v1", "v2" })
        {
            await engine.ExecuteAsync(new(RegistryAction.Replace,
                RegistryPath.Parse(xid + "/versions/" + id + (hasDocument ? "$details" : "")))
            {
                Metadata = RegistryJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", id);
                    writer.WriteString("description", authoredUrl);
                    if (hasDocument)
                    {
                        writer.WriteString("rbase64", id == "v1" ? "AQ==" : "Ag==");
                        writer.WriteString("contenttype", "application/octet-stream");
                    }
                    writer.WriteEndObject();
                }),
                Parameters = [new("setdefaultversionid", id)]
            }, context);
        }

        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = !hasDocument,
            EnableDocumentReads = hasDocument,
            EnableResourceReads = enableResources
        };
        var broker = new Uri("mqtts://broker.example.test:8884");
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        const int maxPacket = 8192;
        async ValueTask<JsonElement> Dispatch(string target, string operation = "read", string view = "metadata", string flags = "{}")
        {
            var input = Encoding.UTF8.GetBytes($$$"""
                {"operation":"{{{operation}}}","target":"{{{target}}}","view":"{{{view}}}","flags":{{{flags}}}}
                """);
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, input),
                envelope.Topic, 23, 5, maxPacket, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The selected source is the native Resource route."),
                CancellationToken.None, versionDeletion: configuration, metadataBroker: broker);
            var reply = MqttPublishPacket.Decode(exchange.Reply!, maxPacket, 2);
            var envelopeValue = RegistryJson.Parse(reply.Payload.Span).RootElement;
            if (envelopeValue.TryGetProperty("error", out var error))
            {
                MqttShortReadReply.ValidateError(error);
                return error;
            }
            var request = MqttNativeRequest.Parse(input, new());
            if (request.Operation == "read" && request.Target.Kind == RegistryPathKind.VersionCollection)
            {
                return MqttNativeCollectionReply.Parse(reply.Payload.Span, request, new()).Result;
            }
            var checkedReply = MqttNativeReadReply.Parse(reply.Payload.Span, request, new(), request.ResolveAddress(model));
            return checkedReply.Result;
        }

        var resource = await Dispatch(xid);
        if (!enableResources)
        {
            await Assert.That(resource.GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
            return;
        }
        var value = resource.GetProperty("value");
        await Assert.That(value.GetProperty("name").GetString()).IsEqualTo("v2");
        await Assert.That(value.GetProperty("description").GetString()).IsEqualTo(authoredUrl);
        var self = MqttNavigationAddress.Parse(value.GetProperty("self").GetString()!);
        await Assert.That(self.Read.AuthoredTarget).IsEqualTo(xid);
        await Assert.That(self.RequestTopic).IsEqualTo(envelope.Topic);
        var meta = MqttNavigationAddress.Parse(value.GetProperty("metaurl").GetString()!);
        await Assert.That(value.TryGetProperty("documenturl", out var documentUrl)).IsEqualTo(hasDocument);
        if (hasDocument)
        {
            await Assert.That(documentUrl.GetString()).IsEqualTo(broker.OriginalString + "/tenant/registry/document/read" + xid);
        }
        var metadata = (await Dispatch(meta.Read.AuthoredTarget)).GetProperty("value");
        await Assert.That(metadata.GetProperty("defaultversionid").GetString()).IsEqualTo("v2");
        var defaultVersion = MqttNavigationAddress.Parse(metadata.GetProperty("defaultversionurl").GetString()!);
        await Assert.That(defaultVersion.Read.DocumentView).IsFalse();
        await Assert.That((await Dispatch(defaultVersion.Read.AuthoredTarget)).GetProperty("value")
            .GetProperty("versionid").GetString()).IsEqualTo("v2");
        var flagged = await Dispatch(defaultVersion.Read.AuthoredTarget, flags: hasDocument
            ? """{"doc":true,"binary":true,"inline":["r"],"filter":[["name=v2"]],"specversion":"1.0-rc4"}"""
            : """{"doc":true,"filter":[["name=v2"]],"specversion":"1.0-rc4"}""");
        await Assert.That(flagged.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
        if (hasDocument)
        {
            await Assert.That(flagged.GetProperty("value").GetProperty("rbase64").GetString()).IsEqualTo("Ag==");
        }
        var excluded = await Dispatch(defaultVersion.Read.AuthoredTarget, flags: """{"filter":[["name=not-selected"]]}""");
        await Assert.That(excluded.GetProperty("code").GetString()).IsEqualTo("not_found");
        var cannotSort = await Dispatch(defaultVersion.Read.AuthoredTarget, flags: """{"sort":"name=desc"}""");
        await Assert.That(cannotSort.GetProperty("code").GetString()).IsEqualTo("sort_noncollection");
        var versions = MqttNavigationAddress.Parse(value.GetProperty("versionsurl").GetString()!);
        var complete = await Dispatch(versions.Read.AuthoredTarget);
        await Assert.That(complete.TryGetProperty("page", out _)).IsFalse();
        var members = complete.GetProperty("value");
        var keys = members.EnumerateObject().Select(static member => member.Name);
        await Assert.That(keys.Order(StringComparer.Ordinal).SequenceEqual(["v1", "v2"])).IsTrue();
        foreach (var member in members.EnumerateObject())
        {
            var link = MqttNavigationAddress.Parse(member.Value.GetProperty("self").GetString()!);
            await Assert.That(link.Read.AuthoredTarget).IsEqualTo(xid + "/versions/" + member.Name);
        }
        var options = await Dispatch("/gs/missing/rs/absent/meta", "options");
        await Assert.That(options.GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read"])).IsTrue();
        if (hasDocument)
        {
            var document = (await Dispatch(xid, view: "document")).GetProperty("value");
            await Assert.That(document.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("Ag==");
            await Assert.That(document.GetProperty("metadata").GetProperty("metaurl").GetString())
                .IsEqualTo(value.GetProperty("metaurl").GetString());
            var combined = (await Dispatch(xid, view: "document",
                flags: """{"doc":true,"binary":true,"inline":["meta","versions.r"]}""")).GetProperty("value");
            var combinedMetadata = combined.GetProperty("metadata");
            await Assert.That(combined.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("Ag==");
            await Assert.That(combined.GetProperty("document").GetProperty("contenttype").GetString()).IsEqualTo("application/octet-stream");
            await Assert.That(combinedMetadata.GetProperty("self").GetString()).IsEqualTo("#");
            await Assert.That(combinedMetadata.GetProperty("meta").GetProperty("defaultversionurl").GetString())
                .IsEqualTo("#/versions/v2");
            var included = combinedMetadata.GetProperty("versions");
            await Assert.That(included.GetProperty("v1").GetProperty("rbase64").GetString()).IsEqualTo("AQ==");
            await Assert.That(included.GetProperty("v2").TryGetProperty("rbase64", out _)).IsFalse();
        }
        else
        {
            var projected = (await Dispatch(xid, view: "document")).GetProperty("value");
            await Assert.That(projected.GetProperty("name").GetString()).IsEqualTo("v2");
            await Assert.That(projected.TryGetProperty("document", out _)).IsFalse();
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task ResourceProcessReturnsTheAssignedVersionAndPreparedNavigation(bool hasDocument, bool documentView)
    {
        const string xid = "/gs/g/rs/r";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var model = RegistryModel.Compile(RegistryJson.Parse(hasDocument
            ? """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""
            : """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = model
        }, persistence, new AllowReadWrite());
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = !hasDocument,
            EnableDocumentReads = hasDocument,
            EnableResourceReads = true,
            EnableResourceUpsert = true
        };
        var broker = new Uri("mqtts://broker.example.test:8884");
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        async ValueTask<JsonElement> Dispatch(string payload, int maxPacket = 8192, bool enableProcess = true)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(payload)),
                envelope.Topic, 23, 5, maxPacket, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The selected source is the native Resource route."),
                CancellationToken.None, versionDeletion: configuration with { EnableResourceUpsert = enableProcess },
                metadataBroker: broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, maxPacket, 3).Payload.Span).RootElement;
        }

        var view = documentView ? "document" : "metadata";
        var body = documentView ? """{"document":{"base64":"/wAK","contenttype":"application/octet-stream"},"metadata":{"name":"original","versionid":"named"}}""" :
            """{"name":"original"}""";
        const string flags = """{"setdefaultversionid":"request","doc":true}""";
        var process = $$$"""
            {"operation":"upsert","target":"{{{xid}}}","view":"{{{view}}}","flags":{{{flags}}},"body":{{{body}}}}
            """;
        var disabled = await Dispatch(process, enableProcess: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var limited = await Dispatch(process, maxPacket: 192);
        await Assert.That(limited.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find(xid)).IsNull();
            await Assert.That(before.GetChildren("$events").Any()).IsFalse();
        }

        var reply = await Dispatch(process);
        var outcome = MqttNativeMutationReply.ParseResourceUpsert(Encoding.UTF8.GetBytes(reply.GetRawText()),
            RegistryPath.Parse(xid), new(), documentView, requestedVersion: documentView ? RegistryId.Parse("named") : null,
            documentProjection: true).Result;
        await Assert.That(outcome.GetProperty("location").GetString()).IsEqualTo(outcome.GetProperty("contentlocation").GetString());
        var address = MqttNavigationAddress.Parse(outcome.GetProperty("contentlocation").GetString()!);
        var versionId = documentView ? "named" : "1";
        await Assert.That(address.Read.AuthoredTarget).IsEqualTo(xid + "/versions/" + versionId);
        await Assert.That(address.Read.DocumentView).IsFalse();
        var value = outcome.GetProperty("value");
        var metadata = documentView ? value.GetProperty("metadata") : value;
        await Assert.That(metadata.GetProperty("name").GetString()).IsEqualTo("original");
        await Assert.That(metadata.GetProperty("self").GetString()).IsEqualTo("#");
        if (documentView)
        {
            await Assert.That(value.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("/wAK");
        }
        var followed = await Dispatch($$"""{"operation":"read","target":"{{address.Read.AuthoredTarget}}"}""");
        await Assert.That(followed.GetProperty("result").GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo(versionId);
        var meta = (await Dispatch($$"""{"operation":"read","target":"{{xid}}/meta"}""")).GetProperty("result").GetProperty("value");
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo(versionId);
        await Assert.That(meta.GetProperty("defaultversionsticky").GetBoolean()).IsTrue();
        var updateBody = documentView
            ? """{"document":{"base64":""},"metadata":{"versionid":"named","name":"updated"}}"""
            : $$"""{"versionid":"{{versionId}}","name":"updated"}""";
        var updated = (await Dispatch($$$"""
            {"operation":"upsert","target":"{{{xid}}}","view":"{{{view}}}","body":{{{updateBody}}}}
            """)).GetProperty("result");
        await Assert.That(updated.TryGetProperty("location", out _) || updated.TryGetProperty("contentlocation", out _)).IsFalse();
        var updatedValue = updated.GetProperty("value");
        await Assert.That((documentView ? updatedValue.GetProperty("metadata") : updatedValue).GetProperty("name").GetString())
            .IsEqualTo("updated");
        var options = await Dispatch($$"""{"operation":"options","target":"{{xid}}","view":"{{view}}"}""");
        await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read", "upsert"])).IsTrue();
        using var after = await persistence.ReadSnapshotAsync();
        await Assert.That(after.GetChildren("$events").Count()).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UpsertReplyRejectsAnotherResourceOrMissingCreationLink(bool wrongParent)
    {
        var xid = wrongParent ? "/gs/g/rs/other/versions/v" : "/gs/g/rs/r/versions/v";
        var self = "mqtts://broker.example.test/tenant/registry/read" + xid;
        var reply = RegistryJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartObject("result");
            writer.WriteStartObject("value");
            writer.WriteString("xid", xid);
            writer.WriteString("versionid", "v");
            writer.WriteString("self", self);
            writer.WriteEndObject();
            writer.WriteString("contentlocation", self);
            if (wrongParent) { writer.WriteString("location", self); }
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
        var payload = Encoding.UTF8.GetBytes(reply.RootElement.GetRawText());
        var rejected = await Assert.That(() => MqttNativeMutationReply.ParseResourceUpsert(
            payload, RegistryPath.Parse("/gs/g/rs/r"), new(), documentView: false, requestedVersion: null))
            .Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ResourceReplaceUpdateAndDeleteRespectViewsAndCreationNavigation(bool hasDocument)
    {
        const string xid = "/gs/g/rs/r";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var model = RegistryModel.Compile(RegistryJson.Parse(hasDocument
            ? """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""
            : """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = model
        }, persistence, new AllowReadWrite());
        var route = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = !hasDocument,
            EnableDocumentReads = hasDocument,
            EnableResourceReads = true,
            EnableResourceMutations = true
        };
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var broker = new Uri("mqtts://broker.example.test:8884");
        async ValueTask<JsonElement> Dispatch(string payload, bool enabled = true, int maxPacket = 8192)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(payload)),
                envelope.Topic, 23, 5, maxPacket, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The selected source is the native Resource route."),
                CancellationToken.None, versionDeletion: route with { EnableResourceMutations = enabled },
                metadataBroker: broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, maxPacket, 3).Payload.Span).RootElement;
        }

        var create = hasDocument
            ? """
              {"operation":"replace","target":"/gs/g/rs/r","view":"document","flags":{"doc":true},"body":{"document":{"base64":"/wAK"},"metadata":{"name":"original"}}}
              """
            : """{"operation":"replace","target":"/gs/g/rs/r","body":{"name":"original"}}""";
        var disabled = await Dispatch(create, enabled: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var limited = await Dispatch(create, maxPacket: 192);
        await Assert.That(limited.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find(xid)).IsNull();
            await Assert.That(before.GetChildren("$events").Any()).IsFalse();
        }

        var createdReply = await Dispatch(create);
        var created = MqttNativeMutationReply.ParseResourceMutation(Encoding.UTF8.GetBytes(createdReply.GetRawText()),
            RegistryPath.Parse(xid), new(), documentView: hasDocument, delete: false, documentProjection: hasDocument).Result;
        if (hasDocument)
        {
            var value = created.GetProperty("value");
            await Assert.That(value.GetProperty("document").GetProperty("base64").GetString()).IsEqualTo("/wAK");
            await Assert.That(value.GetProperty("metadata").GetProperty("self").GetString()).IsEqualTo("#");
        }
        var resourceLink = MqttNavigationAddress.Parse(created.GetProperty("location").GetString()!);
        var versionLink = MqttNavigationAddress.Parse(created.GetProperty("contentlocation").GetString()!);
        await Assert.That(resourceLink.Read.AuthoredTarget).IsEqualTo(xid);
        await Assert.That(versionLink.Read.AuthoredTarget).IsEqualTo(xid + "/versions/1");
        foreach (var link in new[] { resourceLink, versionLink })
        {
            var follow = await Dispatch($$"""{"operation":"read","target":"{{link.Read.AuthoredTarget}}"}""");
            await Assert.That(follow.GetProperty("result").GetProperty("value").GetProperty("name").GetString())
                .IsEqualTo("original");
        }
        var updateReply = await Dispatch("""
            {"operation":"update","target":"/gs/g/rs/r","flags":{"doc":true},"body":{"name":"updated"}}
            """);
        var updated = MqttNativeMutationReply.ParseResourceMutation(Encoding.UTF8.GetBytes(updateReply.GetRawText()),
            RegistryPath.Parse(xid), new(), documentView: false, delete: false, documentProjection: true).Result;
        await Assert.That(updated.GetProperty("value").GetProperty("self").GetString()).IsEqualTo("#");
        await Assert.That(updated.TryGetProperty("location", out _) || updated.TryGetProperty("contentlocation", out _)).IsFalse();
        var updatedRead = await Dispatch("""{"operation":"read","target":"/gs/g/rs/r"}""");
        await Assert.That(updatedRead.GetProperty("result").GetProperty("value").GetProperty("name").GetString())
            .IsEqualTo("updated");
        if (hasDocument)
        {
            var document = await Dispatch("""{"operation":"read","target":"/gs/g/rs/r","view":"document"}""");
            await Assert.That(document.GetProperty("result").GetProperty("value").GetProperty("document")
                .GetProperty("base64").GetString()).IsEqualTo("/wAK");
            var options = await Dispatch("""{"operation":"options","target":"/gs/g/rs/r","view":"document"}""");
            await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
                .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
                .SequenceEqual(["options", "read", "replace"])).IsTrue();
        }
        var metadataOptions = await Dispatch("""{"operation":"options","target":"/gs/g/rs/r"}""");
        await Assert.That(metadataOptions.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["delete", "options", "read", "replace", "update"])).IsTrue();
        var stale = await Dispatch("""{"operation":"delete","target":"/gs/g/rs/r","flags":{"epoch":999}}""");
        await Assert.That(stale.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("mismatched_epoch");
        var deleted = await Dispatch("""{"operation":"delete","target":"/gs/g/rs/r"}""");
        await Assert.That(deleted.GetProperty("result").GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
        using var snapshot = await persistence.ReadSnapshotAsync();
        await Assert.That(snapshot.Find(xid)).IsNull();
        await Assert.That(snapshot.GetChildren("$events").Count()).IsEqualTo(3);
    }

    [Test]
    [Arguments("location", "/gs/g/rs/r/versions/v")]
    [Arguments("contentlocation", "/gs/g/rs/other/versions/v")]
    [Arguments("location", "/gs/g/rs/other", true)]
    [Arguments("contentlocation", "/gs/g/rs/other/versions/v", true)]
    public async Task ResourceMutationRejectsCreationLinksThatIdentifyTheWrongTarget(
        string property, string wrongTarget, bool documentProjection = false)
    {
        const string xid = "/gs/g/rs/r";
        const string prefix = "mqtts://broker.example.test/tenant/registry/read";
        var self = documentProjection ? "#" : prefix + xid;
        var reply = Encoding.UTF8.GetBytes($$$"""
            {"result":{"value":{"xid":"{{{xid}}}","self":"{{{self}}}"},"{{{property}}}":"{{{prefix + wrongTarget}}}"}}
            """);
        var rejected = await Assert.That(() => MqttNativeMutationReply.ParseResourceMutation(
            reply, RegistryPath.Parse(xid), new(), documentView: false, delete: false, documentProjection)).Throws<RegistryException>();
        await Assert.That(rejected!.Diagnostic.Code).IsEqualTo("invalid_package");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task MetaReplaceAndUpdateUseRetrievableMetaAndDefaultVersionAddresses(bool hasDocument)
    {
        const string xid = "/gs/g/rs/r/meta";
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "writer")], "test"));
        var model = RegistryModel.Compile(RegistryJson.Parse(hasDocument
            ? """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":true}}}}}"""
            : """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""));
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new RegistryEngineOptions
        {
            RegistryId = "mqtt-test",
            PublicRoot = new Uri("https://registry.example.test/catalog"),
            Model = model
        }, persistence, new AllowReadWrite());
        var configuration = new MqttVersionDeletion(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller))
        {
            EnableMetadataReads = !hasDocument,
            EnableDocumentReads = hasDocument,
            EnableResourceReads = true,
            EnableMetaMutations = true
        };
        var envelope = new MqttPublishProperties("tenant/registry", 1, false, "client/reply",
            Convert.FromHexString("00112233445546778899AABBCCDDEEFF"), 10, "application/json", 1,
            [new("__protVer", "1.0")]);
        var broker = new Uri("mqtts://broker.example.test:8884");
        async ValueTask<JsonElement> Dispatch(string payload, bool enabled = true, int maxPacket = 8192)
        {
            var exchange = await MqttShortReadDispatcher.DispatchPacketAsync(MqttTestPacket.Request(envelope, Encoding.UTF8.GetBytes(payload)),
                envelope.Topic, 23, 5, maxPacket, new(), new(), static (_, _) => ValueTask.FromResult(true),
                new NoReadSource(), static _ => throw new InvalidOperationException("The selected source is the native Resource route."),
                CancellationToken.None, versionDeletion: configuration with { EnableMetaMutations = enabled },
                metadataBroker: broker);
            return RegistryJson.Parse(MqttPublishPacket.Decode(exchange.Reply!, maxPacket, 3).Payload.Span).RootElement;
        }

        const string create = """
            {"operation":"replace","target":"/gs/g/rs/r/meta","body":{"labels":{"stage":"draft"}}}
            """;
        var disabled = await Dispatch(create, enabled: false);
        await Assert.That(disabled.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("unsupported_operation");
        var oversized = await Dispatch(create, maxPacket: 192);
        await Assert.That(oversized.GetProperty("error").GetProperty("code").GetString()).IsEqualTo("limit_exceeded");
        using (var before = await persistence.ReadSnapshotAsync())
        {
            await Assert.That(before.Find("/gs/g/rs/r")).IsNull();
            await Assert.That(before.GetChildren("$events").Any()).IsFalse();
        }
        var created = (await Dispatch(create)).GetProperty("result");
        var meta = MqttNavigationAddress.Parse(created.GetProperty("location").GetString()!);
        await Assert.That(created.TryGetProperty("contentlocation", out _)).IsFalse();
        await Assert.That(meta.Read.AuthoredTarget).IsEqualTo(xid);
        var updated = (await Dispatch("""
            {"operation":"update","target":"/gs/g/rs/r/meta","body":{"labels":{"stage":"ready"}}}
            """)).GetProperty("result");
        await Assert.That(updated.TryGetProperty("location", out _) || updated.TryGetProperty("contentlocation", out _)).IsFalse();
        var actual = (await Dispatch($$"""{"operation":"read","target":"{{meta.Read.AuthoredTarget}}"}"""))
            .GetProperty("result").GetProperty("value");
        await Assert.That(actual.GetProperty("labels").GetProperty("stage").GetString()).IsEqualTo("ready");
        var version = MqttNavigationAddress.Parse(actual.GetProperty("defaultversionurl").GetString()!);
        await Assert.That(version.Read.AuthoredTarget).IsEqualTo("/gs/g/rs/r/versions/1");
        var followed = await Dispatch($$"""{"operation":"read","target":"{{version.Read.AuthoredTarget}}"}""");
        await Assert.That(followed.GetProperty("result").GetProperty("value").GetProperty("versionid").GetString()).IsEqualTo("1");
        var options = await Dispatch("""{"operation":"options","target":"/gs/missing/rs/absent/meta"}""");
        await Assert.That(options.GetProperty("result").GetProperty("value").GetProperty("operations").EnumerateArray()
            .Select(static name => name.GetString()!).Order(StringComparer.Ordinal)
            .SequenceEqual(["options", "read", "replace", "update"])).IsTrue();
    }

    private sealed class AllowReadWrite : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private sealed class NoReadSource : IFederationReadSource
    {
        public NativeRegistryContext Context => throw new InvalidOperationException("Unexpected source access.");
        public JsonElement Capabilities => throw new InvalidOperationException("Unexpected source access.");
        public RegistryModel Model => throw new InvalidOperationException("Unexpected source access.");
        public ValueTask<FederationReadResult> ReadAsync(FederationReadRequest request, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected source access.");
    }
}
