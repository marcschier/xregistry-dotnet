// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Models;

namespace XRegistry.Models.Tests;

public class BuiltInRegistryModelsTests
{
    [Test]
    [Arguments(RegistryModelKind.Core, "")]
    [Arguments(RegistryModelKind.Endpoint, "endpoints")]
    [Arguments(RegistryModelKind.Message, "messagegroups")]
    [Arguments(RegistryModelKind.Schema, "schemagroups")]
    [Arguments(RegistryModelKind.CloudEvents, "schemagroups")]
    [Arguments(RegistryModelKind.Registry, "categories")]
    [Arguments(RegistryModelKind.OpenUsd, "usdassetgroups")]
    [Arguments(RegistryModelKind.Api, "apigroups")]
    [Arguments(RegistryModelKind.Publication, "publications")]
    [Arguments(RegistryModelKind.Wot, "thingmodelgroups")]
    [Arguments(RegistryModelKind.Media, "endpoints")]
    [Arguments(RegistryModelKind.Descriptor, "descriptorgroups")]
    public async Task EveryPackagedModelCompilesWithOnlyExplicitPackagedDependencies(
        RegistryModelKind kind, string expectedGroup)
    {
        var model = BuiltInRegistryModels.Compile(kind);
        await Assert.That(model.Attributes["specversion"].DefaultValue.GetString()).IsEqualTo("1.0-rc4");
        if (expectedGroup.Length == 0)
        {
            await Assert.That(model.Groups.Count).IsEqualTo(0);
        }
        else
        {
            await Assert.That(model.Groups.ContainsKey(expectedGroup)).IsTrue();
            await Assert.That(model.EffectiveModel.RootElement.GetProperty("groups").GetProperty(expectedGroup)
                .GetProperty("plural").GetString()).IsEqualTo(expectedGroup);
        }
    }

    [Test]
    [Arguments(RegistryModelKind.Core, "00f9342b7ef4f65fcf3859632c909dacd3cb7f6d8b8c019e03ea1936cc307e6e")]
    [Arguments(RegistryModelKind.Endpoint, "9533a1720ec2da0b74b8f0bdb9df32057fc59b257aabb46f6aaae6535fc814e7")]
    [Arguments(RegistryModelKind.Message, "35a1760625b355e24b5729a72135170cae25b2cec805d5e1346c758b5d304819")]
    [Arguments(RegistryModelKind.Schema, "b2e7efd1a89512c6a0a9731c6e868ce1785ec1923d0348527667d8e191e484f7")]
    [Arguments(RegistryModelKind.CloudEvents, "8000babf16b868ff97144b534b0639a68d408285c9ced823e5d5c3414eff08f7")]
    [Arguments(RegistryModelKind.Registry, "63ce770398d37d57aa2d36ff13d07da03f4f1166a428655eba7edaea01998b13")]
    [Arguments(RegistryModelKind.OpenUsd, "22e4e169adc5b07e30a027410d0386f89175694936b7a102dd14af848f6432ca")]
    [Arguments(RegistryModelKind.Api, "d447c25150027e9e97185451c29d5fc2328507364b4b74f8ebceb8fa96d54d15")]
    [Arguments(RegistryModelKind.Publication, "944b1406b40b59a17e76cfedaf443b6b6320aeacfd496eb4103ffe590a29d488")]
    [Arguments(RegistryModelKind.Wot, "9e2a4040ff57358574d903e8170f5f1ef1d621ef19fca05585df45a09d41a443")]
    [Arguments(RegistryModelKind.Media, "f8a0fa6cbd975f4c38ee211d291d5b64416bccc4d9a7242eaf4f9da34367cfa8")]
    [Arguments(RegistryModelKind.Descriptor, "f5f90cba27adc5290e5f9c3dfe4b27e4ffbc9d6b5aada3419fbece01d48a7146")]
    public async Task SourceBytesMatchIndependentBaselineOrCorrectionDigest(RegistryModelKind kind, string expected)
    {
        using var source = BuiltInRegistryModels.OpenSource(kind);
        var digest = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();

        await Assert.That(digest).IsEqualTo(expected);
    }

    [Test]
    public async Task HistoricalApiSnapshotRemainsPackagedWithoutChangingItsBytes()
    {
        using var source = typeof(BuiltInRegistryModels).Assembly.GetManifestResourceStream(
            "XRegistry.Models.BuiltIn.api-legacy.json")
            ?? throw new InvalidDataException("The historical API model resource is missing.");

        await Assert.That(Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant())
            .IsEqualTo("c3d333b91a8b5b926ba3c41a88c6a55a141697c6f514dc53d820da1608e4250f");
    }

    [Test]
    public async Task CoreModelRetainsRequiredReadonlyVersionContract()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Core);
        var version = source.RootElement.GetProperty("attributes").GetProperty("specversion");

        await Assert.That(version.GetProperty("default").GetString()).IsEqualTo("1.0-rc4");
        await Assert.That(version.GetProperty("readonly").GetBoolean()).IsTrue();
        await Assert.That(version.GetProperty("required").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task CatalogModelRetainsDocumentlessRegistries()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Registry);
        var registries = source.RootElement.GetProperty("groups").GetProperty("categories")
            .GetProperty("resources").GetProperty("registries");

        await Assert.That(registries.GetProperty("hasdocument").GetBoolean()).IsFalse();
        await Assert.That(registries.GetProperty("attributes").GetProperty("federationprofiles")
            .GetProperty("type").GetString()).IsEqualTo("array");
    }

    [Test]
    public async Task ApiRegistryModelDefinesVersionedApiDocuments()
    {
        var apiResource = BuiltInRegistryModels.Compile(RegistryModelKind.Api).Groups["apigroups"].Resources["apis"];

        await Assert.That(apiResource.MaxVersions).IsEqualTo(System.Numerics.BigInteger.Zero);
        await Assert.That(apiResource.SetVersionId).IsTrue();
        await Assert.That(apiResource.ValidateFormat).IsTrue();
        await Assert.That(apiResource.Attributes["format"].Required).IsTrue();
    }

    [Test]
    public async Task PublicationModelDefinesChannelsObjectsAndJsonSnapshots()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Publication);
        var authored = JsonNode.Parse(source.RootElement.GetRawText())!;
        authored["groups"]!["teams"] = JsonNode.Parse("""
            {"singular":"team","ximportresources":["/publications/channels","/publications/snapshots","/publications/objects"]}
            """);
        var model = RegistryModel.Compile(RegistryJson.Parse(authored.ToJsonString()));
        var publications = model.Groups["publications"];
        var resources = publications.Resources;

        await Assert.That(publications.Singular).IsEqualTo("publication");
        foreach (var (plural, singular) in new[] { ("channels", "channel"), ("snapshots", "snapshot"), ("objects", "object") })
        {
            await Assert.That(resources[plural].Singular).IsEqualTo(singular);
            await Assert.That(ReferenceEquals(resources[plural], model.Groups["teams"].Resources[plural])).IsTrue();
        }
        await Assert.That(resources["channels"].HasDocument).IsFalse();
        await Assert.That(resources["channels"].MaxVersions).IsEqualTo(System.Numerics.BigInteger.One);
        await Assert.That(resources["objects"].SetVersionId).IsTrue();
        await Assert.That(resources["snapshots"].SetVersionId).IsTrue();
        await Assert.That(resources["snapshots"].Attributes["contenttype"].Required).IsTrue();
    }

    [Test]
    public async Task CompositeKeepsTheWoTProfileAndSharesTheOpenUsdResourceType()
    {
        var model = BuiltInRegistryModels.CompileAllForServer();
        await Assert.That(model.Attributes["wotversionprofile"].DefaultValue.GetString()).IsEqualTo("semver");
        await Assert.That(ReferenceEquals(model.Groups["usdassetgroups"].Resources["usdassets"],
            model.Groups["usdschemaplugingroups"].Resources["usdassets"])).IsTrue();
    }

    [Test]
    public async Task WotModelDefinesVersionedThingModelsAndThingDescriptions()
    {
        var groups = BuiltInRegistryModels.Compile(RegistryModelKind.Wot).Groups;
        var thingModels = groups["thingmodelgroups"].Resources["thingmodels"];
        var thingDescriptions = groups["thingdescriptiongroups"].Resources["thingdescriptions"];

        await Assert.That(thingModels.HasDocument).IsTrue();
        await Assert.That(thingModels.VersionMode).IsEqualTo("semver");
        await Assert.That(thingModels.SingleVersionRoot).IsTrue();
        await Assert.That(thingModels.Attributes["versionorigin"].Required).IsTrue();
        await Assert.That(thingDescriptions.HasDocument).IsTrue();
        await Assert.That(thingDescriptions.VersionMode).IsEqualTo("semver");
        await Assert.That(thingDescriptions.SingleVersionRoot).IsTrue();
        await Assert.That(thingDescriptions.Attributes["versionorigin"].Required).IsTrue();

        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Wot);
        var modelResource = source.RootElement.GetProperty("groups").GetProperty("thingmodelgroups")
            .GetProperty("resources").GetProperty("thingmodels");
        await Assert.That(modelResource.GetProperty("metaattributes").GetProperty("compatibility")
            .GetProperty("default").GetString()).IsEqualTo("backward");
    }

    [Test]
    public async Task MediaModelResolvesItsPinnedDependenciesWithoutChangingTheGeneralComposite()
    {
        var media = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var endpoint = media.Groups["endpoints"];
        await Assert.That(string.Join(",", media.Groups.Keys.Order(StringComparer.Ordinal)))
            .IsEqualTo("endpoints,messagegroups");
        await Assert.That(endpoint.Annotations.ModelVersion).IsEqualTo("1.0-rc4");
        await Assert.That(endpoint.Attributes["usage"].Type).IsEqualTo(RegistryValueType.Array);
        await Assert.That(endpoint.Attributes["usage"].Required).IsFalse();
        await Assert.That(endpoint.Attributes["usage"].Item!.Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(string.Join(",", endpoint.Attributes["usage"].Item!.EnumValues.Select(static value => value.GetString())))
            .IsEqualTo("subscriber,consumer,producer");
        await Assert.That(media.Groups["messagegroups"].Resources.ContainsKey("messages")).IsTrue();
        await Assert.That(endpoint.Attributes["protocol"].IfValues["WebRTC"]["protocoloptions"].Attributes["signaling"].Required)
            .IsTrue();
        var composite = BuiltInRegistryModels.CompileAll();
        await Assert.That(composite.Groups["endpoints"].Attributes["protocol"].IfValues.ContainsKey("WebRTC")).IsFalse();
        await Assert.That(BuiltInRegistryModels.CompileForServer(RegistryModelKind.Media).EffectiveModel.RootElement.GetRawText())
            .IsEqualTo(media.EffectiveModel.RootElement.GetRawText());
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.Media);
        await Assert.That(source.RootElement.GetProperty("groups").GetProperty("endpoints").GetProperty("$include").GetString())
            .IsEqualTo("sources/endpoint-model.source.json#/groups/endpoints");
    }

    [Test]
    [Arguments("SRT", "mpegts")]
    [Arguments("WebRTC", "srtp")]
    [Arguments("RTSP/1.0", "rtp,rtp-mpegts")]
    [Arguments("RTSP/2.0", "")]
    [Arguments("RTP/2", "rtp,rtp-mpegts")]
    [Arguments("MPEGTS-UDP", "mpegts")]
    [Arguments("RTMP/1.0", "flv")]
    [Arguments("HLS", "")]
    [Arguments("DASH", "")]
    [Arguments("RIST-Simple/2020", "rtp-mpegts")]
    [Arguments("RIST-Main/2024", "rtp-mpegts")]
    public async Task CompiledMediaModelRetainsProtocolOptionsAndExactStreamEnums(string protocol, string formats)
    {
        var model = BuiltInRegistryModels.Compile(RegistryModelKind.Media);
        var options = model.Groups["endpoints"].Attributes["protocol"].IfValues[protocol]["protocoloptions"];
        await Assert.That(options.Type).IsEqualTo(RegistryValueType.Object);
        await Assert.That(options.Attributes["deployed"].Type).IsEqualTo(RegistryValueType.Boolean);
        await Assert.That(options.Attributes["deployed"].DefaultValue.GetBoolean()).IsTrue();
        await Assert.That(options.Attributes["endpoints"].Type).IsEqualTo(RegistryValueType.Array);
        await Assert.That(options.Attributes["endpoints"].Item!.Attributes["uri"].Type).IsEqualTo(RegistryValueType.Uri);
        await Assert.That(options.Attributes.ContainsKey("authorization")).IsTrue();
        await Assert.That(options.Attributes.ContainsKey("*")).IsTrue();
        if (formats.Length == 0)
        {
            await Assert.That(options.Attributes.ContainsKey("streamformat")).IsFalse();
            await Assert.That(options.Attributes.ContainsKey("videocodec")).IsFalse();
            await Assert.That(options.Attributes.ContainsKey("audiocodec")).IsFalse();
        }
        else
        {
            await Assert.That(options.Attributes["streamformat"].Type).IsEqualTo(RegistryValueType.String);
            await Assert.That(options.Attributes["streamformat"].Strict).IsTrue();
            await Assert.That(string.Join(",", options.Attributes["streamformat"].EnumValues.Select(static value => value.GetString())))
                .IsEqualTo(formats);
            await Assert.That(options.Attributes["videocodec"].EnumValues).IsEmpty();
            await Assert.That(options.Attributes["audiocodec"].EnumValues).IsEmpty();
        }
    }

    [Test]
    public async Task CompiledEndpointModelsExposeCanonicalHttpOptions()
    {
        var endpoint = BuiltInRegistryModels.Compile(RegistryModelKind.Endpoint)
            .Groups["endpoints"].Attributes["protocol"].IfValues["HTTP"]["protocoloptions"];

        await Assert.That(endpoint.Type).IsEqualTo(RegistryValueType.Any);
    }

    [Test]
    public async Task CompiledMessageModelsRetainOpaqueCanonicalHttpDeclarations()
    {
        var message = BuiltInRegistryModels.Compile(RegistryModelKind.Message)
            .Groups["messagegroups"].Resources["messages"].Attributes["protocol"].IfValues["HTTP"]["protocoloptions"];

        await Assert.That(message.Type).IsEqualTo(RegistryValueType.Object);
        await Assert.That(message.Attributes["headers"].Type).IsEqualTo(RegistryValueType.Array);
        await Assert.That(message.Attributes["headers"].Item!.Type).IsEqualTo(RegistryValueType.Any);
        await Assert.That(message.Attributes["path"].Type).IsEqualTo(RegistryValueType.UriTemplate);
        await Assert.That(message.Attributes["method"].Type).IsEqualTo(RegistryValueType.String);
        await Assert.That(message.Attributes["status"].Type).IsEqualTo(RegistryValueType.StringTemplate);
    }

    [Test]
    public async Task MessageBinaryAlternativesAndOrderedKafkaDeclarationsCompile()
    {
        var protocols = BuiltInRegistryModels.Compile(RegistryModelKind.Message)
            .Groups["messagegroups"].Resources["messages"].Attributes["protocol"].IfValues;
        var kafka = protocols["KAFKA"]["protocoloptions"].Attributes;
        await Assert.That(kafka["headers"].Type).IsEqualTo(RegistryValueType.Array);
        await Assert.That(kafka["headers"].Item!.Type).IsEqualTo(RegistryValueType.Any);
        await Assert.That(kafka["key_binary"].Type).IsEqualTo(RegistryValueType.Binary);
        await Assert.That(kafka.ContainsKey("key_base64")).IsFalse();
        await Assert.That(protocols["MQTT/5.0"]["protocoloptions"].Attributes["correlation_data_binary"].Type)
            .IsEqualTo(RegistryValueType.Binary);
    }

    [Test]
    public async Task CompiledMediaModelExposesCanonicalHttpEndpointOptions()
    {
        var endpoint = BuiltInRegistryModels.Compile(RegistryModelKind.Media)
            .Groups["endpoints"].Attributes["protocol"].IfValues["HTTP"]["protocoloptions"];

        await Assert.That(endpoint.Type).IsEqualTo(RegistryValueType.Object);
        await Assert.That(endpoint.Attributes.ContainsKey("endpoints")).IsTrue();
        await Assert.That(endpoint.Attributes.ContainsKey("authorization")).IsTrue();
    }

    [Test]
    [Arguments(RegistryModelKind.Endpoint)]
    [Arguments(RegistryModelKind.Message)]
    [Arguments(RegistryModelKind.CloudEvents)]
    [Arguments(RegistryModelKind.Media)]
    public async Task PackagedAndIncludedModelsDoNotAddVersionedHttpBranches(RegistryModelKind kind)
    {
        var model = BuiltInRegistryModels.Compile(kind);
        foreach (var protocol in new[] { "HTTP/1.1", "HTTP/2", "HTTP/3" })
        {
            if (kind != RegistryModelKind.Message)
            {
                var endpoint = model.Groups["endpoints"].Attributes["protocol"].IfValues;
                await Assert.That(endpoint.ContainsKey("HTTP")).IsTrue();
                await Assert.That(endpoint.ContainsKey(protocol)).IsFalse();
            }
            if (kind != RegistryModelKind.Endpoint)
            {
                var message = model.Groups["messagegroups"].Resources["messages"].Attributes["protocol"].IfValues;
                await Assert.That(message.ContainsKey("HTTP")).IsTrue();
                await Assert.That(message.ContainsKey(protocol)).IsFalse();
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompositeModelsDoNotAddVersionedHttpBranches(bool serverPreset)
    {
        var model = serverPreset ? BuiltInRegistryModels.CompileAllForServer() : BuiltInRegistryModels.CompileAll();
        var endpoint = model.Groups["endpoints"].Attributes["protocol"].IfValues;
        var message = model.Groups["messagegroups"].Resources["messages"].Attributes["protocol"].IfValues;
        await Assert.That(endpoint.ContainsKey("HTTP")).IsTrue();
        await Assert.That(message.ContainsKey("HTTP")).IsTrue();
        foreach (var protocol in new[] { "HTTP/1.1", "HTTP/2", "HTTP/3" })
        {
            await Assert.That(endpoint.ContainsKey(protocol)).IsFalse();
            await Assert.That(message.ContainsKey(protocol)).IsFalse();
        }
    }

    [Test]
    [Arguments("media-endpoints-options", "4fcf905ad2ca26ea8ce03d5ee0a92338622733f313bbca8dd7543a7b2f04d8fb")]
    [Arguments("media-endpoints-endpoint-source", "866663068e77a1a3a09489e4008f9e2ff7b7bbb5b0e1ff0c75bccec4390d3c74")]
    [Arguments("media-endpoints-endpoint-source-legacy", "e1acb299119866671bcc2b8561ddc240c7c85261740f91b732e13a799bd04f4b")]
    [Arguments("media-endpoints-message-source", "cae588db40f354f65151e55247f7025299f1fd4a24aab334962404dc8b7086f3")]
    [Arguments("media-endpoints-message-source-legacy", "473ad3ea899db6ea4cf5c9a11014901be1eb947ec117fc750c40628f54fde2d9")]
    public async Task MediaPackagedDependencyBytesMatchPublisherSnapshotDigests(string name, string expected)
    {
        using var source = typeof(BuiltInRegistryModels).Assembly.GetManifestResourceStream(
            "XRegistry.Models.BuiltIn." + name + ".json")
            ?? throw new InvalidDataException("A pinned Media dependency is missing.");
        await Assert.That(Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant()).IsEqualTo(expected);
    }

    [Test]
    public async Task SourceLoadingPreservesUnexpandedCloudEventsIncludes()
    {
        using var source = BuiltInRegistryModels.LoadSource(RegistryModelKind.CloudEvents);
        var includes = source.RootElement.GetProperty("groups").GetProperty("$includes");

        await Assert.That(includes.GetArrayLength()).IsEqualTo(3);
        await Assert.That(includes[0].GetString()).IsEqualTo("../endpoint/model.json#/groups");
        await Assert.That(includes[1].GetString()).IsEqualTo("../message/model.json#/groups");
        await Assert.That(includes[2].GetString()).IsEqualTo("../schema/model.json#/groups");
    }

    [Test]
    public async Task LoadedDocumentsHaveIndependentCallerOwnedLifetimes()
    {
        using var first = BuiltInRegistryModels.LoadSource(RegistryModelKind.OpenUsd);
        using var second = BuiltInRegistryModels.LoadSource(RegistryModelKind.OpenUsd);
        first.Dispose();

        await Assert.That(second.RootElement.GetProperty("groups").GetProperty("usdassetgroups")
            .GetProperty("singular").GetString()).IsEqualTo("usdassetgroup");
        await Assert.That(second.RootElement.GetProperty("groups").GetProperty("usdschemaplugingroups")
            .GetProperty("singular").GetString()).IsEqualTo("usdschemaplugingroup");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(int.MaxValue)]
    public async Task UnknownModelKindIsRejected(int value)
    {
        await Assert.That(() =>
        {
            using var source = BuiltInRegistryModels.OpenSource((RegistryModelKind)value);
        }).Throws<ArgumentOutOfRangeException>();
    }
}
