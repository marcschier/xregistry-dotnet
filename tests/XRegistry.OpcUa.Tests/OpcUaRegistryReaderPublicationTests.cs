// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Federation;
using XRegistry.Publication;

namespace XRegistry.OpcUa.Tests;

public partial class OpcUaRegistryReaderTests
{
    private const string PublicationChannel = "/publications/team-a/channels/stable";
    private const string PublicationScope = "urn:example:release";
    private const string PublicationEndpoint = "opc.tcp://localhost:4840";

    [Test]
    [Arguments("source-snapshot", false, "missing_capture_provenance", "/requiredExtensions")]
    [Arguments("assembled", true, "atomic_capture_unavailable", "/capture")]
    [Arguments("live-observation", true, "atomic_capture_unavailable", "/capture")]
    public async Task NativePublicationRejectsUnprovenCaptureBeforeOpeningRegistry(
        string capture, bool atomic, string code, string path)
    {
        var fixture = await OpenPublicationSource(capture);
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(new OpcUaPublicationReadBinding(fixture.Access, fixture.Source)),
            requireAtomicSourceCapture: atomic);
        var failure = await Assert.ThrowsAsync<PublicationException>(async () =>
            await client.OpenChannelAsync(fixture.Access, PublicationChannel));
        await Assert.That(failure!.Code).IsEqualTo(code);
        await Assert.That(failure.Path).IsEqualTo(path);
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata|snapshot-version");
    }

    [Test]
    public async Task NativePublicationRejectsTamperedBytesWithoutReselectingTheChannel()
    {
        var fixture = await OpenPublicationSource();
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(new OpcUaPublicationReadBinding(fixture.Access, fixture.Source)));
        var opened = await client.OpenChannelAsync(fixture.Access, PublicationChannel);
        fixture.Document[0] ^= 1;
        var failure = await Assert.ThrowsAsync<PublicationException>(async () =>
            await opened.ReadDocumentAsync("/sets/manual/documents/intro/versions/1"));
        await Assert.That(failure!.Code).IsEqualTo("digest_mismatch");
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles))
            .IsEqualTo("Model|Capabilities|Metadata|snapshot-version|registry-version|document-version");
    }

    [Test]
    [Arguments(0)]
    [Arguments(17)]
    [Arguments(18)]
    public async Task PublicationHeadRequiresAGuardedMappingEvenForEpochZero(int epoch)
    {
        var fixture = await OpenPublicationSource();
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);
        var channel = await binding.ReadChannelMetadataAsync(PublicationChannel);
        var before = fixture.Session.OpenedFiles.Count;
        var calls = fixture.Session.MethodCalls.Count;
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await binding.ReplaceChannelHeadAsync(PublicationChannel, channel.Head, epoch));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(fixture.Session.OpenedFiles.Count).IsEqualTo(before);
        await Assert.That(fixture.Session.MethodCalls.Count).IsEqualTo(calls);
        await Assert.That(fixture.Session.WrittenValues).IsEmpty();
        await Assert.That(fixture.Session.WrittenFiles).IsEmpty();
    }

    [Test]
    public async Task PublicationBindingReadsPinnedChannelAndExactVersionDocuments()
    {
        var fixture = await OpenPublicationSource();
        var client = new PublicationReadClient((_, _) =>
            ValueTask.FromResult<IPublicationReadBinding>(new OpcUaPublicationReadBinding(
                fixture.Access, fixture.Source)));

        var opened = await client.OpenChannelAsync(fixture.Access, PublicationChannel);
        var document = await opened.ReadDocumentAsync("/sets/manual/documents/intro/versions/1");

        await Assert.That(opened.OpenRecord.Channel!.Epoch).IsEqualTo(17);
        await Assert.That(opened.OpenRecord.Channel.Resource).IsEqualTo(PublicationChannel);
        await Assert.That(opened.OpenRecord.Snapshot.Reference.Version)
            .IsEqualTo(fixture.SnapshotVersion);
        await Assert.That(opened.GetExactManifestBytes().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(opened.GetExactRegistryBytes().SequenceEqual(fixture.Registry)).IsTrue();
        await Assert.That(document.SequenceEqual(fixture.Document)).IsTrue();
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles))
            .IsEqualTo("Model|Capabilities|Metadata|snapshot-version|registry-version|document-version");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task PublicationBindingRejectsSessionReplacementBeforeOrDuringRead(bool document, bool changesDuringRead)
    {
        var fixture = await OpenPublicationSource();
        var checks = 0;
        var before = fixture.Session.OpenedFiles.Count;
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source,
            () => ++checks == 1 && changesDuringRead);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
        {
            if (document)
            {
                await using var unexpected = await binding.OpenVersionDocumentAsync("/publications/team-a/objects/document/versions/content");
            }
            else
            {
                _ = await binding.ReadChannelMetadataAsync(PublicationChannel);
            }
        });

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(fixture.Session.OpenedFiles.Count - before).IsEqualTo(changesDuringRead ? 1 : 0);
    }

    [Test]
    [Arguments("same", false)]
    [Arguments("advanced", false)]
    [Arguments("size", true)]
    [Arguments("digest", true)]
    [Arguments("endpoint", true)]
    [Arguments("scope", true)]
    [Arguments("regressed", true)]
    public async Task PublicationBindingDetectsContradictoryChannelObservations(string change, bool conflict)
    {
        var fixture = await OpenPublicationSource();
        var next = JsonNode.Parse(fixture.Session.Chunks[0])!;
        var meta = next["meta"]!;
        switch (change)
        {
            case "size": meta["head"]!["size"] = fixture.Manifest.Length + 1; break;
            case "digest": meta["head"]!["digest"] = "sha256:" + new string('b', 64); break;
            case "endpoint": meta["head"]!["reference"]!["registry"]!["endpoint"] = "opc.tcp://other.example:4840"; break;
            case "scope": meta["scope"] = "urn:example:other"; meta["epoch"] = 18; break;
            case "regressed": meta["epoch"] = 16; break;
            case "advanced": meta["epoch"] = 18; break;
        }
        fixture.Session.AdvanceMetadataRevisionOnOpen = true;
        fixture.Session.MetadataRevisionAfterOpen = Encoding.UTF8.GetBytes(next.ToJsonString());
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);
        var initial = await binding.ReadChannelMetadataAsync(PublicationChannel);
        await Assert.That(initial.Epoch).IsEqualTo(17);
        const string equivalent = "/publications/team-a/channels/%73table";
        if (conflict)
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await binding.ReadChannelMetadataAsync(equivalent));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        }
        else
        {
            var observed = await binding.ReadChannelMetadataAsync(equivalent);
            await Assert.That(observed.Epoch).IsEqualTo(change == "advanced" ? 18 : 17);
            await Assert.That(observed.Head.Digest).IsEqualTo(initial.Head.Digest);
        }
        await Assert.That(NodeIdTrace(fixture.Session.ClosedFiles)).IsEqualTo("Model|Capabilities|Metadata|Metadata");
    }

    [Test]
    public async Task PublicationBindingKeepsMetadataRevisionPinnedDuringChannelMovement()
    {
        var fixture = await OpenPublicationSource();
        fixture.Session.AdvanceMetadataRevisionOnOpen = true;
        var advanced = JsonNode.Parse(fixture.Session.Chunks[0])!.AsObject();
        var nextDigest = new string('b', 64);
        const string nextEndpoint = "opc.tcp://next.example.test:4840";
        advanced["meta"]!["epoch"] = 18;
        advanced["meta"]!["head"]!["digest"] = "sha256:" + nextDigest;
        advanced["meta"]!["head"]!["size"] = 123;
        advanced["meta"]!["head"]!["reference"]!["version"] =
            $"/publications/team-a/snapshots/{nextDigest}/versions/manifest";
        advanced["meta"]!["head"]!["reference"]!["registry"]!["endpoint"] = nextEndpoint;
        advanced["meta"]!["head"]!["reference"]!["registry"]!["parameters"]!["registryroot"] = "i=86";
        fixture.Session.MetadataRevisionAfterOpen = Encoding.UTF8.GetBytes(advanced.ToJsonString());
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        var selection = await binding.ReadChannelMetadataAsync(PublicationChannel);
        var nextSelection = await binding.ReadChannelMetadataAsync(PublicationChannel);

        await Assert.That(selection.Scope).IsEqualTo(PublicationScope);
        await Assert.That(selection.Epoch).IsEqualTo(17);
        await Assert.That(selection.Head.Reference.Version).IsEqualTo(fixture.SnapshotVersion);
        await Assert.That(selection.Head.Digest)
            .IsEqualTo("sha256:" + Convert.ToHexString(SHA256.HashData(fixture.Manifest)).ToLowerInvariant());
        await Assert.That(selection.Head.Size).IsEqualTo(fixture.Manifest.Length);
        await Assert.That(selection.Head.Reference.Registry.Endpoint).IsEqualTo(PublicationEndpoint);
        await Assert.That(selection.Head.Reference.Registry.Parameters["registryroot"]).IsEqualTo("i=85");
        await Assert.That(nextSelection.Scope).IsEqualTo(PublicationScope);
        await Assert.That(nextSelection.Epoch).IsEqualTo(18);
        await Assert.That(nextSelection.Head.Reference.Version)
            .IsEqualTo($"/publications/team-a/snapshots/{nextDigest}/versions/manifest");
        await Assert.That(nextSelection.Head.Digest).IsEqualTo("sha256:" + nextDigest);
        await Assert.That(nextSelection.Head.Size).IsEqualTo(123);
        await Assert.That(nextSelection.Head.Reference.Registry.Endpoint).IsEqualTo(nextEndpoint);
        await Assert.That(nextSelection.Head.Reference.Registry.Parameters["registryroot"]).IsEqualTo("i=86");
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles))
            .IsEqualTo("Model|Capabilities|Metadata|Metadata");
        await Assert.That(NodeIdTrace(fixture.Session.ClosedFiles))
            .IsEqualTo("Model|Capabilities|Metadata|Metadata");
    }

    [Test]
    [Arguments("scope")]
    [Arguments("head")]
    [Arguments("epoch")]
    public async Task PublicationBindingRejectsIncompleteChannelMeta(string missing)
    {
        var fixture = await OpenPublicationSource();
        var meta = JsonNode.Parse(fixture.Session.Chunks[0])!.AsObject();
        meta["meta"]!.AsObject().Remove(missing);
        fixture.Session.Chunks[0] = Encoding.UTF8.GetBytes(meta.ToJsonString());
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.ReadChannelMetadataAsync(PublicationChannel));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
    }

    [Test]
    [Arguments("17.0", 17L)]
    [Arguments("170e-1", 17L)]
    [Arguments("-0", 0L)]
    [Arguments("4294967295.0", 4294967295L)]
    public async Task PublicationBindingReadsExactIntegerEpochSpellings(string token, long expected)
    {
        var fixture = await OpenPublicationSource();
        var metadata = JsonNode.Parse(fixture.Session.Chunks[0])!.AsObject();
        metadata["meta"]!["epoch"] = JsonNode.Parse(token);
        fixture.Session.Chunks[0] = Encoding.UTF8.GetBytes(metadata.ToJsonString());
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        var selection = await binding.ReadChannelMetadataAsync(PublicationChannel);

        await Assert.That(selection.Epoch).IsEqualTo(expected);
    }

    [Test]
    [Arguments("-1")]
    [Arguments("1.5")]
    [Arguments("4294967296")]
    [Arguments("1e100")]
    [Arguments("\"17\"")]
    [Arguments("true")]
    public async Task PublicationBindingRejectsInvalidOrOutOfRangeEpochs(string token)
    {
        var fixture = await OpenPublicationSource();
        var metadata = JsonNode.Parse(fixture.Session.Chunks[0])!.AsObject();
        metadata["meta"]!["epoch"] = JsonNode.Parse(token);
        fixture.Session.Chunks[0] = Encoding.UTF8.GetBytes(metadata.ToJsonString());
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.ReadChannelMetadataAsync(PublicationChannel));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
    }

    [Test]
    [Arguments("/publications/team-a/channels/stable$details")]
    [Arguments("/publications/team-a/objects/capture")]
    [Arguments("/publications/team-a/channels/stable/versions/1")]
    public async Task PublicationBindingRejectsNonChannelPathsBeforeReading(string resource)
    {
        var fixture = await OpenPublicationSource();
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.ReadChannelMetadataAsync(resource));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task PublicationBindingRejectsMalformedHeadWithoutSelectingADefault()
    {
        var fixture = await OpenPublicationSource();
        var metadata = JsonNode.Parse(fixture.Session.Chunks[0])!.AsObject();
        metadata["meta"]!["head"]!["digest"] = "sha256:invalid";
        fixture.Session.Chunks[0] = Encoding.UTF8.GetBytes(metadata.ToJsonString());
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        var error = await Assert.ThrowsAsync<PublicationException>(
            async () => await binding.ReadChannelMetadataAsync(PublicationChannel));

        await Assert.That(error!.Code).IsEqualTo("invalid_digest");
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
    }

    [Test]
    public async Task PublicationBindingCancellationAfterMetadataReadDoesNotReturnASelection()
    {
        var fixture = await OpenPublicationSource();
        using var cancellation = new CancellationTokenSource();
        fixture.Session.AfterClose = cancellation.Cancel;
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await binding.ReadChannelMetadataAsync(PublicationChannel, cancellation.Token));

        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities|Metadata");
        await Assert.That(NodeIdTrace(fixture.Session.ClosedFiles)).IsEqualTo("Model|Capabilities|Metadata");
    }

    [Test]
    public async Task PublicationBindingResolvesEquivalentEscapingButRejectsWrongCaseVersion()
    {
        var fixture = await OpenPublicationSource();
        fixture.Session.Chunks.RemoveRange(0, 2);
        await using var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);
        var wrongCase = fixture.SnapshotVersion.Replace("/manifest", "/Manifest", StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<FederationException>(
            async () => await binding.OpenVersionDocumentAsync(wrongCase));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.NotFound);
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities");

        var escaped = fixture.SnapshotVersion.Replace("/manifest", "/%6danifest", StringComparison.Ordinal);
        await using var stream = await binding.OpenVersionDocumentAsync(escaped);
        using var content = new MemoryStream();
        await stream.CopyToAsync(content);

        await Assert.That(content.ToArray().SequenceEqual(fixture.Manifest)).IsTrue();
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles))
            .IsEqualTo("Model|Capabilities|snapshot-version");
    }

    [Test]
    public async Task PublicationBindingDoesNotFetchAnExternalVersionDocument()
    {
        var (session, source) = await OpenExternalReferenceSource();
        var access = new PublicationRegistryAccess("opcua", PublicationEndpoint,
            new Dictionary<string, string> { ["registryroot"] = "i=85" });
        await using var binding = new OpcUaPublicationReadBinding(access, source);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await binding.OpenVersionDocumentAsync("/teams/team-a/schemas/schema-a/versions/v1"));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(NodeIdTrace(session.OpenedFiles)).IsEqualTo("Model|Capabilities");
        await Assert.That(session.ExpandedNodeIdReads.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task PublicationBindingRejectsAnAliasSelectingADifferentExactVersion()
    {
        var session = SourceSession();
        ConfigureResourceAddressSpace(session);
        ConfigureAlias(session, true);
        var source = await OpenSource(session);
        session.Chunks.Add("target bytes"u8.ToArray());
        session.Chunks.Add([]);
        var access = new PublicationRegistryAccess("opcua", PublicationEndpoint,
            new Dictionary<string, string> { ["registryroot"] = "i=85" });
        await using var binding = new OpcUaPublicationReadBinding(access, source);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await binding.OpenVersionDocumentAsync("/teams/team-a/schemas/schema-alias/versions/v1"));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
        await Assert.That(NodeIdTrace(session.OpenedFiles))
            .IsEqualTo("Model|Capabilities|schema-a-default-v1");
    }

    [Test]
    public async Task PublicationBindingRejectsUseAfterDisposal()
    {
        var fixture = await OpenPublicationSource();
        var binding = new OpcUaPublicationReadBinding(fixture.Access, fixture.Source);
        await binding.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await binding.ReadChannelMetadataAsync(PublicationChannel));
        await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await binding.OpenVersionDocumentAsync(fixture.SnapshotVersion));
        await Assert.That(NodeIdTrace(fixture.Session.OpenedFiles)).IsEqualTo("Model|Capabilities");
    }

    [Test]
    public async Task PublicationAccessMustMatchAndSnapshotTheConnectedTarget()
    {
        var target = OpcUaFederationTargetTests.Target(
            """{"registryroot":"i=85","applicationuri":"urn:example:server","transportprofileuri":"urn:example:transport"}""");
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["registryroot"] = "i=85",
            ["applicationuri"] = "urn:example:server",
            ["transportprofileuri"] = "urn:example:transport"
        };
        var access = new PublicationRegistryAccess("opcua", target.Endpoint, parameters);

        var selected = OpcUaPublicationReadBinding.ValidateAccess(access, target);
        parameters["registryroot"] = "i=86";

        await Assert.That(selected.Parameters["registryroot"]).IsEqualTo("i=85");
        var error = await Assert.ThrowsAsync<FederationException>(() => Task.Run(() =>
            OpcUaPublicationReadBinding.ValidateAccess(access, target)));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    [Arguments("binding")]
    [Arguments("endpoint")]
    [Arguments("registryroot")]
    [Arguments("applicationuri")]
    [Arguments("transportprofileuri")]
    [Arguments("unknown")]
    public async Task PublicationAccessRejectsMismatchedConnectionBeforeReading(string field)
    {
        var target = OpcUaFederationTargetTests.Target(
            """{"registryroot":"i=85","applicationuri":"urn:example:server","transportprofileuri":"urn:example:transport"}""");
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["registryroot"] = "i=85",
            ["applicationuri"] = "urn:example:server",
            ["transportprofileuri"] = "urn:example:transport"
        };
        var access = new PublicationRegistryAccess("opcua", target.Endpoint, parameters);
        switch (field)
        {
            case "binding": access = access with { Binding = "http" }; break;
            case "endpoint": access = access with { Endpoint = "opc.tcp://other:4840" }; break;
            case "registryroot": parameters["registryroot"] = "i=86"; break;
            case "applicationuri": parameters.Remove("applicationuri"); break;
            case "transportprofileuri": parameters["transportprofileuri"] = "urn:other"; break;
            case "unknown": parameters["unknown"] = "value"; break;
        }

        var error = await Assert.ThrowsAsync<FederationException>(() => Task.Run(() =>
            OpcUaPublicationReadBinding.ValidateAccess(access, target)));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    private static async ValueTask<PublicationFixture> OpenPublicationSource(string capture = "assembled")
    {
        const string model = """
            {"groups":{"publications":{"singular":"publication","resources":{
              "channels":{"singular":"channel","hasdocument":false,"maxversions":1,
                "metaattributes":{"scope":"uri","head":{"type":"object","attributes":{
                  "reference":"any","digest":"string","size":"uinteger"}}}},
              "snapshots":{"singular":"snapshot"},
              "objects":{"singular":"object"}
            }}}}
            """;
        const string registryVersion = "/publications/team-a/objects/capture/versions/content";
        const string documentVersion = "/publications/team-a/objects/document/versions/content";
        var registry = Encoding.UTF8.GetBytes("""{"registryid":"captured"}""");
        var document = Encoding.UTF8.GetBytes("retained document");
        var access = new PublicationRegistryAccess("opcua", PublicationEndpoint,
            new Dictionary<string, string> { ["registryroot"] = "i=85" });

        JsonObject Descriptor(string version, byte[] bytes) => new()
        {
            ["reference"] = new JsonObject
            {
                ["registry"] = new JsonObject
                {
                    ["binding"] = "opcua",
                    ["endpoint"] = PublicationEndpoint,
                    ["parameters"] = new JsonObject { ["registryroot"] = "i=85" }
                },
                ["version"] = version
            },
            ["digest"] = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            ["size"] = bytes.Length
        };

        var manifestJson = new JsonObject
        {
            ["format"] = "xregistry-publication/1",
            ["scope"] = PublicationScope,
            ["capture"] = capture,
            ["completeness"] = "linked",
            ["registry"] = Descriptor(registryVersion, registry),
            ["documents"] = new JsonArray(new JsonObject
            {
                ["viewVersion"] = "/sets/manual/documents/intro/versions/1",
                ["originRegistry"] = "urn:example:origin",
                ["originVersion"] = "/sets/manual/documents/intro/versions/1",
                ["base"] = "urn:example:document",
                ["content"] = Descriptor(documentVersion, document)
            })
        };
        var manifest = Encoding.UTF8.GetBytes(manifestJson.ToJsonString());
        var snapshotId = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
        var snapshotVersion = $"/publications/team-a/snapshots/{snapshotId}/versions/manifest";
        var channel = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["scope"] = PublicationScope,
                ["epoch"] = 17,
                ["head"] = Descriptor(snapshotVersion, manifest)
            }
        }.ToJsonString());

        var session = SourceSession(model);
        var channelType = new NodeId("MetadataResourceType", 1);
        var channelNode = new NodeId("publication-channel", 1);
        var snapshotNode = new NodeId("snapshot", 1);
        var registryNode = new NodeId("registry-object", 1);
        var documentNode = new NodeId("document-object", 1);
        session.JsonValues["group:GroupId"] = Value("\"team-a\"", BuiltInType.String);
        session.JsonValues["group:Xid"] = Value("\"/publications/team-a\"", BuiltInType.String);
        session.JsonValues["group:Epoch"] = Value("2", BuiltInType.UInt32);
        session.JsonValues["group:CreatedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["group:ModifiedAt"] = Value("\"2026-01-01T00:00:00Z\"", BuiltInType.DateTime);
        session.JsonValues["group:Name"] = Value("\"Team A\"", BuiltInType.String);
        session.BrowsePages[GroupNode] = new([new([
            .. GroupPropertiesPage().References,
            TypedObjectRef("stable", channelNode, channelType),
            TypedObjectRef(snapshotId, snapshotNode, ResourceType),
            TypedObjectRef("capture", registryNode, ResourceType),
            TypedObjectRef("document", documentNode, ResourceType)
        ])]);
        session.BrowsePages[channelNode] = new([new([
            VariableRef("ResourceId", "metadata"), VariableRef("VersionId", "metadata"),
            VariableRef("Xid", "metadata"), VariableRef("Epoch", "metadata"),
            VariableRef("Name", "metadata"), FileRef("Metadata")
        ])]);
        session.JsonValues["metadata:ResourceId"] = Value("\"stable\"", BuiltInType.String);
        session.JsonValues["metadata:VersionId"] = Value("\"channel-v1\"", BuiltInType.String);
        session.JsonValues["metadata:Xid"] = StringValue(PublicationChannel);
        session.JsonValues["metadata:Epoch"] = Value("1", BuiltInType.UInt32);
        session.JsonValues["metadata:Name"] = Value("\"Stable\"", BuiltInType.String);
        ConfigurePublicationDocument(session, snapshotNode, "snapshots", snapshotId, "manifest", "snapshot");
        ConfigurePublicationDocument(session, registryNode, "objects", "capture", "content", "registry");
        ConfigurePublicationDocument(session, documentNode, "objects", "document", "content", "document");

        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId> { ["publications"] = GroupType },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("publications", "channels")] = OpcUaResourceTypeBinding.ForMetadataOnly(channelType),
                [("publications", "snapshots")] = new(ResourceType, ResourceVersionsType),
                [("publications", "objects")] = new(ResourceType, ResourceVersionsType)
            }, AttributesType, GroupCollectionType, ResourceCollectionType);
        var source = await OpenSource(session, types);
        foreach (var bytes in new[] { channel, manifest, registry, document })
        {
            session.Chunks.Add(bytes);
            session.Chunks.Add([]);
        }
        return new(session, source, access, snapshotVersion, manifest, registry, document);
    }

    private static void ConfigurePublicationDocument(FakeSession session, NodeId resource, string collection,
        string id, string version, string prefix)
    {
        var versions = new NodeId(prefix + "-versions", 1);
        var exact = new NodeId(prefix + "-version", 1);
        var resourceXid = $"/publications/team-a/{collection}/{id}";
        session.BrowsePages[resource] = new([new([
            VariableRef("ResourceId", prefix + "-resource"), VariableRef("VersionId", prefix + "-resource"),
            VariableRef("Xid", prefix + "-resource"), VariableRef("MetaEpoch", prefix + "-resource"),
            TypedObjectRef("Versions", versions, ResourceVersionsType)
        ])]);
        session.BrowsePages[versions] = new([new([TypedObjectRef(version, exact, ResourceType)])]);
        session.BrowsePages[exact] = new([new([
            VariableRef("ResourceId", prefix + "-version"), VariableRef("VersionId", prefix + "-version"),
            VariableRef("Xid", prefix + "-version"), VariableRef("Epoch", prefix + "-version")
        ])]);
        session.JsonValues[prefix + "-resource:ResourceId"] = StringValue(id);
        session.JsonValues[prefix + "-resource:VersionId"] = StringValue(version);
        session.JsonValues[prefix + "-resource:Xid"] = StringValue(resourceXid);
        session.JsonValues[prefix + "-resource:MetaEpoch"] = Value("1", BuiltInType.UInt32);
        session.JsonValues[prefix + "-version:ResourceId"] = StringValue(id);
        session.JsonValues[prefix + "-version:VersionId"] = StringValue(version);
        session.JsonValues[prefix + "-version:Xid"] = StringValue(resourceXid + "/versions/" + version);
        session.JsonValues[prefix + "-version:Epoch"] = Value("1", BuiltInType.UInt32);
    }

    private sealed record PublicationFixture(FakeSession Session, OpcUaRegistryReadSource Source,
        PublicationRegistryAccess Access, string SnapshotVersion, byte[] Manifest, byte[] Registry, byte[] Document);
}
