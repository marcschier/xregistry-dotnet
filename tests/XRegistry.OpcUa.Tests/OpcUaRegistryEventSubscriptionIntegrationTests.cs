// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Identity;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Bindings.OpcUa.Server;
using XRegistry.Federation;
using XRegistry.Publication;
using XRegistry.Server;

namespace XRegistry.OpcUa.Tests;

public class OpcUaRegistryEventSubscriptionIntegrationTests
{
    private const string ChannelMetadataType = "ChannelMetadataType";
    private const string CompanionNamespaceUri = "http://opcfoundation.org/UA/xRegistry/";
    private static readonly byte[] ExpectedVersionDocument = [0x00, 0x7f, 0x80, 0xff];
    private static readonly byte[] InitialWritableDocument = "initial document"u8.ToArray();
    private const string EventCorrelationId = "integration-interaction";
    private const string EventSourceUrl = "https://registry.example.test";
    private const string EventTime = "2026-09-15T12:30:45Z";
    private static readonly DateTimeOffset FixedEventTime = new(2026, 9, 15, 12, 30, 45, TimeSpan.Zero);

    [Test]
    public async Task ServerStartupRetriesAnOccupiedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ExclusiveAddressUse = true;
        listener.Start();
        var occupiedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var attempts = 0;

        await using var server = await InProcessRegistryServer.StartAsync(
            host: "127.0.0.1",
            portSelector: () => Interlocked.Increment(ref attempts) == 1
                ? occupiedPort : InProcessRegistryServer.GetFreePort());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(new Uri(server.Endpoint).Port).IsNotEqualTo(occupiedPort);
        await Assert.That(connection.SpecVersion).IsEqualTo("1.0");
    }

    [Test]
    public async Task PublicationBindingReadsLiveChannelAndExactVersionAndRetainsConnectionOwnership()
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            alternateModelLayout: true, includePublicationChannel: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        var root = $"nsu={Uri.EscapeDataString(InProcessRegistryServer.NamespaceUri)};s=Registry";
        var access = new PublicationRegistryAccess("opcua", server.Endpoint,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["registryroot"] = root });
        var wrongAccess = access with
        {
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["registryroot"] = "i=85" }
        };
        var typeMap = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["departments"] = server.GroupType },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [("departments", "metadata")] = OpcUaResourceTypeBinding.ForMetadataOnly(server.MetadataResourceType),
                [("departments", "channels")] = OpcUaResourceTypeBinding.ForMetadataOnly(
                    new NodeId(ChannelMetadataType, server.GroupType.NamespaceIndex)),
                [("departments", "artifacts")] = new(server.VersionedResourceType, server.ResourceVersionsType)
            }, new NodeId("AttributesType", server.GroupType.NamespaceIndex), server.GroupCollectionType,
            server.ResourceCollectionType);
        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaPublicationReadBinding.OpenAsync(
                wrongAccess, connection, typeMap, deadline.Token));
        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);

        var binding = await OpcUaPublicationReadBinding.OpenAsync(
            access, connection, typeMap, deadline.Token);
        await using (binding)
        {
            var channel = await binding.ReadChannelMetadataAsync(
                "/departments/team-a/channels/stable", deadline.Token);
            await Assert.That(channel.Scope).IsEqualTo("urn:example:release");
            await Assert.That(channel.Epoch).IsEqualTo(17);
            await Assert.That(channel.Head.Reference.Version)
                .IsEqualTo($"/publications/team/snapshots/{new string('a', 64)}/versions/manifest");
            await using var stream = await binding.OpenVersionDocumentAsync(
                "/departments/team-a/artifacts/versioned-a/versions/v1", deadline.Token);
            var actual = new byte[ExpectedVersionDocument.Length];
            await stream.ReadExactlyAsync(actual, deadline.Token);
            await Assert.That(actual).IsEquivalentTo(ExpectedVersionDocument, EqualityComparer<byte>.Default);
            await Assert.That(stream.ReadByte()).IsEqualTo(-1);
        }

        var specVersion = await connection.Reader.ReadSpecVersionAsync(
            connection.RegistryRoot, static version => version == "1.0", deadline.Token);
        await Assert.That(specVersion).IsEqualTo("1.0");
    }

    [Test]
    public async Task ServerStartupDoesNotRetryNonCollisionFailures()
    {
        var attempts = 0;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await InProcessRegistryServer.StartAsync(portSelector: () =>
            {
                attempts++;
                throw new InvalidOperationException("port-selection-failure");
            }));

        await Assert.That(failure!.Message).IsEqualTo("port-selection-failure");
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    public async Task ServerStartupReportsRepeatedPortCollisions()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ExclusiveAddressUse = true;
        listener.Start();
        var occupiedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var attempts = 0;

        var failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
            await InProcessRegistryServer.StartAsync(
                host: "127.0.0.1",
                portSelector: () =>
                {
                    Interlocked.Increment(ref attempts);
                    return occupiedPort;
                }));

        await Assert.That(failure!.StatusCode.CodeBits).IsEqualTo(StatusCodes.BadNoCommunication.CodeBits);
        await Assert.That(attempts).IsEqualTo(5);
    }

    [Test]
    public async Task InlineExportReadsMixedResourceKindsThroughLiveOpcUaServices()
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            alternateModelLayout: true, includePublicationChannel: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, modelSourceProperty: "AuthoredModel");
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        var types = new OpcUaRegistryTypeMap(
            new Dictionary<string, NodeId>(StringComparer.Ordinal) { ["departments"] = server.GroupType },
            new Dictionary<(string, string), OpcUaResourceTypeBinding>
            {
                [("departments", "metadata")] = OpcUaResourceTypeBinding.ForMetadataOnly(server.MetadataResourceType),
                [("departments", "channels")] = OpcUaResourceTypeBinding.ForMetadataOnly(
                    new NodeId(ChannelMetadataType, server.GroupType.NamespaceIndex)),
                [("departments", "artifacts")] = new(server.VersionedResourceType, server.ResourceVersionsType)
            }, ObjectTypeIds.BaseObjectType, server.GroupCollectionType, server.ResourceCollectionType);
        var source = await OpcUaRegistryReadSource.OpenAsync(connection.Reader, connection.RegistryRoot,
            new("opcua", server.Endpoint), types, deadline.Token);

        var result = await source.ReadInlineExportAsync(ExpectedVersionDocument.Length,
            ["departments.channels.*", "departments.artifacts.*", "modelsource"], deadline.Token);
        var registry = result.Metadata.GetProperty("entity");
        var group = registry.GetProperty("departments").GetProperty("team-a");
        var channel = group.GetProperty("channels").GetProperty("stable");
        var artifact = group.GetProperty("artifacts").GetProperty("versioned-a");
        var version = artifact.GetProperty("versions").GetProperty("v1");

        await Assert.That(channel.GetProperty("meta").GetProperty("scope").GetString()).IsEqualTo("urn:example:release");
        await Assert.That(channel.TryGetProperty("channelbase64", out _)).IsFalse();
        await Assert.That(channel.TryGetProperty("versions", out _)).IsFalse();
        await Assert.That(group.TryGetProperty("metadata", out _)).IsFalse();
        await Assert.That(version.GetProperty("artifactbase64").GetString())
            .IsEqualTo(Convert.ToBase64String(ExpectedVersionDocument));
        await Assert.That(artifact.GetProperty("meta").GetProperty("defaultversionurl").GetString())
            .IsEqualTo(version.GetProperty("self").GetString());
        await Assert.That(registry.GetProperty("modelsource").GetRawText()).IsEqualTo("{}");
        await Assert.That(registry.TryGetProperty("model", out _)).IsFalse();
        await Assert.That(result.Context.IsImmutable).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ModelSourceReplacementUsesNativeWriteWithoutChangingEffectiveModel(bool secured)
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            alternateModelLayout: true, includePublicationChannel: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, requireEncryption: secured,
            modelSourceProperty: "AuthoredModel");
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        var root = connection.RegistryRoot;
        using var effectiveBefore = await reader.ReadModelAsync(root, deadline.Token);
        var writer = new OpcUaRegistryWriter(reader);
        const string replacement = """{"description":"replacement source"}""";

        if (secured)
        {
            await writer.ReplaceModelSourceAsync(root, replacement, deadline.Token);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(
                async () => await writer.ReplaceModelSourceAsync(root, replacement, deadline.Token));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }

        var modelSource = await reader.ReadModelSourceAsync(root, deadline.Token);
        using var effectiveAfter = await reader.ReadModelAsync(root, deadline.Token);
        await Assert.That(modelSource.GetRawText()).IsEqualTo(secured ? replacement : "{}");
        await Assert.That(effectiveAfter.RootElement.GetRawText()).IsEqualTo(effectiveBefore.RootElement.GetRawText());
    }

    [Test]
    public async Task NamedGroupCollectionIsReadThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var groups = await connection.Reader.ReadGroupCollectionAsync(connection.RegistryRoot, "teams",
            server.GroupType, server.GroupCollectionType, deadline.Token);
        var groupNode = await connection.Reader.ResolveGroupNodeAsync(connection.RegistryRoot, "teams", "team-a",
            server.GroupType, server.GroupCollectionType, deadline.Token);
        var collection = await connection.Reader.ResolveResourceCollectionNodeAsync(groupNode, "/teams/team-a",
            "schemas", server.ResourceCollectionType, deadline.Token);
        await Assert.That(collection).IsEqualTo(server.SchemaCollection);
        var resource = await connection.Reader.ReadResourcePropertiesAsync(collection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);

        await Assert.That(groups.GetArrayLength()).IsEqualTo(1);
        await Assert.That(groups[0].GetProperty("teamid").GetString()).IsEqualTo("team-a");
        await Assert.That(groups[0].TryGetProperty("groupid", out _)).IsFalse();
        await Assert.That(groups[0].GetProperty("xid").GetString()).IsEqualTo("/teams/team-a");
        await Assert.That(groups[0].TryGetProperty("name", out _)).IsFalse();
        await Assert.That(groups[0].GetProperty("region").GetString()).IsEqualTo("west");
        await Assert.That(groupNode).IsEqualTo(server.GroupNode);
        await Assert.That(resource.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(resource.TryGetProperty("resourceid", out _)).IsFalse();
        await Assert.That(resource.GetProperty("xid").GetString()).IsEqualTo("/teams/team-a/schemas/schema-a");
    }

    private const string LayoutMetadata = """{ "xid":"/teams/A%3AB/metadata/same", "vendor": [null, false, 12345678901234567890.123456789] }""";

    [Test]
    public async Task EffectiveModelOnlyRefusesSourceReplacementAndRetainsExactBytes()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token, requireEncryption: true);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var root = new NodeId("EmptyLayout", server.GroupType.NamespaceIndex);
        var model = (await connection.Reader.BrowseAllAsync(root, token)).Single(node => node.BrowseName.Name == "Model");
        var before = await connection.Reader.ReadFileAsync(model.Target, token);
        var unmapped = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Reader.ReadModelSourceAsync(root, token));
        await Assert.That(unmapped!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        var writer = new OpcUaRegistryWriter(connection.Reader);
        var denied = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.ReplaceFileDocumentAsync(model.Target, "{}"u8.ToArray(), cancellationToken: token));
        await Assert.That(((ServiceResultException)denied!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadNotWritable);
        await Assert.That((await connection.Reader.ReadFileAsync(model.Target, token)).SequenceEqual(before)).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WriteDiscoveryUsesEnabledCapabilitiesAndCallerAccessWithoutMutation(bool secured)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token, requireEncryption: secured);
        await using var application = client.Application;
        await using var connection = client.Connection;
        if (!secured)
        {
            var rejected = await Assert.That(() => new OpcUaTrustedProviderLease(connection,
                new NativeRegistryContext("opcua", server.Endpoint), CreateMetadataTypeMap(server)))
                .Throws<FederationException>();
            await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        }
        foreach (var operation in new[] { OpcUaWriteOperation.CreateGroup, OpcUaWriteOperation.GetOrCreateGroup })
        {
            await Assert.That(await connection.CanWriteAsync(connection.RegistryRoot, operation, token)).IsEqualTo(secured);
        }
        foreach (var operation in new[] { OpcUaWriteOperation.CreateResource, OpcUaWriteOperation.GetOrCreateResource,
            OpcUaWriteOperation.AddLabel, OpcUaWriteOperation.RemoveLabel })
        {
            await Assert.That(await connection.CanWriteAsync(server.GroupNode, operation, token)).IsEqualTo(secured);
        }
        await Assert.That(await connection.CanWriteAsync(server.WriteProbe, OpcUaWriteOperation.Property, token)).IsEqualTo(secured);
        await Assert.That(await connection.CanWriteAsync(server.WriteProbe, OpcUaWriteOperation.ModelSourceProperty, token)).IsFalse();
        await Assert.That(await connection.CanWriteAsync(connection.RegistryRoot, OpcUaWriteOperation.AddLabel, token)).IsFalse();
        await Assert.That(await connection.CanWriteAsync(server.GroupNode, OpcUaWriteOperation.Delete, token)).IsFalse();
        await Assert.That((await connection.Adapter.ReadJsonValueAsync(server.WriteProbe, token)).Value.GetString()).IsEqualTo("before");
        await Assert.That(server.AttributeMethodInvocations).IsZero();
        await Assert.That(server.DeleteInvocations).IsZero();
    }

    [Test]
    [Arguments("SnapshotLayout", true)]
    [Arguments("OversizeLayout", false)]
    [Arguments("UnavailableLayout", false)]
    public async Task TypedCapabilitiesUseTheAuthorizedRevisionOrReadTheCompleteRawFile(string id, bool typed)
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        var root = new NodeId(id, server.GroupType.NamespaceIndex);
        var namespaces = await connection.Adapter.ReadNamespaceArrayAsync(token);
        var ns = (ushort)namespaces.GetIndex(CompanionNamespaceUri);
        var dataType = new NodeId("CapabilitiesSnapshotDataType", ns);
        var decoded = 0;
        RegistryJson Decode(ExtensionObject value)
        {
            decoded++;
            var context = ServiceMessageContext.CreateEmpty(DefaultTelemetry.Create(static _ => { }));
            if (!value.TryGetAsBinary(out var bytes, context)) { throw new InvalidOperationException(); }
            return RegistryJson.Parse(bytes.ToArray());
        }
        var flag = await reader.ReadCapabilityAsync(root, "pagination", dataType, Decode, token);
        await Assert.That(flag.FromSnapshot).IsEqualTo(typed);
        await Assert.That(flag.Value!.Value.GetBoolean()).IsFalse();
        var absent = await reader.ReadCapabilityAsync(root, "shortself", dataType, Decode, token);
        await Assert.That(absent.FromSnapshot).IsFalse();
        await Assert.That(absent.Value.HasValue).IsFalse();
        var extension = await reader.ReadCapabilityAsync(root, "federation", dataType, Decode, token);
        await Assert.That(extension.FromSnapshot).IsFalse();
        await Assert.That(extension.Value!.Value.GetProperty("resolution").GetString()).IsEqualTo("producer");
        await Assert.That(decoded).IsEqualTo(typed ? 2 : 0);
        if (typed)
        {
            var invalid = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadCapabilityAsync(root, "pagination", dataType,
                    _ => RegistryJson.Parse("""{"pagination":"false"}"""), token));
            await Assert.That(invalid!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
            var wrong = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadCapabilityAsync(root, "pagination", new NodeId("CapabilitiesDataType", ns), Decode, token));
            await Assert.That(wrong!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);
        }
        else
        {
            var error = await Assert.ThrowsAsync<FederationException>(async () =>
                await connection.Adapter.ReadJsonValueAsync(new NodeId(id + "#CapabilitiesSnapshot", root.NamespaceIndex), token));
            await Assert.That(error!.Code).IsEqualTo(id == "OversizeLayout"
                ? FederationErrorCode.LimitExceeded : FederationErrorCode.Unavailable);
        }
        var file = new NodeId(id + "#Capabilities", root.NamespaceIndex);
        var handle = await connection.Adapter.OpenAsync(file, 1, token);
        server.SetMetadataView("other");
        var changed = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Adapter.ReadAsync(file, handle, 1, token));
        await Assert.That(changed!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await connection.Adapter.CloseAsync(file, handle, token);
        server.SetMetadataView(null);
        var denied = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadCapabilityAsync(root, "pagination", dataType, Decode, token));
        await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(decoded).IsEqualTo(typed ? 2 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupCreationUsesTheAllocatedIdentityAndCountsEmptyCollections(bool multiple)
    {
        var model = RegistryModel.Compile(RegistryJson.Parse(multiple
            ? """{"groups":{"teams":{"singular":"team"},"other":{"singular":"item"}}}"""
            : """{"groups":{"teams":{"singular":"team"}}}"""));
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "catalog", PublicRoot = new Uri(EventSourceUrl), Model = model
        }, store, new PermitAllPolicy());
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
        var handler = new OpcUaEntityMethodHandler(engine, (user, _) =>
            ValueTask.FromResult(user.DisplayName == "deployer" ? caller : null));
        var allocations = 0;
        void Attach(ISystemContext context, BaseObjectState root, ushort companion)
        {
            var ns = root.NodeId.NamespaceIndex;
            var registry = new BaseObjectState(root)
            {
                NodeId = new NodeId("DomainRegistry", ns),
                BrowseName = new QualifiedName("DomainRegistry", ns),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = root.TypeDefinitionId
            };
            var team = new BaseObjectState(null)
            {
                NodeId = new NodeId("AllocatedTeam", ns), BrowseName = new QualifiedName("Team", companion)
            };
            team.AddChild(new BaseDataVariableState(team)
            {
                NodeId = new NodeId("AllocatedTeam.Xid", ns), BrowseName = new QualifiedName("Xid", companion),
                ReferenceTypeId = ReferenceTypeIds.HasProperty, DataType = DataTypeIds.String,
                Value = new Variant("/teams/Team")
            });
            static Argument ArgumentOf(string name, NodeId type) => new() { Name = name, DataType = type, ValueRank = ValueRanks.Scalar };
            foreach (var name in new[] { "CreateGroup", "GetOrCreateGroup", "GetOrCreateTeam" })
            {
                var get = name != "CreateGroup";
                var method = new MethodState(registry)
                {
                    NodeId = new NodeId("DomainRegistry." + name, ns),
                    BrowseName = new QualifiedName(name, name == "GetOrCreateTeam" ? ns : companion),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent, Executable = true, UserExecutable = true
                };
                method.CreateOrReplaceInputArguments(context, null).Value = [ArgumentOf("GroupId", DataTypeIds.String)];
                method.CreateOrReplaceOutputArguments(context, null).Value = get
                    ? [ArgumentOf("GroupNodeId", DataTypeIds.NodeId), ArgumentOf("Created", DataTypeIds.Boolean)]
                    : [ArgumentOf("GroupNodeId", DataTypeIds.NodeId)];
                handler.BindGroupCreation(registry.NodeId, RegistryPath.Parse("/teams"), method, get, path =>
                {
                    allocations++;
                    return path.GroupId!.Value == "unknown" ? null : RegistryId.Parse("Team");
                }, _ => team);
                registry.AddChild(method);
            }
            root.AddChild(registry);
        }
        var password = RandomNumberGenerator.GetBytes(24);
        await using var server = await InProcessRegistryServer.StartAsync(configureEvents: Attach,
            deployment: new(null, password, RandomNumberGenerator.GetBytes(24), new(false)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var registry = new NodeId("DomainRegistry", server.GroupType.NamespaceIndex);
        var writer = new OpcUaRegistryWriter(connection.Reader);
        using var initial = await store.ReadSnapshotAsync(token);
        var strict = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.CreateGroupAsync(registry, multiple ? "Team" : "team", token));
        await Assert.That(((ServiceResultException)strict!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadInvalidArgument);
        var missing = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.GetOrCreateGroupAsync(registry, multiple ? "Team" : "unknown", token));
        await Assert.That(((ServiceResultException)missing!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadInvalidArgument);
        await Assert.That(allocations).IsEqualTo(multiple ? 0 : 2);
        using var rejected = await store.ReadSnapshotAsync(token);
        await Assert.That(rejected.Generation).IsEqualTo(initial.Generation);
        foreach (var created in new[] { true, false })
        {
            var values = await connection.Adapter.CallMethodAsync(registry,
                multiple ? "GetOrCreateTeam" : "GetOrCreateGroup", [new Variant("Team")], token);
            await Assert.That(values[0].AsBoxedObject()).IsEqualTo(new NodeId("AllocatedTeam", registry.NamespaceIndex));
            await Assert.That(values[1].AsBoxedObject()).IsEqualTo(created);
        }
        using var after = await store.ReadSnapshotAsync(token);
        await Assert.That(after.Generation).IsEqualTo(initial.Generation + 1);
        await Assert.That(after.Find("/teams/Team")).IsNotNull();
        await Assert.That(after.Find("/other/Team")).IsNull();
    }

    [Test]
    [Arguments("strict")]
    [Arguments("lookup")]
    [Arguments("ambiguous")]
    [Arguments("unusable")]
    [Arguments("invalid-initial")]
    [Arguments("default-close")]
    [Arguments("receipt-loss")]
    public async Task StructuralResourceCallsReserveTheExactFileBeforePublishing(string scenario)
    {
        const string owner = "/teams/g/docs/a";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var store = new OpcUaDeploymentMethodHandlerTests.ReceiptLossPersistence();
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
        var context = new RegistryOperationContext(caller);
        var resources = scenario switch
        {
            "ambiguous" => """{"docs":{"singular":"doc"},"others":{"singular":"other"}}""",
            "invalid-initial" => """{"docs":{"singular":"doc","attributes":{"title":{"type":"string","required":true}}}}""",
            _ => """{"docs":{"singular":"doc"}}"""
        };
        var engine = new RegistryEngine(new()
        {
            RegistryId = "catalog",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{"teams":{"singular":"team","resources":""" + resources + "}}}"))
        }, store, new PermitAllPolicy());
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
            { Metadata = RegistryJson.Parse("{}") }, context, token);
        var files = new OpcUaDocumentFiles(engine, (user, _, _) => user.DisplayName == "deployer" ? new(caller, "full") : null,
            isUsableDefault: _ => scenario != "unusable");
        var password = RandomNumberGenerator.GetBytes(24);
        await using var server = await InProcessRegistryServer.StartAsync(deployment:
            new(null, password, RandomNumberGenerator.GetBytes(24), new(false), Documents: files));
        var client = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var group = new NodeId("/teams/g", server.GroupType.NamespaceIndex);
        var writer = new OpcUaRegistryWriter(connection.Reader);
        var adapter = connection.Adapter;
        async Task Expect(Func<Task> invoke, StatusCode code)
        {
            using var before = await store.ReadSnapshotAsync(token);
            var error = await Assert.ThrowsAsync<FederationException>(invoke);
            await Assert.That(((ServiceResultException)error!.InnerException!).StatusCode).IsEqualTo(code);
            using var after = await store.ReadSnapshotAsync(token);
            await Assert.That(after.Generation).IsEqualTo(before.Generation);
        }
        if (scenario == "ambiguous")
        {
            await Expect(async () => await writer.CreateResourceAsync(group, "a", "v1", false, token), StatusCodes.BadInvalidArgument);
            var outputs = await adapter.CallMethodAsync(group, "CreateDocument",
                [new Variant("a"), new Variant("v1"), new Variant(false)], token);
            await Assert.That(outputs[0].AsBoxedObject()).IsEqualTo(new NodeId(owner + "/versions/v1", group.NamespaceIndex));
            return;
        }
        if (scenario == "invalid-initial")
        {
            await Expect(async () => await writer.GetOrCreateResourceAsync(group, "a", "v1", true, token), StatusCodes.BadInvalidArgument);
            using var rejected = await store.ReadSnapshotAsync(token);
            await Assert.That(rejected.Find(owner)).IsNull();
            return;
        }
        await Expect(async () => await writer.CreateResourceAsync(group, "wrong", "v1", false, token), StatusCodes.BadInvalidArgument);
        await Expect(async () => await writer.GetOrCreateResourceAsync(group, "unallocated", "v1", false, token), StatusCodes.BadInvalidArgument);
        await Expect(async () => await writer.GetOrCreateResourceAsync(group, "a", "v3", true, token), StatusCodes.BadNotWritable);
        await Expect(async () => await writer.CreateResourceAsync(group, "a", "mismatch", false, token), StatusCodes.BadInvalidArgument);
        if (scenario == "receipt-loss")
        {
            store.LoseNextReceipt = true;
            await Assert.ThrowsAsync<FederationException>(async () =>
                await writer.CreateResourceAsync(group, "a", "v1", true, token));
            var recovered = await writer.GetOrCreateResourceAsync(group, "a", "v1", true, token);
            await Assert.That(recovered.Created).IsFalse();
            await Assert.That(recovered.ResourceNode).IsEqualTo(new NodeId(owner + "/versions/v1", group.NamespaceIndex));
            await adapter.CloseAsync(recovered.ResourceNode, recovered.FileHandle, token);
            var count = (await engine.ReadEventBatchesAsync(context, cancellationToken: token))
                .SelectMany(batch => batch.Events.RootElement.EnumerateArray())
                .Count(item => item.GetProperty("type").ValueEquals("io.xregistry.version.created"));
            await Assert.That(count).IsEqualTo(1);
            return;
        }
        var strict = scenario == "strict";
        var first = strict ? await writer.CreateResourceAsync(group, "a", "v1", true, token) : null;
        var lookup = strict ? null : await writer.GetOrCreateResourceAsync(group, "a", null, true, token);
        if (lookup is not null) { await Assert.That(lookup.Created).IsTrue(); }
        var exact = first?.ResourceNode ?? lookup!.ResourceNode;
        var assigned = first?.VersionId ?? lookup!.VersionId;
        var handle = first?.FileHandle ?? lookup!.FileHandle;
        await Assert.That(assigned).IsEqualTo(strict ? "v1" : "1");
        await Assert.That(exact).IsEqualTo(new NodeId(owner + "/versions/" + assigned, group.NamespaceIndex));
        await Assert.That(handle).IsGreaterThan(0u);
        using var created = await store.ReadSnapshotAsync(token);
        await Assert.That(created.Find(owner)).IsNotNull();
        await Assert.That(created.Find(owner + "/versions/" + assigned)!.HasDocument).IsTrue();
        var initialEvents = await engine.ReadEventBatchesAsync(context, cancellationToken: token);
        var structural = initialEvents.Single(batch => batch.Events.RootElement.EnumerateArray().Any(item =>
            item.GetProperty("type").ValueEquals("io.xregistry.resource.created")));
        var sources = await server.CaptureEventsAsync(structural, new TestEventRouteResolver(server.RegistryRootState),
            cancellationToken: token);
        var resourceSource = sources.Single(item => item.SourceName!.Value == owner);
        var versionSource = sources.Single(item => item.SourceName!.Value == exact.IdentifierAsString);
        await Assert.That(versionSource.Time!.Value).IsEqualTo(resourceSource.Time!.Value);
        await Assert.That(versionSource.SourceNode!.Value == resourceSource.SourceNode!.Value).IsFalse();
        await Assert.That(server.ReadEventField(versionSource, "Epoch")).IsEqualTo(0u);
        await Assert.That(server.ReadEventField(resourceSource, "MetaEpoch")).IsEqualTo(0u);
        var inventory = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(owner + "/versions")), context, token);
        var versionMetadata = inventory.Metadata!.RootElement.EnumerateObject().Single().Value;
        await Assert.That(versionMetadata.GetProperty("xid").GetString()).IsEqualTo(exact.IdentifierAsString);
        await Assert.That(versionMetadata.GetProperty("createdat").GetString())
            .IsEqualTo(versionMetadata.GetProperty("modifiedat").GetString());
        await Expect(async () => await writer.CreateResourceAsync(group, "a", assigned, false, token), StatusCodes.BadNodeIdExists);
        await Expect(async () => await writer.GetOrCreateResourceAsync(group, "a", assigned, true, token), StatusCodes.BadNotWritable);
        var existing = await writer.GetOrCreateResourceAsync(group, "a", assigned, false, token);
        await Assert.That(existing.Created).IsFalse();
        await Assert.That(existing.ResourceNode).IsEqualTo(exact);
        await Assert.That(existing.FileHandle).IsZero();
        using var unchanged = await store.ReadSnapshotAsync(token);
        await Assert.That(unchanged.Generation).IsEqualTo(created.Generation);
        await Assert.That((await engine.ReadEventBatchesAsync(context, cancellationToken: token)).Count).IsEqualTo(initialEvents.Count);
        if (scenario == "unusable")
        {
            await Expect(async () => await writer.GetOrCreateResourceAsync(group, "a", null, false, token), StatusCodes.BadNotFound);
            await adapter.CloseAsync(exact, handle, token);
            return;
        }
        if (scenario != "default-close")
        {
            var next = await writer.CreateResourceAsync(group, "a", "v2", false, token);
            var selected = await writer.GetOrCreateResourceAsync(group, "a", null, false, token);
            await Assert.That(selected.ResourceNode).IsEqualTo(next.ResourceNode);
            await Assert.That(selected.Created).IsFalse();
        }
        await adapter.WriteAsync(exact, handle, "first"u8.ToArray(), token);
        await adapter.CloseAsync(exact, handle, token);
        await Assert.That(Encoding.UTF8.GetString(await connection.Reader.ReadFileAsync(exact, token))).IsEqualTo("first");
        if (scenario != "default-close")
        {
            await Assert.That((await connection.Reader.ReadFileAsync(new NodeId(owner + "/versions/v2", group.NamespaceIndex), token)).Length).IsZero();
        }
        var batches = await engine.ReadEventBatchesAsync(context, cancellationToken: token);
        var closing = batches.Single(batch => batch.Events.RootElement.EnumerateArray().Any(item =>
            item.GetProperty("type").ValueEquals("io.xregistry.version.updated")));
        var updated = await server.CaptureEventsAsync(closing, new TestEventRouteResolver(server.RegistryRootState),
            cancellationToken: token);
        await Assert.That(updated.Any(item => item.SourceName!.Value == owner)).IsEqualTo(scenario == "default-close");
        await Assert.That(updated.All(item => item.EventType!.Value.IdentifierAsString.EndsWith(".updated", StringComparison.Ordinal))).IsTrue();
        var changes = batches.SelectMany(batch => batch.Events.RootElement.EnumerateArray())
            .Where(item => item.GetProperty("subject").GetString() == exact.IdentifierAsString).ToArray();
        await Assert.That(changes.Select(item => item.GetProperty("type").GetString()!).ToArray())
            .IsEquivalentTo(["io.xregistry.version.created", "io.xregistry.version.updated"], StringComparer.Ordinal);
        await Assert.That(changes.Select(item => item.GetProperty("xregtxid").GetString()).Distinct().Count()).IsEqualTo(2);
    }

    [Test]
    public async Task StartupProjectionEmitsNothingAndReconciliationReportsOnlyTheCommittedChange()
    {
        var store = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "registry-a",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"versioned":{"singular":"artifact","maxversions":2}}}}}
                """))
        };
        var context = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("operator")));
        var original = new RegistryEngine(options, store, new PermitAllPolicy());
        foreach (var id in new[] { "a", "b" })
        {
            var result = await original.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/" + id))
            {
                Metadata = RegistryJson.Parse("""{"name":"unchanged"}""")
            }, context);
            await original.AcknowledgeEventBatchAsync(result.CorrelationId!, context);
        }
        var engine = new RegistryEngine(options, store, new PermitAllPolicy());
        var layout = LifecycleLayout();
        var groups = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse("/teams")), context);
        foreach (var entry in groups.Metadata!.RootElement.EnumerateObject())
        {
            var group = entry.Value;
            layout.AddGroup("teams", RegistryId.Parse(entry.Name), LifecycleType("Team"),
                new(group.GetProperty("epoch").GetUInt32(), group.GetProperty("createdat").GetDateTime(),
                    group.GetProperty("modifiedat").GetDateTime(), group.GetProperty("name").GetString()));
        }
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        await Assert.That(await server.DeliverEventBatchesAsync(engine, context, resolver)).IsZero();
        var writer = new OpcUaMetadataWriter(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(context.Caller));
        var request = new OpcUaMetadataWrite(RegistryPath.Parse("/teams/a"), RegistryJson.Parse("""{"name":"unchanged"}"""), 0);
        await writer.ExecuteAsync(request, context.Caller, result => new Variant(result.StatusCode), default);
        await Assert.That(await server.DeliverEventBatchesAsync(engine, context, resolver)).IsEqualTo(1);
        await Assert.That(resolver.Requests.Single().Subject).IsEqualTo("/teams/a");
        await Assert.That(resolver.Requests.Single().Type).IsEqualTo("io.xregistry.group.updated");
        await Assert.That(resolver.Requests.Single().Epoch).IsEqualTo(1u);
    }

    [Test]
    [Arguments("replace")]
    [Arguments("switch")]
    [Arguments("recreate")]
    [Arguments("abandon")]
    [Arguments("receipt")]
    [Arguments("derived")]
    [Arguments("stale")]
    [Arguments("unusable")]
    [Arguments("truncate")]
    [Arguments("read-switch")]
    public async Task LocalDocumentHandlesStayBoundToTheOpenedVersionUntilCommit(string scenario)
    {
        const string owner = "/teams/g/docs/a";
        const string first = owner + "/versions/v1";
        const string second = owner + "/versions/v2";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var store = new OpcUaDeploymentMethodHandlerTests.ReceiptLossPersistence();
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
        var context = new RegistryOperationContext(caller);
        var engine = new RegistryEngine(new()
        {
            RegistryId = "catalog",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"docs":{"singular":"doc"}}}}}
                """))
        }, store, new PermitAllPolicy());
        async Task Put(string path, string content)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
            await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(path))
            {
                Document = stream, ContentType = "text/plain", Metadata = RegistryJson.Parse("""{"name":"keep"}""")
            }, context, token);
        }
        async Task<JsonElement> Read(string path) =>
            (await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(path)), context, token)).Metadata!.RootElement;
        async Task<long> Generation()
        {
            using var snapshot = await store.ReadSnapshotAsync(token);
            return snapshot.Generation;
        }
        await Put(first, "original");
        var files = new OpcUaDocumentFiles(engine, (user, _, _) => user.DisplayName == "deployer" ? new(caller, "full") : null,
            (_, document) => scenario == "derived" ? RegistryJson.Parse("""{"name":false}""") :
                RegistryJson.Parse($$"""{"description":"{{document.Length}} bytes"}"""),
            selected => scenario != "unusable" || selected.ToXid() != first);
        var password = RandomNumberGenerator.GetBytes(24);
        await using var server = await InProcessRegistryServer.StartAsync(deployment:
            new(null, password, RandomNumberGenerator.GetBytes(24), new(false), Documents: files));
        var client = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var adapter = connection.Adapter;
        var ns = server.GroupType.NamespaceIndex;
        var logical = new NodeId(owner, ns);
        var exact = new NodeId(first, ns);
        async Task<string> Bytes(NodeId node) => Encoding.UTF8.GetString(await connection.Reader.ReadFileAsync(node, token));
        async Task Expect(Func<Task> invoke, StatusCode code)
        {
            var error = await Assert.ThrowsAsync<FederationException>(invoke);
            await Assert.That(((ServiceResultException)error!.InnerException!).StatusCode).IsEqualTo(code);
        }
        var before = await Generation();
        var idle = await adapter.OpenAsync(exact, 2, token);
        await adapter.CloseAsync(exact, idle, token);
        await Assert.That(await Generation()).IsEqualTo(before);
        if (scenario == "unusable")
        {
            await Expect(async () => { await adapter.OpenAsync(logical, 1, token); }, StatusCodes.BadNotFound);
            await Expect(async () => { await adapter.OpenAsync(logical, 6, token); }, StatusCodes.BadNotFound);
            await Assert.That(await Bytes(exact)).IsEqualTo("original");
            await Assert.That(await Generation()).IsEqualTo(before);
            return;
        }
        if (scenario == "truncate")
        {
            var edit = await adapter.OpenAsync(exact, 2, token);
            await adapter.WriteAsync(exact, edit, "new"u8.ToArray(), token);
            await adapter.CloseAsync(exact, edit, token);
            await Assert.That(await Bytes(logical)).IsEqualTo("newginal");
            var erase = await adapter.OpenAsync(logical, 6, token);
            await adapter.CloseAsync(logical, erase, token);
            await Assert.That(await Bytes(exact)).IsEqualTo("");
            await Assert.That(await Generation()).IsEqualTo(before + 2);
            return;
        }
        if (scenario == "read-switch")
        {
            var pinned = await adapter.OpenAsync(logical, 1, token);
            await Expect(async () => { await adapter.OpenAsync(exact, 6, token); }, StatusCodes.BadNotWritable);
            await Put(second, "different");
            await Assert.That(await Bytes(logical)).IsEqualTo("different");
            await Assert.That(Encoding.UTF8.GetString(await adapter.ReadAsync(logical, pinned, 32, token))).IsEqualTo("original");
            await adapter.CloseAsync(logical, pinned, token);
            var writer = new OpcUaMetadataWriter(engine, (_, _) => ValueTask.FromResult<ClaimsPrincipal?>(caller));
            var result = await writer.ExecuteAsync(new(RegistryPath.Parse(owner + "/meta"), null, 0,
                Changes: [new([new("defaultversionid")], false, RegistryJson.Parse("\"v1\""))]), caller,
                response => new Variant(response.StatusCode), token);
            await Assert.That(result).IsEqualTo(new Variant(StatusCodes.Good));
            await Assert.That(await Bytes(logical)).IsEqualTo("original");
            await Assert.That(await Bytes(exact)).IsEqualTo("original");
            await Assert.That(await Bytes(new NodeId(second, ns))).IsEqualTo("different");
            return;
        }
        if (scenario == "abandon")
        {
            var other = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
            await using (other.Application)
            await using (other.Connection)
            {
                var abandoned = await other.Connection.Adapter.OpenAsync(logical, 6, token);
                await other.Connection.Adapter.WriteAsync(logical, abandoned, "partial"u8.ToArray(), token);
            }
            await Assert.That(await Bytes(exact)).IsEqualTo("original");
            await Assert.That(await Generation()).IsEqualTo(before);
            return;
        }
        var handle = await adapter.OpenAsync(logical, 6, token);
        await Expect(async () => { await adapter.OpenAsync(exact, 1, token); }, StatusCodes.BadNotReadable);
        await Expect(async () => { await adapter.OpenAsync(exact, 2, token); }, StatusCodes.BadNotWritable);
        await adapter.WriteAsync(logical, handle, "new"u8.ToArray(), token);
        await Assert.That(await Generation()).IsEqualTo(before);
        if (scenario == "derived")
        {
            await Expect(async () => await adapter.CloseAsync(logical, handle, token), StatusCodes.BadInvalidArgument);
            await Assert.That(await Bytes(exact)).IsEqualTo("original");
            await Assert.That(await Generation()).IsEqualTo(before);
            return;
        }
        if (scenario == "stale")
        {
            await Put(first, "concurrent");
            await Expect(async () => await adapter.CloseAsync(logical, handle, token), StatusCodes.BadInvalidState);
            await Assert.That(await Bytes(exact)).IsEqualTo("concurrent");
            await Assert.That(await Generation()).IsEqualTo(before + 1);
            return;
        }
        if (scenario == "recreate")
        {
            await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse(owner)), context, token);
            await Put(first, "reborn");
            var recreated = await Generation();
            await Expect(async () => await adapter.CloseAsync(logical, handle, token), StatusCodes.BadInvalidState);
            await Assert.That(await Bytes(exact)).IsEqualTo("reborn");
            await Assert.That(await Generation()).IsEqualTo(recreated);
            return;
        }
        if (scenario == "switch")
        {
            await Put(second, "different");
            await Assert.That(await Bytes(logical)).IsEqualTo("different");
        }
        var meta = await Read(owner + "/meta");
        var atClose = await Generation();
        if (scenario == "receipt")
        {
            store.LoseNextReceipt = true;
            await Assert.ThrowsAsync<FederationException>(async () => await adapter.CloseAsync(logical, handle, token));
        }
        else { await adapter.CloseAsync(logical, handle, token); }
        await Assert.That(await Generation()).IsEqualTo(atClose + 1);
        await Assert.That(await Bytes(exact)).IsEqualTo("new");
        await Assert.That(await Bytes(logical)).IsEqualTo(scenario == "switch" ? "different" : "new");
        var updated = await Read(first + "$details");
        await Assert.That(updated.GetProperty("epoch").GetUInt32()).IsEqualTo(1u);
        await Assert.That(updated.GetProperty("name").GetString()).IsEqualTo("keep");
        await Assert.That(updated.GetProperty("description").GetString()).IsEqualTo("3 bytes");
        await Assert.That(updated.GetProperty("contenttype").GetString()).IsEqualTo("text/plain");
        await Assert.That((await Read(owner + "/meta")).GetProperty("epoch").GetUInt32())
            .IsEqualTo(meta.GetProperty("epoch").GetUInt32());
        var same = await adapter.OpenAsync(exact, 2, token);
        await adapter.WriteAsync(exact, same, "old"u8.ToArray(), token);
        await adapter.SetPositionAsync(exact, same, 0, token);
        await adapter.WriteAsync(exact, same, "new"u8.ToArray(), token);
        await adapter.CloseAsync(exact, same, token);
        await Assert.That(await Bytes(exact)).IsEqualTo("new");
        var repeated = await Read(first + "$details");
        await Assert.That(repeated.GetProperty("epoch").GetUInt32()).IsEqualTo(2u);
        await Assert.That(repeated.GetProperty("modifiedat").GetDateTimeOffset())
            .IsGreaterThan(updated.GetProperty("modifiedat").GetDateTimeOffset());
        var batches = await engine.ReadEventBatchesAsync(context, cancellationToken: token);
        var events = batches.Single(batch => batch.Events.RootElement.EnumerateArray().Any(item =>
            item.GetProperty("subject").ValueEquals(first) && item.GetProperty("data").GetProperty("epoch").GetUInt32() == 2));
        var subjects = events.Events.RootElement.EnumerateArray().Select(item => item.GetProperty("subject").GetString()!).ToArray();
        await Assert.That(subjects).IsEquivalentTo(scenario == "switch" ? new[] { first } : new[] { owner, first }, StringComparer.Ordinal);
        await Assert.That(events.Events.RootElement.EnumerateArray().All(item =>
            item.GetProperty("type").GetString()!.EndsWith(".updated", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CapabilityCloseCommitsOnlyCompleteAuthorizedReplacementsAndRefreshesBothViews(bool loseReceipt)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
        var context = new RegistryOperationContext(caller);
        var store = new OpcUaDeploymentMethodHandlerTests.ReceiptLossPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "catalog",
            PublicRoot = new("https://registry.example.test"),
            Model = RegistryModel.Compile(RegistryJson.Parse("{}")),
            AllowCapabilityUpdates = true
        }, store, new PermitAllPolicy());
        var path = RegistryPath.Parse("/capabilities");
        async Task<RegistryJson> Current() => (await engine.ExecuteAsync(new(RegistryAction.Read, path), context, token)).Metadata!;
        var initial = await Current();
        var password = RandomNumberGenerator.GetBytes(24);
        var writer = new OpcUaCapabilitiesWriter(engine, identity => identity.DisplayName == "deployer" ? caller : null);
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true,
            deployment: new(null, password, RandomNumberGenerator.GetBytes(24), new(false),
                Capabilities: (initial, writer)));
        var client = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var adapter = connection.Adapter;
        var root = new NodeId("WritableLayout", server.GroupType.NamespaceIndex);
        var file = new NodeId("WritableLayout#Capabilities", root.NamespaceIndex);
        var ns = (ushort)(await adapter.ReadNamespaceArrayAsync(token)).GetIndex(CompanionNamespaceUri);
        var type = new NodeId("CapabilitiesSnapshotDataType", ns);
        async Task<bool> Pagination()
        {
            var observation = await connection.Reader.ReadCapabilityAsync(root, "pagination", type, value =>
            {
                var messages = ServiceMessageContext.CreateEmpty(DefaultTelemetry.Create(static _ => { }));
                if (!value.TryGetAsBinary(out var bytes, messages)) { throw new InvalidOperationException(); }
                return RegistryJson.Parse(bytes.ToArray());
            }, token);
            await Assert.That(observation.FromSnapshot).IsTrue();
            return observation.Value!.Value.GetBoolean();
        }
        async Task ExpectStatus(Func<Task> call, StatusCode expected)
        {
            var failure = await Assert.ThrowsAsync<FederationException>(call);
            await Assert.That(((ServiceResultException)failure!.InnerException!).StatusCode).IsEqualTo(expected);
        }
        using var before = await store.ReadSnapshotAsync(token);
        await Assert.That(await adapter.CanWriteAsync(file, OpcUaWriteOperation.Capabilities,
            initial.RootElement, connection.VerifiedSessionId, token)).IsTrue();
        var abandoned = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using (abandoned.Application)
        await using (abandoned.Connection)
        {
            var other = abandoned.Connection.Adapter;
            var incomplete = await other.OpenAsync(file, 6, token);
            await other.WriteAsync(file, incomplete, """{"pagination":true}"""u8.ToArray(), token);
        }
        var read = await adapter.OpenAsync(file, 1, token);
        await ExpectStatus(async () => { await adapter.OpenAsync(file, 6, token); }, StatusCodes.BadNotWritable);
        await adapter.CloseAsync(file, read, token);
        var interrupted = await adapter.OpenAsync(file, 6, token);
        await adapter.WriteAsync(file, interrupted, """{"pagination":true}"""u8.ToArray(), token);
        server.SetMetadataView(null);
        await ExpectStatus(async () => await adapter.WriteAsync(file, interrupted, [32], token), StatusCodes.BadUserAccessDenied);
        server.SetMetadataView("full");
        await ExpectStatus(async () => await adapter.CloseAsync(file, interrupted, token), StatusCodes.BadInvalidState);
        var handle = await adapter.OpenAsync(file, 6, token);
        await adapter.WriteAsync(file, handle, """{"pagination":"""u8.ToArray(), token);
        await ExpectStatus(async () => { await adapter.OpenAsync(file, 1, token); }, StatusCodes.BadNotReadable);
        await ExpectStatus(async () => { await adapter.OpenAsync(file, 6, token); }, StatusCodes.BadNotWritable);
        await adapter.WriteAsync(file, handle, "true}"u8.ToArray(), token);
        await Assert.That(await Pagination()).IsFalse();
        await Assert.That((await Current()).RootElement.GetProperty("pagination").GetBoolean()).IsFalse();
        server.SetMetadataView("changed");
        await ExpectStatus(async () => await adapter.CloseAsync(file, handle, token), StatusCodes.BadUserAccessDenied);
        server.SetMetadataView("full");
        var transfer = new OpcUaRegistryWriter(connection.Reader);
        foreach (var json in new[] { "{", """{"unknown":true}""", """{"pagination":"true"}""" })
        {
            await ExpectStatus(async () => await transfer.ReplaceFileDocumentAsync(file, Encoding.UTF8.GetBytes(json),
                cancellationToken: token), StatusCodes.BadInvalidArgument);
        }
        using var rejected = await store.ReadSnapshotAsync(token);
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        await Assert.That(await Pagination()).IsFalse();
        if (loseReceipt)
        {
            store.LoseNextReceipt = true;
            await Assert.ThrowsAsync<FederationException>(async () => await transfer.ReplaceFileDocumentAsync(
                file, """{"pagination":true}"""u8.ToArray(), cancellationToken: token));
            await Assert.That((await Current()).RootElement.GetProperty("pagination").GetBoolean()).IsTrue();
            await ExpectStatus(async () => { await adapter.OpenAsync(file, 1, token); }, StatusCodes.BadNoData);
            await ExpectStatus(async () => { await adapter.OpenAsync(file, 6, token); }, StatusCodes.BadNoData);
            var unavailable = await adapter.ReadCapabilitiesSnapshotAsync(
                new NodeId("WritableLayout#CapabilitiesSnapshot", root.NamespaceIndex), type, token);
            await Assert.That(unavailable.HasValue).IsFalse();
            return;
        }
        await transfer.ReplaceFileDocumentAsync(file, """{"pagination":true}"""u8.ToArray(), cancellationToken: token);
        using var after = await store.ReadSnapshotAsync(token);
        await Assert.That(after.Generation).IsEqualTo(before.Generation + 1);
        await Assert.That(await Pagination()).IsTrue();
        using var raw = await connection.Reader.ReadCapabilitiesAsync(root, token);
        await Assert.That(raw.RootElement.GetRawText()).IsEqualTo((await Current()).RootElement.GetRawText());
        await Assert.That(raw.RootElement.GetProperty("flags").EnumerateArray().Single().GetString()).IsEqualTo("limit");
        await ExpectStatus(async () => { await adapter.OpenAsync(file, 6, token); }, StatusCodes.BadNotWritable);
    }

    [Test]
    public async Task EmptySnapshotExposesEffectiveModelAndEnabledCapabilitiesWithCompleteFileServices()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        var root = new NodeId("EmptyLayout", server.GroupType.NamespaceIndex);
        using var model = await reader.ReadModelAsync(root, token);
        using var capabilities = await reader.ReadCapabilitiesAsync(root, token);
        await Assert.That(model.RootElement.GetRawText()).IsEqualTo(
            RegistryModel.Compile(RegistryJson.Parse("{}")).EffectiveModel.RootElement.GetRawText());
        await Assert.That(capabilities.RootElement.GetProperty("flags")[0].GetString()).IsEqualTo("inline");
        var children = await reader.BrowseAllAsync(root, token);
        foreach (var name in new[] { "Model", "Capabilities" })
        {
            var file = children.Single(child => child.BrowseName.Name == name);
            await Assert.That(file.TypeDefinition).IsEqualTo(ObjectTypeIds.FileType);
            await Assert.That(file.ReferenceType).IsEqualTo(ReferenceTypeIds.HasComponent);
            var members = await reader.BrowseAllAsync(file.Target, token);
            foreach (var method in new[] { "Open", "Close", "Read", "Write", "GetPosition", "SetPosition" })
            {
                var member = members.Single(child => child.BrowseName == new QualifiedName(method));
                await Assert.That(member.NodeClass).IsEqualTo(NodeClass.Method);
                await Assert.That(member.ReferenceType).IsEqualTo(ReferenceTypeIds.HasComponent);
            }
            foreach (var property in new[] { "Size", "OpenCount", "UserWritable", "Writable" })
            {
                var member = members.Single(child => child.BrowseName == new QualifiedName(property));
                await Assert.That(member.ReferenceType).IsEqualTo(ReferenceTypeIds.HasProperty);
                var value = await connection.Adapter.ReadJsonValueAsync(member.Target, token);
                if (property == "Size") { await Assert.That(value.Value.GetUInt64()).IsGreaterThan(0UL); }
                else if (property == "OpenCount") { await Assert.That(value.Value.GetInt32()).IsZero(); }
                else { await Assert.That(value.Value.GetBoolean()).IsFalse(); }
            }
        }
    }

    [Test]
    public async Task SnapshotMetadataPinsRawBytesSessionAndWholeDocumentAccess()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var owner = await OpenEventClientAsync(server, token);
        await using var application = owner.Application;
        await using var connection = owner.Connection;
        var other = await OpenEventClientAsync(server, token);
        await using var otherApplication = other.Application;
        await using var otherConnection = other.Connection;
        var ns = server.GroupType.NamespaceIndex;
        var file = new NodeId("Layout/teams/A%3AB/metadata/same#Metadata", ns);
        var reader = connection.Reader;
        async Task<CallMethodResult> Call(string method, params Variant[] inputs)
        {
            var response = await connection.Session.CallAsync(new RequestHeader(),
                [new CallMethodRequest
                {
                    ObjectId = file, MethodId = new NodeId(file.IdentifierAsString + "#" + method, ns),
                    InputArguments = [.. inputs]
                }], token);
            await Assert.That(response.Results.Count).IsEqualTo(1);
            return response.Results[0];
        }
        async Task<int> Count() => (await connection.Adapter.ReadJsonValueAsync(
            new NodeId(file.IdentifierAsString + "#OpenCount", ns), token)).Value.GetInt32();
        var references = await reader.BrowseAllAsync(file, token);
        foreach (var name in new[] { "Size", "Writable", "UserWritable", "OpenCount", "Open", "Close", "Read",
            "Write", "GetPosition", "SetPosition" })
        {
            await Assert.That(references.Count(r => r.BrowseName == new QualifiedName(name))).IsEqualTo(1);
        }
        await Assert.That(Encoding.UTF8.GetString(await reader.ReadFileAsync(file, token))).IsEqualTo(LayoutMetadata);
        await Assert.That(await Count()).IsZero();
        server.SetMetadataView(null);
        var denied = await Call("Open", new Variant((byte)1));
        await Assert.That(denied.StatusCode).IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(denied.OutputArguments.Count).IsZero();
        await Assert.That(await Count()).IsZero();
        _ = await reader.ReadModelDefinitionAsync(new NodeId("Layout", ns), cancellationToken: token);
        var folder = new NodeId("Layout/teams/A%3AB/metadata", ns);
        var typed = await reader.ReadMetadataResourceCollectionAsync(folder, "/teams/A%3AB", "metadata",
            server.MetadataResourceType, token);
        await Assert.That(typed[0].GetProperty("metadataid").GetString()).IsEqualTo("same");
        var resource = (await reader.BrowseAllAsync(folder, token)).Single(child => child.BrowseName.Name == "same");
        await Assert.That(resource.TypeDefinition).IsEqualTo(server.MetadataResourceType);
        var fields = await reader.BrowseAllAsync(resource.Target, token);
        await Assert.That(fields.Any(child => child.BrowseName.Name is "HasDocument" or "MaxVersions" or
            "Versions" or "Open" or "Read" or "Write")).IsFalse();
        await Assert.That(fields.Single(child => child.BrowseName.Name == "Metadata").Target).IsEqualTo(file);
        server.SetMetadataView("full");
        var projected = await reader.ReadMetadataResourceAsync(folder, "/teams/A%3AB", "metadata", "same",
            server.MetadataResourceType, "only", token);
        await Assert.That(projected.GetProperty("xid").GetString()).IsEqualTo("/teams/A%3AB/metadata/same/versions/only");
        await Assert.That(projected.GetProperty("vendor")[2].GetRawText()).IsEqualTo("12345678901234567890.123456789");
        await Assert.That(projected.TryGetProperty("hasdocument", out _)).IsFalse();
        await Assert.That(projected.TryGetProperty("maxversions", out _)).IsFalse();
        await Assert.That((await Call("Open", new Variant((byte)2))).StatusCode).IsEqualTo(StatusCodes.BadNotWritable);
        var handle = await connection.Adapter.OpenAsync(file, 1, token);
        await Assert.That(await Count()).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(await connection.Adapter.ReadAsync(file, handle, 3, token)))
            .IsEqualTo(LayoutMetadata[..3]);
        var position = await Call("GetPosition", new Variant(handle));
        await Assert.That(position.OutputArguments.Count).IsEqualTo(1);
        await Assert.That(position.OutputArguments[0]).IsEqualTo(new Variant(3UL));
        await Assert.That(async () => await otherConnection.Adapter.ReadAsync(file, handle, 1, token))
            .Throws<FederationException>();
        foreach (var view in new[] { "different", null })
        {
            server.SetMetadataView(view);
            var read = await Call("Read", new Variant(handle), new Variant(4));
            await Assert.That(read.StatusCode).IsEqualTo(StatusCodes.BadUserAccessDenied);
            await Assert.That(read.OutputArguments.Count).IsZero();
        }
        await connection.Adapter.CloseAsync(file, handle, token);
        await Assert.That(await Count()).IsZero();
        server.SetMetadataView("full");
        var next = await connection.Adapter.OpenAsync(file, 1, token);
        await connection.Adapter.SetPositionAsync(file, next, ulong.MaxValue, token);
        await Assert.That((await connection.Adapter.ReadAsync(file, next, 3, token)).Length).IsZero();
        await connection.Adapter.CloseAsync(file, next, token);
        _ = await otherConnection.Adapter.OpenAsync(file, 1, token);
        await Assert.That(await Count()).IsEqualTo(1);
        await otherConnection.Session.CloseAsync(token);
        await Assert.That(await Count()).IsZero();
    }

    [Test]
    public async Task NativeManagedPropertiesRejectDirectWritesOnLogicalAndExactObjects()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token, requireEncryption: true);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var ns = server.GroupType.NamespaceIndex;
        var companion = server.GroupCreatedEventType.NamespaceIndex;
        const string logical = "Layout/teams/A%3AB/schemas/same";
        foreach (var owner in new[] { "Layout", "Layout/teams/A%3AB", logical, logical + "/versions/current" })
        {
            var fields = await connection.Reader.BrowseAllAsync(new NodeId(owner, ns), token);
            string[] managed = owner == logical
                ? ["Epoch", "CreatedAt", "ModifiedAt", "MetaEpoch", "MetaCreatedAt", "MetaModifiedAt", "MetaReadonly"]
                : ["Epoch", "CreatedAt", "ModifiedAt"];
            foreach (var name in managed)
            {
                var node = fields.Single(field => field.BrowseName == new QualifiedName(name, companion)).Target;
                var before = await connection.Adapter.ReadJsonValueAsync(node, token);
                var replacement = name switch
                {
                    "Epoch" or "MetaEpoch" => new Variant(999u),
                    "MetaReadonly" => new Variant(true),
                    _ => Variant.From(DateTime.UnixEpoch)
                };
                var error = await Assert.ThrowsAsync<FederationException>(async () =>
                    await connection.Adapter.WriteValueAsync(node, replacement, token));
                await Assert.That(((ServiceResultException)error!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadNotWritable);
                var after = await connection.Adapter.ReadJsonValueAsync(node, token);
                await Assert.That(after.Value.GetRawText()).IsEqualTo(before.Value.GetRawText());
            }
        }
    }

    private const string DomainModel = """
        {"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema"}}},
        "partners":{"singular":"partner","ximportresources":["/teams/schemas"]}}}
        """;

    [Test]
    [Arguments("matched")]
    [Arguments("absent")]
    [Arguments("wrong")]
    public async Task LocalDocumentAliasesExposeOneHopUnderTheirOwnQualifiedIdentity(string evidence)
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = new NodeId("DomainLayout", server.GroupType.NamespaceIndex);
        var client = await OpenEventClientAsync(server, token, resolvedModelSource: selected =>
            selected != root || evidence == "absent" ? null : RegistryJson.Parse(evidence == "matched" ? DomainModel : "{}"));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        var companion = server.GroupCreatedEventType.NamespaceIndex;
        if (evidence == "wrong")
        {
            var conflict = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadModelDefinitionAsync(root, cancellationToken: token));
            await Assert.That(conflict!.Code).IsEqualTo(FederationErrorCode.InconsistentSnapshot);
            return;
        }
        _ = await reader.ReadModelDefinitionAsync(root, cancellationToken: token);
        var group = await reader.ResolveGroupNodeAsync(root, "partners", "view", server.GroupType,
            new NodeId("GroupCollectionType", companion), token);
        const string owner = "/partners/view";
        var folder = await reader.ResolveResourceCollectionNodeAsync(group, owner, "schemas",
            new NodeId("ResourceCollectionType", companion), token);
        var type = server.VersionedResourceType;
        if (evidence == "absent")
        {
            var unproven = await Assert.ThrowsAsync<FederationException>(async () =>
                await reader.ReadResourceMetaPropertiesAsync(folder, owner, "schemas", "alias", type, token));
            await Assert.That(unproven!.Diagnostic).IsEqualTo("malformed_xref");
            return;
        }
        var meta = await reader.ReadResourceMetaPropertiesAsync(folder, owner, "schemas", "alias", type, token);
        await Assert.That(meta.GetProperty("xref").GetString()).IsEqualTo("/teams/visible/schemas/Target");
        await Assert.That(meta.GetProperty("xid").GetString()).IsEqualTo("/partners/view/schemas/alias/meta");
        await Assert.That(meta.GetProperty("defaultversionid").GetString()).IsEqualTo("current");
        await Assert.That(meta.GetProperty("readonly").GetBoolean()).IsTrue();
        foreach (var version in new string?[] { null, "current", "old" })
        {
            var fields = await reader.ReadResourcePropertiesAsync(folder, owner, "schemas", "alias", type,
                version, server.ResourceVersionsType, token);
            await Assert.That(fields.GetProperty("schemaid").GetString()).IsEqualTo("alias");
            await Assert.That(fields.GetProperty("xid").GetString()).IsEqualTo("/partners/view/schemas/alias" +
                (version is null ? "" : "/versions/" + version));
            await Assert.That(fields.GetProperty("versionid").GetString()).IsEqualTo(version ?? "current");
            var content = await reader.ReadResourceDocumentAsync(folder, owner, "schemas", "alias", type,
                version, server.ResourceVersionsType, token);
            await Assert.That(Encoding.UTF8.GetString(content)).IsEqualTo(version == "old" ? "original" : "latest");
        }
        foreach (var (id, target) in new[] { ("hidden", "/teams/visible/schemas/Target"),
            ("missing", "/teams/visible/schemas/target"), ("chain", "/partners/view/schemas/alias") })
        {
            var minimal = await reader.ReadResourceMetaPropertiesAsync(folder, owner, "schemas", id, type, token);
            await Assert.That(minimal.GetProperty("schemaid").GetString()).IsEqualTo(id);
            await Assert.That(minimal.GetProperty("xref").GetString()).IsEqualTo(target);
            await Assert.That(minimal.TryGetProperty("readonly", out _)).IsFalse();
            await Assert.That(minimal.TryGetProperty("defaultversionid", out _)).IsFalse();
            var node = await reader.ResolveResourceNodeAsync(folder, owner, "schemas", id, type, cancellationToken: token);
            var children = await reader.BrowseAllAsync(node, token);
            await Assert.That(children.Any(item => item.BrowseName.Name is "ExternalReference" or "VersionId" or
                "Versions" or "Open" or "Name" or "Epoch")).IsFalse();
        }
        server.SetMetadataView(null);
        var denied = await Assert.ThrowsAsync<FederationException>(async () =>
            await reader.ReadResourceDocumentAsync(folder, owner, "schemas", "alias", type, cancellationToken: token));
        await Assert.That(denied!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
    }

    [Test]
    public async Task DomainCollectionReferencePreservesAnAuthorizedPathWithoutShortcuts()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var root = new NodeId("DomainLayout", server.GroupType.NamespaceIndex);
        var client = await OpenEventClientAsync(server, token, collectionReference: (owner, key) =>
            owner == root && key == "teams" ? ReferenceTypeIds.HasComponent : null);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        _ = await reader.ReadModelDefinitionAsync(root, cancellationToken: token);
        var companion = server.GroupCreatedEventType.NamespaceIndex;
        var group = await reader.ResolveGroupNodeAsync(root, "teams", "visible", server.GroupType,
            new NodeId("GroupCollectionType", companion), token);
        var children = await reader.BrowseAllAsync(root, token);
        await Assert.That(children.Any(child => child.Target == group)).IsFalse();
        var folder = children.Single(child => child.BrowseName.Name == "collection-teams");
        await Assert.That(folder.ReferenceType).IsEqualTo(ReferenceTypeIds.HasComponent);
        var entries = await reader.BrowseAllAsync(folder.Target, token);
        await Assert.That(entries.Single(child => child.Target == group).ReferenceType).IsEqualTo(ReferenceTypeIds.Organizes);
        var name = entries.Single(child => child.BrowseName == new QualifiedName("CollectionName", companion));
        await Assert.That(await connection.Adapter.ReadStringAsync(name.Target, token)).IsEqualTo("teams");
    }

    [Test]
    public async Task LocatorOnlyLayoutReportsTheUrlInMetadataButNeverOpensAnEmptyFile()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token,
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.DomainDocument));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        var root = new NodeId("Layout", server.GroupType.NamespaceIndex);
        var companion = server.GroupCreatedEventType.NamespaceIndex;
        using var capabilities = await reader.ReadCapabilitiesAsync(root, token);
        await Assert.That(capabilities.RootElement.GetProperty(OpcUaRegistryLayout.ExternalDocumentCapability).GetString())
            .IsEqualTo("locator-only");
        _ = await reader.ReadModelDefinitionAsync(root, cancellationToken: token);
        var group = await reader.ResolveGroupNodeAsync(root, "teams", "A:B", server.GroupType,
            new NodeId("GroupCollectionType", companion), token);
        var schemas = await reader.ResolveResourceCollectionNodeAsync(group, "/teams/A%3AB", "schemas",
            new NodeId("ResourceCollectionType", companion), token);
        foreach (var version in new string?[] { null, "v1" })
        {
            var metadata = await reader.ReadResourcePropertiesAsync(schemas, "/teams/A%3AB", "schemas", "external",
                server.VersionedResourceType, version, server.ResourceVersionsType, token);
            await Assert.That(metadata.GetProperty("schemaurl").GetString()).IsEqualTo("https://documents.invalid/plant%2Fv1");
            await Assert.That(metadata.GetProperty("contenttype").GetString()).IsEqualTo("application/schema+json");
            var node = await reader.ResolveResourceNodeAsync(schemas, "/teams/A%3AB", "schemas", "external",
                server.VersionedResourceType, version, server.ResourceVersionsType, token);
            var fields = await reader.BrowseAllAsync(node, token);
            var mime = fields.Single(field => field.BrowseName == new QualifiedName("MimeType"));
            await Assert.That((await connection.Adapter.ReadJsonValueAsync(mime.Target, token)).Value.GetString())
                .IsEqualTo("application/schema+json");
            await Assert.That(await connection.Adapter.ReadFileSizeAsync(node, token)).IsNull();
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await connection.Adapter.OpenAsync(node, 1, token));
            await Assert.That(((ServiceResultException)failure!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadNotReadable);
            var count = fields.Single(field => field.BrowseName == new QualifiedName("OpenCount"));
            await Assert.That((await connection.Adapter.ReadJsonValueAsync(count.Target, token)).Value.GetInt32()).IsZero();
        }
        var remote = await reader.ResolveResourceNodeAsync(schemas, "/teams/A%3AB", "schemas", "external",
            server.VersionedResourceType, "v0", server.ResourceVersionsType, token);
        var references = await reader.BrowseAllAsync(remote, token);
        var property = references.Single(field => field.BrowseName == new QualifiedName("ExternalReference", companion));
        var reference = await connection.Adapter.ReadExpandedNodeIdAsync(property.Target, token);
        await Assert.That(reference.NamespaceUri).IsEqualTo("urn:fixture:documents");
        await Assert.That(reference.ServerIndex).IsGreaterThan(0u);
        await Assert.That(references.Any(field => field.BrowseName.Name == "ResourceUrl")).IsFalse();
        var notReadable = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Adapter.OpenAsync(remote, 1, token));
        await Assert.That(((ServiceResultException)notReadable!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadNotReadable);
        server.SetMetadataView(null);
        var denied = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Adapter.ReadExpandedNodeIdAsync(property.Target, token));
        await Assert.That(((ServiceResultException)denied!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadUserAccessDenied);
    }

    [Test]
    public async Task ModelLayoutPreservesQualifiedOwnershipAndRetainedVersions()
    {
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var reader = connection.Reader;
        var root = new NodeId("Layout", server.GroupType.NamespaceIndex);
        var companion = server.GroupCreatedEventType.NamespaceIndex;
        _ = await reader.ReadModelDefinitionAsync(root, cancellationToken: token);
        var registry = await reader.ReadRegistryPropertiesAsync(root, token);
        await Assert.That(registry.GetProperty("registryid").GetString()).IsEqualTo("catalog");
        var group = await reader.ResolveGroupNodeAsync(root, "teams", "A:B", server.GroupType,
            new NodeId("GroupCollectionType", companion), token);
        var attributes = new NodeId("AttributesType", companion);
        var properties = await reader.ReadGroupPropertiesAsync(root, "teams", "A:B", server.GroupType,
            new NodeId("GroupCollectionType", companion), token);
        await Assert.That(properties.GetProperty("description").GetString()).IsEqualTo("Engineering");
        await Assert.That(properties.GetProperty("documentation").GetString()).IsEqualTo("https://docs.example/team");
        var teamLabels = await reader.ReadAttributesAsync(group, attributes, token);
        await Assert.That(teamLabels.GetProperty("site").GetString()).IsEqualTo("");
        var labelNode = (await reader.BrowseAllAsync(group, token)).Single(child => child.BrowseName.Name == "Labels");
        var site = (await reader.BrowseAllAsync(labelNode.Target, token)).Single(child => child.BrowseName.Name == "site");
        await Assert.That(site.BrowseName.NamespaceIndex).IsEqualTo((ushort)1);
        await Assert.That(site.ReferenceType).IsEqualTo(ReferenceTypeIds.HasProperty);
        var folders = new NodeId("ResourceCollectionType", companion);
        var schemas = await reader.ResolveResourceCollectionNodeAsync(group, "/teams/A%3AB", "schemas", folders, token);
        var empty = await reader.ResolveResourceCollectionNodeAsync(group, "/teams/A%3AB", "versioned", folders, token);
        await Assert.That((await reader.ReadResourceCollectionAsync(empty, "/teams/A%3AB", "versioned",
            server.VersionedResourceType, token)).GetArrayLength()).IsZero();
        var retained = await reader.ReadResourcePropertiesAsync(schemas, "/teams/A%3AB", "schemas", "same",
            server.VersionedResourceType, "old", server.ResourceVersionsType, token);
        await Assert.That(retained.GetProperty("xid").GetString()).IsEqualTo("/teams/A%3AB/schemas/same/versions/old");
        await Assert.That(retained.GetProperty("name").GetString()).IsEqualTo("Original");
        var logical = await reader.ReadResourcePropertiesAsync(schemas, "/teams/A%3AB", "schemas", "same",
            server.VersionedResourceType, cancellationToken: token);
        await Assert.That(logical.GetProperty("versionid").GetString()).IsEqualTo("current");
        var metaLabels = await reader.ReadResourceMetaAttributesAsync(schemas, "/teams/A%3AB", "schemas", "same",
            server.VersionedResourceType, attributes, token);
        await Assert.That(metaLabels.GetProperty("scope").GetString()).IsEqualTo("meta");
        foreach (var version in new[] { null, "current", "old" })
        {
            var node = await reader.ResolveResourceNodeAsync(schemas, "/teams/A%3AB", "schemas", "same",
                server.VersionedResourceType, version, server.ResourceVersionsType, token);
            var labels = await reader.ReadAttributesAsync(node, attributes, token);
            await Assert.That(labels.GetProperty("scope").GetString()).IsEqualTo(version ?? "current");
            if (version is not null)
            {
                var identity = await connection.Adapter.ReadVersionIdentityAsync(node,
                    new(server.VersionedResourceType, server.ResourceVersionsType), token);
                await Assert.That(identity.ResourceId.Value).IsEqualTo("same");
                await Assert.That(identity.VersionId.Value).IsEqualTo(version);
            }
            var fields = await reader.BrowseAllAsync(node, token);
            var expected = version == "old" ? "text/plain" : "application/octet-stream";
            foreach (var name in new[] { new QualifiedName("MimeType"), new QualifiedName("ContentType", companion) })
            {
                var property = fields.Single(child => child.BrowseName == name);
                var value = await connection.Adapter.ReadJsonValueAsync(property.Target, token);
                await Assert.That(value.Value.GetString()).IsEqualTo(expected);
            }
            var bytes = await reader.ReadResourceDocumentAsync(schemas, "/teams/A%3AB", "schemas", "same",
                server.VersionedResourceType, version, server.ResourceVersionsType, token);
            await Assert.That(Encoding.UTF8.GetString(bytes)).IsEqualTo(version == "old" ? "original" : "latest");
        }
        var metadata = await reader.ResolveResourceCollectionNodeAsync(group, "/teams/A%3AB", "metadata", folders, token);
        var entries = await reader.ReadMetadataResourceCollectionAsync(metadata, "/teams/A%3AB", "metadata",
            server.MetadataResourceType, token);
        await Assert.That(entries[0].GetProperty("metadataid").GetString()).IsEqualTo("same");
        foreach (var owner in new[] { root, group })
        {
            var children = await reader.BrowseAllAsync(owner, token);
            await Assert.That(children.Any(child => child.BrowseName.Name is "same" or "A:B" or "CollectionName")).IsFalse();
        }
    }

    [Test]
    public async Task ModelLayoutUsesEntityNamesAndRejectsInvalidPlacementsBeforePublication()
    {
        var context = new SystemContext(DefaultTelemetry.Create(static _ => { }))
        {
            NamespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:domain", CompanionNamespaceUri])
        };
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"docs":{"singular":"doc","maxversions":2},
            "notes":{"singular":"note","hasdocument":false,"maxversions":1}}},"empty":{"singular":"item",
            "resources":{"docs":{"singular":"doc","maxversions":2}}}}}
            """));
        var now = DateTime.UtcNow;
        var revision = new OpcUaEntityRevision(1, now, now);
        static BaseObjectTypeState Type(string name) => new() { NodeId = new NodeId(name, 2), IsAbstract = false };
        var types = new TypeTable(context.NamespaceUris);
        context.TypeTable = types;
        var groupBase = Type("GroupType").NodeId;
        var versionsBase = Type("ResourceVersionsType").NodeId;
        types.AddSubtype(ObjectTypeIds.FolderType, NodeId.Null);
        types.AddSubtype(groupBase, ObjectTypeIds.FolderType);
        types.AddSubtype(versionsBase, NodeId.Null);
        types.AddSubtype(Type("Department").NodeId, groupBase);
        types.AddSubtype(Type("Team").NodeId, Type("Department").NodeId);
        types.AddSubtype(Type("Versions").NodeId, versionsBase);
        OpcUaRegistryLayout CreateLayout(string capabilities, Func<NodeId, string, NodeId?>? relation = null) =>
            new(context, model, new NodeId("root", 1), RegistryId.Parse("catalog"),
            "1.0", revision, Type("Registry"), Type("Groups"), Type("Resources"),
            groupBase, versionsBase, Type("AttributesType"),
            RegistryJson.Parse(capabilities), _ => null, _ => null, collectionReference: relation);
        var reject = true;
        var hierarchy = CreateLayout("{}", (_, key) => reject && key == "notes" ? ReferenceTypeIds.HasTypeDefinition : null);
        await Assert.That(() => hierarchy.AddGroup("teams", RegistryId.Parse("a"), Type("Team"), revision))
            .Throws<ArgumentException>();
        reject = false;
        hierarchy.AddGroup("teams", RegistryId.Parse("a"), Type("Team"), revision);
        var layout = CreateLayout("{}");
        foreach (var wrong in new[] { Type("Versions"), Type("GroupType"), Type("Unregistered") })
        {
            await Assert.That(() => layout.AddGroup("teams", RegistryId.Parse("a"), wrong, revision))
                .Throws<ArgumentException>();
        }
        var type = Type("Team");
        type.IsAbstract = true;
        await Assert.That(() => layout.AddGroup("teams", RegistryId.Parse("a"), type, revision)).Throws<ArgumentException>();
        type.IsAbstract = false;
        await Assert.That(() => layout.AddGroup("teams", RegistryId.Parse("a"), type, revision with
        {
            Labels = new Dictionary<string, string>(StringComparer.Ordinal) { [new string('x', 513)] = "invalid" }
        })).Throws<ArgumentException>();
        var epoch = DateTime.FromFileTimeUtc(0);
        foreach (var invalid in new[] { epoch.AddTicks(-1), epoch, DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
            DateTime.SpecifyKind(now, DateTimeKind.Unspecified) })
        {
            await Assert.That(() => layout.AddGroup("teams", RegistryId.Parse("a"), type,
                revision with { CreatedAt = invalid })).Throws<ArgumentException>();
        }
        var earliest = epoch.AddTicks(1);
        var group = layout.AddGroup("teams", RegistryId.Parse("a"), type, revision with { ModifiedAt = earliest });
        await Assert.That(() => layout.AddGroup("teams", RegistryId.Parse("A"), type, revision)).Throws<ArgumentException>();
        var path = RegistryPath.Parse("/teams/a/docs/b/versions/v1");
        await Assert.That(() => layout.AddExternalDocumentResource(path, Type("Doc"), Type("Versions"), revision,
            revision, false, "https://documents.invalid/test", _ => null, _ => null)).Throws<InvalidOperationException>();
        await Assert.That(() => CreateLayout("""{"xregistrydotnetexternaldocuments":"cached"}""")).Throws<ArgumentException>();
        var external = CreateLayout("""{"xregistrydotnetexternaldocuments":"locator-only"}""");
        external.AddGroup("teams", RegistryId.Parse("a"), type, revision);
        foreach (var invalid in new[] { "relative.json", "https://user@documents.invalid/test", "https://documents.invalid/%GG" })
        {
            await Assert.That(() => external.AddExternalDocumentResource(path, Type("Doc"), Type("Versions"), revision,
                revision, false, invalid, _ => null, _ => null)).Throws<ArgumentException>();
        }
        external.AddExternalDocumentResource(path, Type("Doc"), Type("Versions"), revision,
            revision, false, "https://documents.invalid/test", _ => null, _ => null);
        var retained = RegistryPath.Parse("/teams/a/docs/b/versions/v0");
        await Assert.That(() => external.AddRetainedExternalVersion(retained, revision, _ => null,
            "https://documents.invalid/old", new ExpandedNodeId(new NodeId("other", 1)))).Throws<ArgumentException>();
        external.AddRetainedExternalVersion(retained, revision, _ => null, "https://documents.invalid/old");
        var abstractVersions = Type("Versions");
        abstractVersions.IsAbstract = true;
        foreach (var wrong in new[] { abstractVersions, type, Type("ResourceVersionsType"), Type("Unregistered") })
        {
            await Assert.That(() => layout.AddDocumentResource(path, Type("Doc"), wrong, revision, revision, false,
                ReadOnlyMemory<byte>.Empty, _ => null, _ => null)).Throws<ArgumentException>();
        }
        await Assert.That(() => layout.AddMetadataResource(path, type, revision, "{}"u8.ToArray(), _ => null))
            .Throws<ArgumentException>();
        await Assert.That(() => layout.AddDocumentResource(path, Type("Doc"), Type("Versions"), revision,
            revision with { ModifiedAt = epoch }, false, ReadOnlyMemory<byte>.Empty, _ => null, _ => null))
            .Throws<ArgumentException>();
        var doc = layout.AddDocumentResource(path, Type("Doc"), Type("Versions"), revision, revision, false,
            ReadOnlyMemory<byte>.Empty, _ => null, _ => null);
        var source = RegistryPath.Parse("/teams/a/docs/alias");
        foreach (var target in new[] { "/empty/a/docs/b", "/teams/a/notes/b", "/teams/a/docs/b/versions/v1", "/teams/a/docs/b$details" })
        {
            await Assert.That(() => layout.AddDocumentAlias(source, RegistryPath.Parse(target), Type("Doc"), true, _ => "view"))
                .Throws<ArgumentException>();
        }
        await Assert.That(() => layout.AddRetainedVersion(RegistryPath.Parse("/teams/a/docs/b/versions/V1"),
            revision, ReadOnlyMemory<byte>.Empty, _ => null)).Throws<ArgumentException>();
        var old = layout.AddRetainedVersion(RegistryPath.Parse("/teams/a/docs/b/versions/v0"), revision with { Name = "Old" },
            ReadOnlyMemory<byte>.Empty, _ => null);
        await Assert.That(() => layout.AddRetainedVersion(RegistryPath.Parse("/teams/a/docs/b/versions/v2"),
            revision, ReadOnlyMemory<byte>.Empty, _ => null)).Throws<ArgumentException>();
        var notePath = RegistryPath.Parse("/teams/a/notes/b/versions/v1");
        foreach (var invalid in new[] { "[]", """{"xid":"/teams/a/docs/b"}""", """{"noteid":"wrong"}""",
            """{"versionid":"v2"}""" })
        {
            await Assert.That(() => layout.AddMetadataResource(notePath, Type("Note"), revision,
                Encoding.UTF8.GetBytes(invalid), _ => null)).Throws<ArgumentException>();
        }
        var note = layout.AddMetadataResource(notePath, Type("Note"), revision, "{}"u8.ToArray(), _ => null);
        List<BaseInstanceState> Children(NodeState node)
        {
            var result = new List<BaseInstanceState>();
            node.GetChildren(context, result);
            return result;
        }
        var modified = (BaseDataVariableState)Children(group).Single(c => c.BrowseName.Name == "ModifiedAt");
        await Assert.That(modified.Value).IsEqualTo(new Variant(new DateTimeUtc(1L)));
        var folders = Children(layout.Root).Concat(Children(group)).OfType<BaseObjectState>()
            .Where(child => child is not FileState).ToArray();
        await Assert.That(folders.Length).IsEqualTo(4);
        foreach (var folder in folders)
        {
            await Assert.That(folder.ReferenceTypeId).IsEqualTo(ReferenceTypeIds.Organizes);
            var properties = Children(folder).OfType<BaseVariableState>().ToArray();
            await Assert.That(properties.Single().BrowseName).IsEqualTo(new QualifiedName("CollectionName", 2));
        }
        await Assert.That(Children(folders.Single(f => f.BrowseName.Name == "collection-empty")).Count).IsEqualTo(1);
        await Assert.That(doc.Versions.Parent).IsSameReferenceAs(doc.Resource);
        await Assert.That(doc.Versions.ReferenceTypeId).IsEqualTo(ReferenceTypeIds.HasComponent);
        await Assert.That(doc.Versions.BrowseName).IsEqualTo(new QualifiedName("Versions", 2));
        await Assert.That(old.Parent).IsSameReferenceAs(doc.Versions);
        await Assert.That(old.TypeDefinitionId).IsEqualTo(doc.Resource.TypeDefinitionId);
        await Assert.That(note.Metadata.TypeDefinitionId).IsEqualTo(ObjectTypeIds.FileType);
        foreach (var (entity, id, display, xid) in new (BaseObjectState, string, string, string)[]
        {
            (layout.Root, "catalog", "catalog", "/"), (group, "a", "a", "/teams/a"),
            (doc.Resource, "b", "b", "/teams/a/docs/b"), (note.Resource, "b", "b", "/teams/a/notes/b"),
            (doc.Version, "v1", "v1", path.ToXid()), (old, "v0", "Old", "/teams/a/docs/b/versions/v0")
        })
        {
            await Assert.That(entity.DisplayName.Text).IsEqualTo(display);
            if (entity != layout.Root)
            {
                await Assert.That(entity.BrowseName).IsEqualTo(new QualifiedName(id, 2));
                await Assert.That(entity.ReferenceTypeId).IsEqualTo(ReferenceTypeIds.Organizes);
            }
            var children = Children(entity);
            await Assert.That(children.Any(c => c.BrowseName.Name is "CollectionName" or "GroupId")).IsFalse();
            await Assert.That(children.Any(c => c.BrowseName.Name == "ResourceId")).IsEqualTo(entity == note.Resource);
            await Assert.That(children.Any(c => c.BrowseName.Name == "VersionId"))
                .IsEqualTo(entity == doc.Resource || entity == note.Resource);
            var property = (BaseDataVariableState)children.Single(c => c.BrowseName.Name == "Xid");
            await Assert.That(property.Value).IsEqualTo(new Variant(xid));
            await Assert.That(property.AccessLevel).IsEqualTo(AccessLevels.CurrentRead);
        }
    }

    [Test]
    public async Task WildcardDomainMappingFlowsThroughLiveSessionConnection()
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            useNamedGroupCollection: true, includeWildcardExtensions: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var contexts = new List<OpcUaPropertyMappingContext>();
        var client = await OpenEventClientAsync(server, deadline.Token, wildcardPropertyMapping: context =>
        {
            contexts.Add(context);
            return context.Reference.BrowseName.Name is "VendorCode" or "Policy" or "MetaPolicy";
        });
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var registry = await connection.Reader.ReadRegistryPropertiesAsync(connection.RegistryRoot, deadline.Token);
        var group = await connection.Reader.ReadGroupPropertiesAsync(connection.RegistryRoot, "teams", "team-a",
            server.GroupType, server.GroupCollectionType, deadline.Token);
        var resource = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);
        var meta = await connection.Reader.ReadResourceMetaPropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, deadline.Token);
        var version = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, "v1", server.ResourceVersionsType, deadline.Token);

        await Assert.That(registry.GetProperty("vendorcode").GetString()).IsEqualTo("registry-vendor");
        await Assert.That(registry.TryGetProperty("eventsourceurl", out _)).IsFalse();
        await Assert.That(group.GetProperty("vendorcode").GetString()).IsEqualTo("group-vendor");
        await Assert.That(group.GetProperty("region").GetString()).IsEqualTo("west");
        await Assert.That(group.TryGetProperty("unrelated", out _)).IsFalse();
        await Assert.That(group.TryGetProperty("groupid", out _)).IsFalse();
        await Assert.That(resource.GetProperty("policy").GetString()).IsEqualTo("version-policy");
        await Assert.That(resource.TryGetProperty("metapolicy", out _)).IsFalse();
        await Assert.That(meta.GetProperty("policy").GetString()).IsEqualTo("meta-policy");
        await Assert.That(version.GetProperty("metapolicy").GetString()).IsEqualTo("exact-policy");
        foreach (var owner in new[]
                 {
                     OpcUaAttributeOwnerKind.Registry, OpcUaAttributeOwnerKind.Group,
                     OpcUaAttributeOwnerKind.Resource, OpcUaAttributeOwnerKind.ResourceMeta,
                     OpcUaAttributeOwnerKind.Version
                 })
        {
            await Assert.That(contexts.Any(context => context.Owner == owner)).IsTrue();
        }
        await Assert.That(contexts.Any(context => context.Reference.BrowseName.Name == "EventSourceUrl")).IsFalse();
    }

    [Test]
    public async Task BindingNameDomainMappingFlowsThroughLiveSessionConnection()
    {
        await using var server = await InProcessRegistryServer.StartAsync(includeWildcardExtensions: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var bindingContexts = new List<OpcUaPropertyMappingContext>();
        var wildcardContexts = new List<OpcUaPropertyMappingContext>();
        var client = await OpenEventClientAsync(server, deadline.Token, wildcardPropertyMapping: context =>
        {
            wildcardContexts.Add(context);
            return context.AttributeName == "eventsourceurl";
        }, bindingNameDomainMapping: context =>
        {
            bindingContexts.Add(context);
            return context.Reference.Target.IdentifierAsString == "Registry.DomainEventSourceUrl";
        });
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var registry = await connection.Reader.ReadRegistryPropertiesAsync(connection.RegistryRoot, deadline.Token);

        await Assert.That(registry.GetProperty("eventsourceurl").GetString()).IsEqualTo("domain-value");
        await Assert.That(bindingContexts.Count).IsEqualTo(2);
        await Assert.That(bindingContexts.All(context =>
            context.Entity == connection.RegistryRoot && context.Owner == OpcUaAttributeOwnerKind.Registry &&
            context.AttributeName == "eventsourceurl")).IsTrue();
        await Assert.That(wildcardContexts.Count(context => context.AttributeName == "eventsourceurl")).IsEqualTo(1);
        await Assert.That(wildcardContexts.Single(context => context.AttributeName == "eventsourceurl")
            .Reference.Target.IdentifierAsString).IsEqualTo("Registry.DomainEventSourceUrl");
    }

    [Test]
    public async Task ResourceUrlRolesRemainSeparateThroughLiveSessionConnection()
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            includeWildcardExtensions: true, includeResourceUrlPair: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var bindingContexts = new List<OpcUaPropertyMappingContext>();
        var client = await OpenEventClientAsync(server, deadline.Token,
            wildcardPropertyMapping: context => context.AttributeName == "resourceurl",
            bindingNameDomainMapping: context =>
            {
                bindingContexts.Add(context);
                return context.Reference.Target.IdentifierAsString.EndsWith(
                    ".DomainResourceUrl", StringComparison.Ordinal);
            },
            resourceUrlMapping: _ => new(OpcUaResourceUrlKind.ProviderLocator));
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var resource = await connection.Reader.ReadResourceProjectionAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);
        var version = await connection.Reader.ReadResourceProjectionAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, "v1", server.ResourceVersionsType, deadline.Token);

        foreach (var projection in new[] { resource, version })
        {
            await Assert.That(projection.Metadata.GetProperty("resourceurl").GetString()).IsEqualTo("domain-value");
            await Assert.That(projection.ResourceUrl?.Value).IsEqualTo("opc.tcp://provider.example:4840");
            await Assert.That(projection.Metadata.TryGetProperty("schemaurl", out _)).IsFalse();
        }
        foreach (var owner in new[] { OpcUaAttributeOwnerKind.Resource, OpcUaAttributeOwnerKind.Version })
        {
            var contexts = bindingContexts.Where(context => context.Owner == owner &&
                context.Reference.BrowseName.Name == "ResourceUrl").ToArray();
            await Assert.That(contexts.Select(context => context.Reference.Target).Distinct().Count()).IsEqualTo(2);
            await Assert.That(contexts.Select(context => context.Reference.BrowseName.NamespaceIndex)
                .Distinct().Count()).IsEqualTo(2);
        }
    }

    [Test]
    public async Task ResourceAndMetaExtensionsStaySeparateThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(includeResourceMetaExtensions: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var resource = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);
        var meta = await connection.Reader.ReadResourceMetaPropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, deadline.Token);

        await Assert.That(resource.GetProperty("policy").GetString()).IsEqualTo("version-policy");
        await Assert.That(resource.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(resource.TryGetProperty("metapolicy", out _)).IsFalse();
        await Assert.That(meta.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(meta.GetProperty("policy").GetString()).IsEqualTo("meta-policy");
    }

    [Test]
    public async Task ResourceFixedMappingCollisionIsRejectedThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(includeResourceIdCollision: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var error = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
                "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token));

        await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Ambiguous);
    }

    [Test]
    public async Task FileTypeSizeAndDomainSizeRemainDistinctThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(includeFileNamedExtension: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var resource = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);
        var version = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, "v1", server.ResourceVersionsType, deadline.Token);
        var resourceBytes = await connection.Reader.ReadFileAsync(server.DocumentFile, deadline.Token);
        var versionBytes = await connection.Reader.ReadFileAsync(server.DocumentVersionFile, deadline.Token);

        await Assert.That(resource.GetProperty("size").GetString()).IsEqualTo("domain-size");
        await Assert.That(version.GetProperty("size").GetString()).IsEqualTo("domain-size");
        await Assert.That(resourceBytes).IsEquivalentTo(InitialWritableDocument, EqualityComparer<byte>.Default);
        await Assert.That(versionBytes).IsEquivalentTo(InitialWritableDocument, EqualityComparer<byte>.Default);
    }

    [Test]
    public async Task ConditionalDefaultAttributesUseLogicalVersionThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(includeConditionalModel: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var resource = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);
        var version = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, "v1", server.ResourceVersionsType, deadline.Token);

        await Assert.That(resource.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(resource.GetProperty("size").GetString()).IsEqualTo("domain-size");
        await Assert.That(version.GetProperty("isdefault").GetBoolean()).IsTrue();
        await Assert.That(version.GetProperty("size").GetString()).IsEqualTo("domain-size");
    }

    [Test]
    public async Task SameNamedDataVariablesDoNotReplacePropertiesThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            includeFileNamedExtension: true, includeDataVariableDecoys: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        _ = await connection.Reader.ReadModelDefinitionAsync(connection.RegistryRoot, cancellationToken: deadline.Token);

        var rootReferences = await connection.Reader.BrowseAllAsync(connection.RegistryRoot, deadline.Token);
        var resourceReferences = await connection.Reader.BrowseAllAsync(server.DocumentFile, deadline.Token);
        var registry = await connection.Reader.ReadRegistryPropertiesAsync(connection.RegistryRoot, deadline.Token);
        var resource = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, cancellationToken: deadline.Token);
        var version = await connection.Reader.ReadResourcePropertiesAsync(server.SchemaCollection, "/teams/team-a",
            "schemas", "schema-a", ObjectTypeIds.FileType, "v1", server.ResourceVersionsType, deadline.Token);

        await Assert.That(rootReferences.Count(reference => reference.BrowseName.Name == "SpecVersion" &&
            reference.ReferenceType == ReferenceTypeIds.HasProperty)).IsEqualTo(1);
        await Assert.That(rootReferences.Count(reference => reference.BrowseName.Name == "SpecVersion" &&
            reference.ReferenceType == ReferenceTypeIds.HasComponent)).IsEqualTo(1);
        await Assert.That(resourceReferences.Count(reference => reference.BrowseName.Name == "ResourceId" &&
            reference.ReferenceType == ReferenceTypeIds.HasProperty)).IsEqualTo(0);
        await Assert.That(resourceReferences.Count(reference => reference.BrowseName.Name == "ResourceId" &&
            reference.ReferenceType == ReferenceTypeIds.HasComponent)).IsEqualTo(1);
        await Assert.That(registry.GetProperty("specversion").GetString()).IsEqualTo("1.0");
        await Assert.That(resource.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(resource.GetProperty("size").GetString()).IsEqualTo("domain-size");
        await Assert.That(version.GetProperty("schemaid").GetString()).IsEqualTo("schema-a");
        await Assert.That(version.GetProperty("size").GetString()).IsEqualTo("domain-size");
    }

    [Test]
    public async Task CustomHasPropertySubtypeIsResolvedThroughTheOpcUaSessionAdapter()
    {
        await using var server = await InProcessRegistryServer.StartAsync(
            includeDataVariableDecoys: true, useCustomHasPropertySubtype: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        var customType = new NodeId("CustomHasProperty", connection.RegistryRoot.NamespaceIndex);
        var references = await connection.Reader.BrowseAllAsync(connection.RegistryRoot, deadline.Token);
        var registry = await connection.Reader.ReadRegistryPropertiesAsync(connection.RegistryRoot, deadline.Token);

        await Assert.That(references.Count(reference => reference.BrowseName.Name == "SpecVersion" &&
            reference.ReferenceType == customType && reference.TypeDefinition == VariableTypeIds.PropertyType))
            .IsEqualTo(1);
        await Assert.That(references.Count(reference => reference.BrowseName.Name == "SpecVersion" &&
            reference.ReferenceType == ReferenceTypeIds.HasComponent)).IsEqualTo(1);
        await Assert.That(registry.GetProperty("specversion").GetString()).IsEqualTo("1.0");
    }

    [Test]
    public async Task SinkMaterializesCanonicalEventFieldsAndOptionalEpochRules()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var routes = new TestEventRouteResolver(server.RegistryRootState);
        var cases = new[]
        {
            ("io.xregistry.registry.created", "/", Data(epoch: 1u), true, false, false),
            ("io.xregistry.registry.updated", "/", Data(epoch: 2u, changed: ["name"]), true, false, true),
            ("io.xregistry.registry.deleted", "/", null, false, false, false),
            ("io.xregistry.model.updated", "/model", null, false, false, false),
            ("io.xregistry.modelsource.updated", "/modelsource", null, false, false, false),
            ("io.xregistry.capabilities.updated", "/capabilities", Data(changed: ["pagination"]), false, false, true),
            ("io.xregistry.group.created", "/teams/g1", Data(epoch: 3u), true, false, false),
            ("io.xregistry.group.updated", "/teams/g2", Data(epoch: 4u, changed: ["name"]), true, false, true),
            ("io.xregistry.group.deprecated", "/teams/g3", null, false, false, false),
            ("io.xregistry.group.deleted", "/teams/g4", null, false, false, false),
            ("io.xregistry.resource.created", "/teams/g/files/r1", Data(epoch: 5u, metaEpoch: 5u), true, true, false),
            ("io.xregistry.resource.updated", "/teams/g/files/r2", Data(epoch: 6u, metaEpoch: 7u, changed: ["description"]), true, true, true),
            ("io.xregistry.resource.deprecated", "/teams/g/files/r3", null, false, false, false),
            ("io.xregistry.resource.deleted", "/teams/g/files/r4", null, false, false, false),
            ("io.xregistry.version.created", "/teams/g/files/r/versions/v1", Data(epoch: 8u), true, false, false),
            ("io.xregistry.version.updated", "/teams/g/files/r/versions/v2", Data(epoch: 9u, changed: ["contenttype"]), true, false, true),
            ("io.xregistry.version.deleted", "/teams/g/files/r/versions/v3", null, false, false, false),
        };

        for (var index = 0; index < cases.Length; index++)
        {
            var (type, subject, data, hasEpoch, hasMetaEpoch, hasChanged) = cases[index];
            var id = $"core-event:{index}";
            var notification = (await server.CaptureEventsAsync(
                Batch(Event(type, id, subject, data)), routes)).Single();

            await Assert.That(notification.EventType!.Value)
                .IsEqualTo(new NodeId($"EventType:{type}", server.RegistryRootState.NodeId.NamespaceIndex));
            await Assert.That(Convert.ToBase64String(notification.EventId!.Value.ToArray()))
                .IsEqualTo(EncodedEventId(id));
            await Assert.That(notification.SourceNode!.Value)
                .IsEqualTo(new NodeId($"Source:{subject}", server.RegistryRootState.NodeId.NamespaceIndex));
            await Assert.That(notification.SourceName!.Value).IsEqualTo(subject);
            await Assert.That(notification.Time!.Value.ToDateTimeOffset()).IsEqualTo(
                DateTimeOffset.Parse(EventTime, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            await Assert.That(server.ReadEventField(notification, "SourceUrl")).IsEqualTo(EventSourceUrl);
            await Assert.That(server.ReadEventField(notification, "Subject")).IsEqualTo(subject);
            await Assert.That(server.ReadEventField(notification, "Epoch") is not null).IsEqualTo(hasEpoch);
            await Assert.That(server.ReadEventField(notification, "MetaEpoch") is not null).IsEqualTo(hasMetaEpoch);
            await Assert.That(server.ReadEventField(notification, "Changed") is not null).IsEqualTo(hasChanged);
            await Assert.That(server.ReadEventField(notification, "TxId")).IsEqualTo(EventCorrelationId);
            await Assert.That(server.ReadEventField(notification, "CorrelationId")).IsNull();
        }
        await Assert.That(routes.Requests.Count).IsEqualTo(cases.Length);
    }

    [Test]
    public async Task EventConfigurationRejectsDuplicateSourceAndCyclicNotifierLinks()
    {
        var context = new SystemContext(DefaultTelemetry.Create(static _ => { }))
        {
            NamespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", CompanionNamespaceUri, "urn:domain"])
        };
        var root = new BaseObjectState(null) { NodeId = new NodeId("root", 2) };
        var group = new BaseObjectState(root) { NodeId = new NodeId("group", 2) };
        var resource = new BaseObjectState(group) { NodeId = new NodeId("resource", 2) };
        var resolver = new TestEventRouteResolver(root);
        var propertyId = new NodeId("source", 2);
        await Assert.That(() => OpcUaRegistryEventSink.Attach(context, root, root.NodeId, new Uri(EventSourceUrl), resolver))
            .Throws<ArgumentException>();
        await Assert.That(root.EventNotifier).IsEqualTo((byte)0);
        var sink = OpcUaRegistryEventSink.Attach(context, root, propertyId, new Uri(EventSourceUrl), resolver);
        await Assert.That(async () => await sink.PublishAsync(
            Batch(Event("io.xregistry.registry.deleted", "registry", "/")))).Throws<InvalidDataException>();
        await Assert.That(() => OpcUaRegistryEventSink.Attach(context, root, new NodeId("other", 2),
            new Uri("https://other.example"), resolver)).Throws<ArgumentException>();
        OpcUaRegistryEventSink.LinkNotifier(context, root, group);
        OpcUaRegistryEventSink.LinkNotifier(context, group, resource);
        await Assert.That(() => OpcUaRegistryEventSink.LinkNotifier(context, resource, root)).Throws<ArgumentException>();
        var links = new List<NodeState.Notifier>();
        resource.GetNotifiers(context, links, ReferenceTypeIds.HasNotifier, false);
        await Assert.That(links.Count).IsZero();
        var fields = new List<BaseInstanceState>();
        root.GetChildren(context, fields);
        await Assert.That(fields.Single().NodeId).IsEqualTo(propertyId);
    }

    [Test]
    public async Task VersionEventsTraverseDirectNotifiersFromExactVersionToRegistry()
    {
        OpcUaRegistryEventSink? sink = null;
        void Attach(ISystemContext context, BaseObjectState root, ushort companion)
        {
            var links = new List<NodeState.Notifier>();
            BaseObjectState Child(BaseObjectState parent, string id)
            {
                links.Clear();
                parent.GetNotifiers(context, links, ReferenceTypeIds.HasNotifier, false);
                return (BaseObjectState)links.Single(link => link.Node!.NodeId.IdentifierAsString == id).Node!;
            }
            var group = Child(root, "Registry.Group");
            var resource = Child(group, "Registry.VersionedResource");
            var version = Child(resource, "Registry.VersionedResource.Versions.v1");
            var resolver = new TestEventRouteResolver(root, createRoute: _ => new(
                new NodeId("VersionUpdatedEventType", companion), version.NodeId, "v1", version));
            sink = OpcUaRegistryEventSink.Attach(context, root,
                new NodeId("Registry.EventSourceUrl", root.NodeId.NamespaceIndex), new Uri(EventSourceUrl), resolver);
        }
        await using var server = await InProcessRegistryServer.StartAsync(useNamedGroupCollection: true, configureEvents: Attach);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, requireEncryption: true);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var resource = new NodeId("Registry.VersionedResource", server.GroupType.NamespaceIndex);
        var types = await connection.Adapter.ReadNamespaceArrayAsync(deadline.Token);
        var eventType = new NodeId("VersionUpdatedEventType", server.GroupCreatedEventType.NamespaceIndex);
        foreach (var (parent, child) in new[]
        {
            (ObjectIds.Server, connection.RegistryRoot),
            (connection.RegistryRoot, server.GroupNode),
            (server.GroupNode, resource),
            (server.GroupNode, server.MetadataResourceNode),
            (resource, server.VersionNode),
            (server.GroupNode, server.DocumentFile),
            (server.DocumentFile, server.DocumentVersionFile)
        })
        {
            var references = await connection.Reader.BrowseAllAsync(parent, deadline.Token);
            await Assert.That(references.Any(r => r.ReferenceType == ReferenceTypeIds.HasNotifier && r.Target == child))
                .IsTrue().Because($"{parent} must directly notify {child}.");
            var attributes = await connection.Session.ReadAsync(new RequestHeader(), 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = child, AttributeId = Attributes.EventNotifier }], deadline.Token);
            var notifier = attributes.Results[0];
            await Assert.That(notifier.StatusCode).IsEqualTo(StatusCodes.Good);
            await Assert.That(notifier.WrappedValue.AsBoxedObject() is byte flags &&
                (flags & EventNotifiers.SubscribeToEvents) != 0).IsTrue().Because($"{child} must permit event monitoring.");
        }
        foreach (var node in new[] { connection.RegistryRoot, server.GroupNode, resource, server.VersionNode })
        {
            var catalog = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                connection.Session, types, node, cancellationToken: deadline.Token);
            await Assert.That(catalog[eventType]).IsEqualTo("io.xregistry.version.updated");
        }
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var received = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.EventReceived += (_, args) => received.TrySetResult(args.Value);
        const string subject = "/teams/team-a/versioned/versioned-a/versions/v1";
        await sink!.PublishAsync(Batch(Event("io.xregistry.version.updated", "leaf", subject, Data(epoch: 2))), deadline.Token);
        var notification = await received.Task.WaitAsync(deadline.Token);
        await Assert.That(notification.SourceNode).IsEqualTo(server.VersionNode);
        await Assert.That(notification.Subject).IsEqualTo(subject);
        await Assert.That(notification.Epoch).IsEqualTo(2u);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task EventSourcePropertyUsesTheConfiguredAuthorityIndependentlyOfTheUaEndpoint(
        bool enabled, bool shiftedNamespace)
    {
        const string authority = "https://REGISTRY.example.test:443/catalog/";
        OpcUaRegistryEventSink? sink = null;
        void Attach(ISystemContext context, BaseObjectState root, ushort companion)
        {
            var resolver = new TestEventRouteResolver(root, createRoute: _ => new(
                new NodeId("GroupCreatedEventType", companion), new NodeId("Registry.Group", root.NodeId.NamespaceIndex),
                "Group", root));
            sink = OpcUaRegistryEventSink.Attach(context, root,
                new NodeId("Registry.EventSourceUrl", root.NodeId.NamespaceIndex), new Uri(authority), resolver);
        }
        await using var server = await InProcessRegistryServer.StartAsync(extraNamespace: shiftedNamespace,
            configureEvents: enabled ? Attach : static (_, root, _) => root.EventNotifier = 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, requireEncryption: true);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var nodes = await connection.Reader.BrowseAllAsync(connection.RegistryRoot, deadline.Token);
        var properties = nodes.Where(node => node.BrowseName.Name == "EventSourceUrl").ToArray();
        var metadata = await connection.Reader.ReadRegistryPropertiesAsync(connection.RegistryRoot, deadline.Token);
        await Assert.That(metadata.GetProperty("registryid").GetString()).IsEqualTo("registry-a");
        await Assert.That(metadata.TryGetProperty("eventsourceurl", out _)).IsFalse();
        if (!enabled)
        {
            await Assert.That(properties.Length).IsZero();
            return;
        }
        var property = properties.Single();
        await Assert.That(property.ReferenceType).IsEqualTo(ReferenceTypeIds.HasProperty);
        await Assert.That(property.TypeDefinition).IsEqualTo(VariableTypeIds.PropertyType);
        await Assert.That(property.BrowseName.NamespaceIndex).IsEqualTo(server.GroupCreatedEventType.NamespaceIndex);
        await Assert.That(await connection.Adapter.ReadStringAsync(property.Target, deadline.Token)).IsEqualTo(authority);
        var denied = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Adapter.WriteValueAsync(property.Target, new Variant(server.Endpoint), deadline.Token));
        await Assert.That(((ServiceResultException)denied!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadNotWritable);
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var received = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.EventReceived += (_, args) => received.TrySetResult(args.Value);
        await sink!.PublishAsync(Batch(Event("io.xregistry.group.created", "authority", "/teams/team-a",
            Data(epoch: 0), source: authority)), deadline.Token);
        var notification = await received.Task.WaitAsync(deadline.Token);
        await Assert.That(notification.SourceUrl).IsEqualTo(authority);
        await Assert.That(notification.SourceUrl.TrimEnd('/') + notification.Subject)
            .IsEqualTo("https://REGISTRY.example.test:443/catalog/teams/team-a");
        await Assert.That(notification.SourceNode).IsEqualTo(server.GroupNode);
    }

    [Test]
    [Arguments("https://registry.example.test/")]
    [Arguments("https://REGISTRY.example.test:443/root/")]
    public async Task SinkPreservesTheExactEventSourceUrl(string sourceUrl)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var batch = Batch(Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 1u),
            source: sourceUrl));

        var eventState = (await server.CaptureEventsAsync(batch, resolver,
            eventSourceUrl: new Uri(sourceUrl))).Single();

        await Assert.That(resolver.Requests.Single().SourceUrl).IsEqualTo(sourceUrl);
        await Assert.That(server.ReadEventField(eventState, "SourceUrl")).IsEqualTo(sourceUrl);
    }

    [Test]
    [Arguments("https://registry.example.test/", "https://registry.example.test")]
    [Arguments("https://REGISTRY.example.test:443/root/", "https://registry.example.test/root")]
    public async Task SinkRejectsSourceUrlsThatDifferFromTheConfiguredValue(
        string eventSourceUrl, string source)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var batch = Batch(Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 1u),
            source: source));

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await server.CaptureEventsAsync(batch, resolver, eventSourceUrl: new Uri(eventSourceUrl)));

        await Assert.That(resolver.Requests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("relative/path")]
    [Arguments("urn:registry:identity")]
    [Arguments("https://user:password@registry.example.test/")]
    [Arguments("https://registry.example.test/?query=value")]
    [Arguments("https://registry.example.test/#fragment")]
    public async Task SinkRejectsInvalidConfiguredEventSourceUrls(string eventSourceUrl)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var batch = Batch(Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 1u)));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await server.CaptureEventsAsync(batch, resolver,
                eventSourceUrl: new Uri(eventSourceUrl, UriKind.RelativeOrAbsolute)));

        await Assert.That(resolver.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task ConcurrentSubscribersReceiveTheSameNotificationWithAllOrNoChangedNames()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var password = RandomNumberGenerator.GetBytes(24);
        var otherPassword = RandomNumberGenerator.GetBytes(24);
        var items = new System.Collections.Concurrent.ConcurrentDictionary<uint, IEventMonitoredItem>();
        OpcUaRegistryEventSink? sink = null;
        void Attach(ISystemContext context, BaseObjectState root, ushort companion)
        {
            var resolver = new TestEventRouteResolver(root, createRoute: request => request.Subject == "/"
                ? new(new NodeId("RegistryUpdatedEventType", companion), root.NodeId, "Registry", root, request.Changed)
                : new(new NodeId("GroupCreatedEventType", companion), new NodeId("Registry.Group", root.NodeId.NamespaceIndex),
                    "Group", root));
            sink = OpcUaRegistryEventSink.Attach(context, root,
                new NodeId("Registry.EventSourceUrl", root.NodeId.NamespaceIndex), new Uri(EventSourceUrl), resolver);
        }
        await using var server = await InProcessRegistryServer.StartAsync(configureEvents: Attach,
            deployment: new(null, password, otherPassword, new(false), ObserveItem: item => items[item.Id] = item));
        var first = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using var firstApp = first.Application;
        await using var firstConnection = first.Connection;
        var second = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("other", otherPassword));
        await using var secondApp = second.Application;
        await using var secondConnection = second.Connection;
        await using var full = await OpcUaRegistryEventSubscription.CreateAsync(firstConnection, firstConnection.RegistryRoot, token);
        await using var restricted = await OpcUaRegistryEventSubscription.CreateAsync(secondConnection, secondConnection.RegistryRoot, token);
        var visible = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hidden = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        full.EventReceived += (_, args) => visible.TrySetResult(args.Value);
        restricted.EventReceived += (_, args) => hidden.TrySetResult(args.Value);
        full.NotificationFailed += (_, error) => visible.TrySetException(error);
        restricted.NotificationFailed += (_, error) => hidden.TrySetException(error);
        await Assert.That(items.Count).IsEqualTo(2);
        var engine = new RegistryEngine(new()
        {
            RegistryId = "catalog",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{"teams":{"singular":"team"}}}"""))
        }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        async Task<RegistryResult> Patch(string metadata) =>
            await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse("/"))
            {
                Metadata = RegistryJson.Parse(metadata)
            }, caller, token);
        await Patch("""{"description":"removed next"}""");
        var result = await Patch("""{"description":null,"teams":{"team-a":{}}}""");
        var batch = (await engine.ReadEventBatchesAsync(caller, cancellationToken: token))
            .Single(candidate => candidate.CorrelationId == result.CorrelationId);
        foreach (var item in items.Values)
        {
            await sink!.PublishToAsync(batch, item, (_, request, notifier) =>
                    request.Subject == "/" && notifier.NodeId == item.NodeId,
                (identity, _, name) => identity.DisplayName == "deployer" || name != "description", token);
        }
        var allowed = await visible.Task.WaitAsync(token);
        var omitted = await hidden.Task.WaitAsync(token);
        await Assert.That(allowed.Changed!.ToArray()).IsEquivalentTo(
            ["description", "teams", "teamscount", "epoch", "modifiedat"], StringComparer.Ordinal);
        await Assert.That(omitted.Changed).IsNull();
        await Assert.That(omitted.Id).IsEqualTo(allowed.Id);
        await Assert.That(omitted.Epoch).IsEqualTo(result.Metadata!.RootElement.GetProperty("epoch").GetUInt32());
        await Assert.That(omitted.TxId).IsEqualTo(result.CorrelationId);
    }

    [Test]
    public async Task SinkOmitsChangedWhenTheFullSetCannotBeDisclosed()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState, _ => null);
        var eventState = (await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.resource.updated", "id:1", "/teams/g/files/r",
                Data(epoch: 12u, metaEpoch: 13u, changed: ["secret", "name"]))), resolver)).Single();
        await Assert.That(server.ReadEventField(eventState, "Changed")).IsNull();
        var sourceChanged = resolver.Requests.Single().Changed!;
        await Assert.That(sourceChanged.Count).IsEqualTo(2);
        await Assert.That(sourceChanged[0]).IsEqualTo("secret");
        await Assert.That(sourceChanged[1]).IsEqualTo("name");
    }

    [Test]
    public async Task SinkDisclosesTheCompleteChangedSetInAnyOrder()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState, _ => ["name", "description"]);
        var eventState = (await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.resource.updated", "id:1", "/teams/g/files/r",
                Data(epoch: 12u, metaEpoch: 13u, changed: ["description", "name"]))), resolver)).Single();
        var changed = server.ReadEventField(eventState, "Changed");

        var changedNames = changed switch
        {
            string[] names => names,
            ArrayOf<string> names => names.ToArray() ?? [],
            _ => []
        };
        await Assert.That(changedNames.Length).IsEqualTo(2);
        await Assert.That(changedNames[0]).IsEqualTo("name");
        await Assert.That(changedNames[1]).IsEqualTo("description");
    }

    [Test]
    public async Task SinkRejectsPartialChangedDisclosureBeforeReportingAnyEvent()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState,
            request => request.Changed is null ? null : ["name"]);
        var batch = Batch(
            Event("io.xregistry.registry.created", "id:root", "/", Data(epoch: 1u)),
            Event("io.xregistry.group.updated", "id:group", "/teams/g",
                Data(epoch: 1u, changed: ["secret", "name"])));
        var reported = 0;

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await server.CaptureEventsAsync(batch, resolver, (_, _) => reported++));

        await Assert.That(resolver.Requests.Count).IsEqualTo(2);
        await Assert.That(reported).IsEqualTo(0);
    }

    [Test]
    public async Task SinkSnapshotsChangedDisclosureBeforeValidation()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var disclosure = new ChangingDisclosure();
        var resolver = new TestEventRouteResolver(server.RegistryRootState, _ => disclosure);

        var eventState = (await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.updated", "id:1", "/teams/g",
                Data(epoch: 1u, changed: ["name"]))), resolver)).Single();
        var changed = server.ReadEventField(eventState, "Changed");
        var changedNames = changed switch
        {
            string[] names => names,
            ArrayOf<string> names => names.ToArray() ?? [],
            _ => []
        };

        await Assert.That(changedNames.Length).IsEqualTo(1);
        await Assert.That(changedNames[0]).IsEqualTo("name");
    }

    [Test]
    [Arguments(1, "/teams/g/files/r")]
    [Arguments(2, "/teams/g")]
    [Arguments(3, "/")]
    [Arguments(4, null)]
    public async Task RecursiveDeletionSelectsTheNearestSurvivorForTheWholeBatch(int count, string? survivor)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var events = new[]
        {
            Event("io.xregistry.version.deleted", "version", "/teams/g/files/r/versions/v"),
            Event("io.xregistry.resource.deleted", "resource", "/teams/%67/files/%72"),
            Event("io.xregistry.group.deleted", "group", "/teams/g"),
            Event("io.xregistry.registry.deleted", "registry", "/")
        };
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var reported = await server.CaptureEventsAsync(Batch(events.Take(count).Reverse().ToArray()), resolver);
        await Assert.That(reported.Count).IsEqualTo(count);
        await Assert.That(resolver.Requests.All(item => item.DeletionNotifierXid == survivor)).IsTrue();
        await Assert.That(resolver.Requests.Select(item => item.Subject)
            .SequenceEqual(events.Take(count).Select(item => item["subject"]!.GetValue<string>()))).IsTrue();
    }

    [Test]
    [Arguments("registry")]
    [Arguments("group")]
    [Arguments("resource")]
    public async Task RecursiveDeletionReportsThroughTheSurvivingServerOrRegistry(string scope)
    {
        var deleteRegistry = scope == "registry";
        var deleteResource = scope == "resource";
        OpcUaRegistryEventSink? sink = null;
        void Attach(ISystemContext context, BaseObjectState root, ushort companion)
        {
            var links = new List<NodeState.Notifier>();
            root.GetNotifiers(context, links, ReferenceTypeIds.HasNotifier, false);
            var groupNode = links.Single(link => link.Node!.NodeId.IdentifierAsString == "Registry.Group").Node!;
            var resolver = new TestEventRouteResolver(root, createRoute: request =>
            {
                var (type, id) = request.Type switch
                {
                    "io.xregistry.registry.created" => ("RegistryCreatedEventType", "Registry"),
                    "io.xregistry.registry.deleted" => ("RegistryDeletedEventType", "Registry"),
                    "io.xregistry.registry.updated" => ("RegistryUpdatedEventType", "Registry"),
                    "io.xregistry.group.updated" => ("GroupUpdatedEventType", "Registry.Group"),
                    "io.xregistry.group.deleted" => ("GroupDeletedEventType", "Registry.Group"),
                    "io.xregistry.resource.deleted" => ("ResourceDeletedEventType", "Registry.VersionedResource"),
                    "io.xregistry.version.deleted" => ("VersionDeletedEventType", "Registry.VersionedResource.Versions.v1"),
                    _ => throw new InvalidOperationException("Unexpected event.")
                };
                var notifier = request.DeletionNotifierXid == "/teams/team-a" || request.Type == "io.xregistry.group.updated"
                    ? groupNode : request.DeletionNotifierXid == "/" || request.Type is "io.xregistry.registry.updated" or "io.xregistry.registry.created"
                        ? root : ((IServerContext)((ServerSystemContext)context).Server).ServerObject;
                return new(new NodeId(type, companion), new NodeId(id, root.NodeId.NamespaceIndex), id,
                    notifier);
            });
            sink = OpcUaRegistryEventSink.Attach(context, root,
                new NodeId("Registry.EventSourceUrl", root.NodeId.NamespaceIndex), new Uri(EventSourceUrl), resolver);
        }
        await using var server = await InProcessRegistryServer.StartAsync(configureEvents: Attach);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, requireEncryption: true);
        await using var application = client.Application;
        await using var connection = client.Connection;
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, deleteRegistry ? ObjectIds.Server : deleteResource ? server.GroupNode : connection.RegistryRoot, deadline.Token);
        var notifications = new List<OpcUaRegistryEvent>();
        var creation = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.NotificationFailed += (_, error) => complete.TrySetException(error);
        subscription.EventReceived += (_, args) =>
        {
            if (args.Value.Type == "io.xregistry.registry.created")
            {
                creation.TrySetResult(args.Value);
                return;
            }
            notifications.Add(args.Value);
            if (notifications.Count == (deleteResource ? 3 : 4)) { complete.TrySetResult(); }
        };
        const string group = "/teams/team-a";
        const string resource = group + "/versioned/versioned-a";
        const string version = resource + "/versions/v1";
        string transaction;
        uint? finalEpoch = null;
        if (deleteRegistry)
        {
            var layout = LifecycleLayout();
            var source = new Uri(EventSourceUrl);
            await sink!.PublishAsync(layout.PrepareRegistryCreation(source, "new-registry", FixedEventTime), deadline.Token);
            var initial = await creation.Task.WaitAsync(deadline.Token);
            await Assert.That(initial.Epoch).IsEqualTo(1u);
            await Assert.That(initial.TxId).IsEqualTo("new-registry");
            await Assert.That(initial.Subject).IsEqualTo("/");
            layout.AddGroup("teams", RegistryId.Parse("team-a"), LifecycleType("Team"), LifecycleRevision);
            layout.AddDocumentResource(RegistryPath.Parse(version), LifecycleType("Artifact"), LifecycleType("Versions"),
                LifecycleRevision, LifecycleRevision, false, ExpectedVersionDocument, _ => "view", _ => "view");
            transaction = EventCorrelationId;
            await sink.PublishAsync(layout.PrepareRegistryDeletion(source, transaction, FixedEventTime.AddMinutes(1)),
                deadline.Token);
        }
        else
        {
            var engine = new RegistryEngine(new()
            {
                RegistryId = "registry-a",
                PublicRoot = new Uri(EventSourceUrl),
                Model = RegistryModel.Compile(RegistryJson.Parse("""
                    {"groups":{"teams":{"singular":"team","resources":{"versioned":{"singular":"artifact"}}}}}
                    """))
            }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
            var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "integration-writer")], "test")));
            using var bytes = new MemoryStream(ExpectedVersionDocument);
            var created = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version))
            {
                Document = bytes
            }, caller, deadline.Token);
            await engine.AcknowledgeEventBatchAsync(created.CorrelationId!, caller, deadline.Token);
            var deleted = await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse(deleteResource ? resource : group)),
                caller, deadline.Token);
            transaction = deleted.CorrelationId!;
            var current = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(deleteResource ? group : "/")),
                caller, deadline.Token);
            await Assert.That(current.Metadata!.RootElement.GetProperty(deleteResource ? "versionedcount" : "teamscount").GetInt32()).IsZero();
            finalEpoch = current.Metadata.RootElement.GetProperty("epoch").GetUInt32();
            await Assert.That(await engine.DeliverEventBatchesAsync(sink!, caller, cancellationToken: deadline.Token)).IsEqualTo(1);
        }
        await complete.Task.WaitAsync(deadline.Token);
        string[] expected = deleteResource ? [version, resource, group] : [version, resource, group, "/"];
        await Assert.That(notifications.Select(item => item.Subject).SequenceEqual(expected)).IsTrue();
        await Assert.That(notifications[0].SourceNode).IsEqualTo(server.VersionNode);
        await Assert.That(notifications[^1].SourceNode).IsEqualTo(deleteResource ? server.GroupNode : connection.RegistryRoot);
        await Assert.That(notifications.All(item => item.TxId == transaction)).IsTrue();
        await Assert.That(notifications.SkipLast(1).All(item => item.Epoch is null)).IsTrue();
        await Assert.That(notifications[^1].Epoch).IsEqualTo(finalEpoch);
        await Assert.That(notifications[^1].Type).IsEqualTo(deleteRegistry
            ? "io.xregistry.registry.deleted" : deleteResource ? "io.xregistry.group.updated" : "io.xregistry.registry.updated");
    }

    private static OpcUaEntityRevision LifecycleRevision => new(1, FixedEventTime.UtcDateTime, FixedEventTime.UtcDateTime);

    private static BaseObjectTypeState LifecycleType(string name) =>
        new() { NodeId = new NodeId(name, 2), IsAbstract = false };

    private static OpcUaRegistryLayout LifecycleLayout()
    {
        var context = new SystemContext(DefaultTelemetry.Create(static _ => { }))
        {
            NamespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", "urn:domain", CompanionNamespaceUri])
        };
        var types = new TypeTable(context.NamespaceUris);
        context.TypeTable = types;
        var groupBase = LifecycleType("GroupType").NodeId;
        var versionsBase = LifecycleType("ResourceVersionsType").NodeId;
        types.AddSubtype(groupBase, NodeId.Null);
        types.AddSubtype(versionsBase, NodeId.Null);
        types.AddSubtype(LifecycleType("Team").NodeId, groupBase);
        types.AddSubtype(LifecycleType("Versions").NodeId, versionsBase);
        var model = RegistryModel.Compile(RegistryJson.Parse("""
            {"groups":{"teams":{"singular":"team","resources":{"versioned":{"singular":"artifact","maxversions":2}}}}}
            """));
        return new OpcUaRegistryLayout(context, model, new NodeId("Registry", 1), RegistryId.Parse("registry-a"),
            "1.0", LifecycleRevision, LifecycleType("Registry"), LifecycleType("Groups"), LifecycleType("Resources"),
            groupBase, versionsBase, LifecycleType("Attributes"), RegistryJson.Parse("{}"), _ => "view", _ => "view");
    }

    [Test]
    public async Task AliasProjectionFreezesTargetInventoryAndKeepsDanglingDeletionMinimal()
    {
        var layout = LifecycleLayout();
        layout.AddGroup("teams", RegistryId.Parse("g"), LifecycleType("Team"), LifecycleRevision);
        const string collection = "/teams/g/versioned/";
        var type = LifecycleType("Artifact");
        var target = RegistryPath.Parse(collection + "source");
        layout.AddDocumentResource(RegistryPath.Parse(collection + "source/versions/current"), type,
            LifecycleType("Versions"), LifecycleRevision, LifecycleRevision, false, ExpectedVersionDocument,
            _ => "target", _ => "target");
        layout.AddDocumentAlias(RegistryPath.Parse(collection + "copy"), target, type, true, _ => "alias");
        layout.AddDocumentAlias(RegistryPath.Parse(collection + "dangling"), RegistryPath.Parse(collection + "absent"),
            type, true, _ => "alias");
        await Assert.That(() => layout.AddRetainedVersion(RegistryPath.Parse(collection + "source/versions/late"),
            LifecycleRevision, ExpectedVersionDocument, _ => "target")).Throws<InvalidOperationException>();
        await Assert.That(() => layout.AddDocumentResource(RegistryPath.Parse(collection + "absent/versions/late"),
            type, LifecycleType("Versions"), LifecycleRevision, LifecycleRevision, false, ExpectedVersionDocument,
            _ => "target", _ => "target")).Throws<InvalidOperationException>();
        var batch = layout.PrepareRegistryDeletion(new Uri(EventSourceUrl), EventCorrelationId, FixedEventTime);
        await Assert.That(batch.Events.RootElement.EnumerateArray().Select(e => e.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(["/", "/teams/g", collection + "source", collection + "source/versions/current",
                collection + "copy", collection + "copy/versions/current", collection + "dangling"], StringComparer.Ordinal);
    }

    [Test]
    public async Task RegistryDeletionIncludesRetainedVersionsAndNeverReturnsAPartialBatch()
    {
        var layout = LifecycleLayout();
        layout.AddGroup("teams", RegistryId.Parse("g"), LifecycleType("Team"), LifecycleRevision);
        const string resource = "/teams/g/versioned/a";
        layout.AddDocumentResource(RegistryPath.Parse(resource + "/versions/current"), LifecycleType("Artifact"),
            LifecycleType("Versions"), LifecycleRevision, LifecycleRevision, false, ExpectedVersionDocument,
            _ => "view", _ => "view");
        layout.AddRetainedVersion(RegistryPath.Parse(resource + "/versions/old"), LifecycleRevision,
            ExpectedVersionDocument, _ => "view");
        RegistryEventBatch Prepare(int limit) => layout.PrepareRegistryDeletion(new Uri(EventSourceUrl),
            EventCorrelationId, FixedEventTime, new() { MaxEvents = limit });
        var failure = await Assert.That(() => Prepare(4)).Throws<RegistryException>();
        await Assert.That(failure!.Diagnostic.Code).IsEqualTo("event_limit");
        var batch = Prepare(5);
        await Assert.That(batch.Events.RootElement.EnumerateArray().Select(e => e.GetProperty("subject").GetString()!).ToArray())
            .IsEquivalentTo(["/", "/teams/g", resource, resource + "/versions/current", resource + "/versions/old"],
                StringComparer.Ordinal);
    }

    [Test]
    public async Task SinkResolvesCompleteBatchBeforeReportingAndOrdersDeletesLeafFirst()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var trace = new List<string>();
        var resolver = new TestEventRouteResolver(server.RegistryRootState, onResolve: request =>
            trace.Add($"resolve:{request.Subject}"));
        var batch = Batch(
            Event("io.xregistry.group.deleted", "id:group", "/teams/g"),
            Event("io.xregistry.registry.updated", "id:registry", "/", Data(epoch: 15u)),
            Event("io.xregistry.resource.deleted", "id:resource", "/teams/g/files/r"),
            Event("io.xregistry.version.deleted", "id:version", "/teams/g/files/r/versions/v"));

        var published = await server.CaptureEventsAsync(batch, resolver, (_, eventState) =>
            trace.Add($"report:{eventState.SourceName!.Value}"));

        await Assert.That(string.Join("\n", resolver.Requests.Select(static request => request.Subject)))
            .IsEqualTo("/teams/g/files/r/versions/v\n/teams/g/files/r\n/teams/g\n/");
        await Assert.That(string.Join("\n", trace.Take(4)))
            .IsEqualTo("resolve:/teams/g/files/r/versions/v\nresolve:/teams/g/files/r\nresolve:/teams/g\nresolve:/");
        await Assert.That(string.Join("\n", trace.Skip(4)))
            .IsEqualTo("report:/teams/g/files/r/versions/v\nreport:/teams/g/files/r\nreport:/teams/g\nreport:/");
        await Assert.That(published.Count).IsEqualTo(4);
    }

    [Test]
    [Arguments("io.xregistry.group.created", "/teams/g", "/teams/g")]
    [Arguments("io.xregistry.group.created", "/teams/g", "/teams/%67")]
    [Arguments("io.xregistry.group.deprecated", "/teams/g", "/teams/%67")]
    [Arguments("io.xregistry.resource.updated", "/teams/g/files/r", "/teams/%67/files/%72")]
    [Arguments("io.xregistry.version.deleted", "/teams/g/files/r/versions/v", "/teams/%67/files/r/versions/%76")]
    [Arguments("io.xregistry.model.updated", "/model", "/%6Dodel")]
    public async Task SinkRejectsDuplicateEventTypesForEquivalentSubjects(
        string type, string firstSubject, string secondSubject)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        JsonObject? EventData() => type switch
        {
            "io.xregistry.group.created" => Data(epoch: 1u),
            "io.xregistry.resource.updated" => Data(epoch: 1u, metaEpoch: 2u),
            _ => null
        };
        var batch = Batch(
            Event(type, "id:1", firstSubject, EventData()),
            Event(type, "id:2", secondSubject, EventData()));
        var reported = 0;

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await server.CaptureEventsAsync(batch, resolver, (_, _) => reported++));

        await Assert.That(resolver.Requests.Count).IsEqualTo(0);
        await Assert.That(reported).IsEqualTo(0);
    }

    [Test]
    [Arguments("created", "updated")]
    [Arguments("updated", "created")]
    [Arguments("created", "deleted")]
    [Arguments("deleted", "created")]
    [Arguments("updated", "deleted")]
    [Arguments("deleted", "updated")]
    public async Task SinkRejectsConflictingLifecycleActionsForOneSubject(string firstAction, string secondAction)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        JsonObject? EventData(string action) => action == "deleted" ? null : Data(epoch: 1u);
        var batch = Batch(
            Event($"io.xregistry.group.{firstAction}", "id:1", "/teams/g", EventData(firstAction)),
            Event($"io.xregistry.group.{secondAction}", "id:2", "/teams/%67", EventData(secondAction)));
        var reported = 0;

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await server.CaptureEventsAsync(batch, resolver, (_, _) => reported++));

        await Assert.That(resolver.Requests.Count).IsEqualTo(0);
        await Assert.That(reported).IsEqualTo(0);
    }

    [Test]
    public async Task SinkOmitsTransientVersionsAndUnavailableDefaultEpochUpdatesButKeepsIndependentEvents()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var batch = Batch(
            Event("io.xregistry.resource.updated", "target", "/teams/g/files/r", Data(epoch: 0u, metaEpoch: 4u)),
            Event("io.xregistry.version.created", "create", "/teams/g/files/r/versions/1", Data(epoch: 0u)),
            Event("io.xregistry.version.deleted", "prune", "/teams/g/files/r/versions/1"),
            Event("io.xregistry.resource.updated", "alias", "/teams/g/files/alias", Data(epoch: 8u, metaEpoch: 8u)),
            Event("io.xregistry.version.deleted", "alias-child", "/teams/g/files/alias/versions/2"));
        var native = new RegistryEventBatch(batch.CorrelationId, batch.Events,
            unavailableDefaultEpochs: [EncodedEventId("alias")]);
        var reported = await server.CaptureEventsAsync(native, resolver);
        await Assert.That(reported.Select(static item => item.SourceName!.Value).ToArray())
            .IsEquivalentTo(["/teams/g/files/alias/versions/2", "/teams/g/files/r"], StringComparer.Ordinal);
        await Assert.That(resolver.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SinkAllowsDeprecationWithAnUpdateAndDistinctSubjects()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var batch = Batch(
            Event("io.xregistry.group.updated", "id:updated", "/teams/g",
                Data(epoch: 1u, changed: ["deprecated"])),
            Event("io.xregistry.group.deprecated", "id:deprecated", "/teams/%67"),
            Event("io.xregistry.group.created", "id:other", "/teams/other", Data(epoch: 1u)));

        var reported = await server.CaptureEventsAsync(batch, resolver);

        await Assert.That(resolver.Requests.Count).IsEqualTo(3);
        await Assert.That(reported.Count).IsEqualTo(3);
    }

    [Test]
    [Arguments(null)]
    [Arguments("omitted-transaction")]
    [Arguments("xregtxid")]
    [Arguments("xregcorrelationid")]
    [Arguments("action")]
    [Arguments("registry")]
    [Arguments("xid")]
    [Arguments("txid")]
    [Arguments("missing-action")]
    [Arguments("missing-extension")]
    [Arguments("missing-payload-transaction")]
    [Arguments("missing-payload")]
    [Arguments("malformed-time")]
    [Arguments("conflicting-time")]
    [Arguments("equivalent-time-precision")]
    [Arguments("conflicting-time-precision")]
    [Arguments("different-context-time")]
    [Arguments("malformed-context-time")]
    [Arguments("null-context-time")]
    [Arguments("missing-both-times")]
    [Arguments("null-transaction")]
    [Arguments("non-json-content-type")]
    [Arguments("mixed-data-representations")]
    [Arguments("unsupported-envelope-version")]
    [Arguments("missing-envelope-version")]
    [Arguments("binary-data-only")]
    public async Task SinkChecksTransactionPayloadBeforeRouting(string? invalidField)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        const string type = "io.xregistry.group.updated";
        const string subject = "/teams/g";
        var data = Data(epoch: 2u, changed: ["epoch"]);
        data["action"] = type;
        data["registry"] = EventSourceUrl;
        data["xid"] = subject;
        data["txid"] = EventCorrelationId;
        data["time"] = "2026-09-15T08:30:00-04:00";
        var envelope = Event(type, "id:2", subject, data);
        envelope["xregtxid"] = EventCorrelationId;
        switch (invalidField)
        {
            case null:
                break;
            case "omitted-transaction":
                envelope.Remove("xregtxid");
                data.Remove("txid");
                break;
            case "xregtxid" or "xregcorrelationid":
                envelope[invalidField] = "different";
                break;
            case "missing-action":
                data.Remove("action");
                break;
            case "missing-extension":
                envelope.Remove("xregtxid");
                break;
            case "missing-payload-transaction":
                data.Remove("txid");
                break;
            case "missing-payload":
                envelope.Remove("data");
                break;
            case "malformed-time":
                data["time"] = "2026-09-15";
                break;
            case "conflicting-time":
                data["time"] = "2026-09-15T12:30:01Z";
                break;
            case "equivalent-time-precision":
                data["time"] = "2026-09-15T08:30:00.000-04:00";
                break;
            case "conflicting-time-precision":
                data["time"] = "2026-09-15T12:30:00.000000001Z";
                break;
            case "different-context-time":
                envelope["time"] = "2026-09-15T08:30:46-04:00";
                break;
            case "malformed-context-time":
                envelope["time"] = "2026-09-15";
                break;
            case "null-context-time":
                envelope["time"] = null;
                break;
            case "missing-both-times":
                envelope.Remove("time");
                data.Remove("time");
                break;
            case "null-transaction":
                envelope["xregtxid"] = null;
                data.Remove("txid");
                break;
            case "non-json-content-type":
                envelope["datacontenttype"] = "application/xml";
                break;
            case "mixed-data-representations":
                envelope["data_base64"] = "e30=";
                break;
            case "unsupported-envelope-version":
                envelope["specversion"] = "0.3";
                break;
            case "missing-envelope-version":
                envelope.Remove("specversion");
                break;
            case "binary-data-only":
                envelope.Remove("data");
                envelope.Remove("xregtxid");
                envelope["type"] = "io.xregistry.group.deleted";
                envelope["data_base64"] = "e30=";
                break;
            default:
                data[invalidField] = "different";
                break;
        }

        var firstData = Data(epoch: 1u);
        firstData["time"] = "2026-09-15T12:30:00Z";
        var batch = Batch(Event("io.xregistry.registry.created", "id:1", "/", firstData), envelope);
        if (invalidField is null or "omitted-transaction" or "equivalent-time-precision" or "different-context-time" or
            "null-context-time" or "null-transaction")
        {
            var reported = await server.CaptureEventsAsync(batch, resolver);
            await Assert.That(reported.Count).IsEqualTo(2);
            await Assert.That(server.ReadEventField(reported[1], "TxId"))
                .IsEqualTo(invalidField is "omitted-transaction" or "null-transaction" ? null : EventCorrelationId);
            if (invalidField == "different-context-time")
            {
                var second = resolver.Requests.Single(request => request.Subject == subject);
                await Assert.That(second.Time).IsEqualTo(new DateTimeOffset(2026, 9, 15, 12, 30, 0, TimeSpan.Zero));
                await Assert.That(second.Time.Offset).IsEqualTo(TimeSpan.Zero);
            }
            if (invalidField == "null-context-time")
            {
                var second = resolver.Requests.Single(request => request.Subject == subject);
                await Assert.That(second.Time).IsEqualTo(new DateTimeOffset(2026, 9, 15, 12, 30, 0, TimeSpan.Zero));
            }
            return;
        }

        await Assert.ThrowsAsync<InvalidDataException>(async () => await server.CaptureEventsAsync(batch, resolver));
        await Assert.That(resolver.Requests.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("noncanonical-type")]
    [Arguments("subject-mismatch")]
    [Arguments("source-mismatch")]
    [Arguments("correlation-mismatch")]
    [Arguments("epoch-overflow")]
    [Arguments("duplicate-id")]
    [Arguments("different-times")]
    [Arguments("non-base64-id")]
    [Arguments("noncanonical-base64-id")]
    [Arguments("base64-id-with-whitespace")]
    [Arguments("empty-id")]
    [Arguments("missing-transition")]
    [Arguments("orphan-transition")]
    [Arguments("transition-on-other-event")]
    public async Task InvalidBatchIsRejectedBeforeRouteResolution(string invalidCase)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);
        var first = Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 1u));
        var batch = invalidCase switch
        {
            "noncanonical-type" => Batch(Event("io.xregistry.group.undeprecated", "id:1", "/teams/g")),
            "subject-mismatch" => Batch(Event("io.xregistry.group.created", "id:1", "/teams/g/files/r", Data(epoch: 1u))),
            "source-mismatch" => Batch(Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 1u),
                source: "https://other.example.test")),
            "correlation-mismatch" => Batch(Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 1u),
                correlationId: "another-interaction")),
            "epoch-overflow" => Batch(Event("io.xregistry.registry.created", "id:1", "/", JsonNode.Parse("""{"epoch":4294967296}""")!.AsObject())),
            "duplicate-id" => Batch(first, Event("io.xregistry.registry.created", "id:1", "/", Data(epoch: 2u))),
            "different-times" => Batch(first, Event("io.xregistry.registry.updated", "id:2", "/", Data(epoch: 2u),
                time: "2026-09-15T12:30:46Z")),
            "non-base64-id" => BatchWithRawId("id:1"),
            "noncanonical-base64-id" => BatchWithRawId("Zh=="),
            "base64-id-with-whitespace" => BatchWithRawId("AQ I="),
            "empty-id" => BatchWithRawId(""),
            "missing-transition" => new RegistryEventBatch(EventCorrelationId,
                Batch(Event("io.xregistry.group.deprecated", "id:1", "/teams/g")).Events),
            "orphan-transition" => new RegistryEventBatch(EventCorrelationId,
                Batch(Event("io.xregistry.group.deprecated", "id:1", "/teams/g")).Events,
                [new(EncodedEventId("id:1"), RegistryDeprecationTransition.SetOrChanged),
                 new(EncodedEventId("id:other"), RegistryDeprecationTransition.Removed)]),
            "transition-on-other-event" => new RegistryEventBatch(EventCorrelationId,
                Batch(Event("io.xregistry.group.created", "id:1", "/teams/g", Data(epoch: 1u))).Events,
                [new(EncodedEventId("id:1"), RegistryDeprecationTransition.SetOrChanged)]),
            _ => throw new ArgumentOutOfRangeException(nameof(invalidCase))
        };

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await server.CaptureEventsAsync(batch, resolver));
        await Assert.That(resolver.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task EventBatchOwnsAndValidatesDeprecationTransitions()
    {
        var eventId = EncodedEventId("id:1");
        var source = new Dictionary<string, RegistryDeprecationTransition>(StringComparer.Ordinal)
        {
            [eventId] = RegistryDeprecationTransition.SetOrChanged
        };
        var events = Batch(Event("io.xregistry.group.deprecated", "id:1", "/teams/g")).Events;
        var batch = new RegistryEventBatch(EventCorrelationId, events, source);
        source[eventId] = RegistryDeprecationTransition.Removed;
        source["id:2"] = RegistryDeprecationTransition.Removed;

        await Assert.That(batch.DeprecationTransitions.Count).IsEqualTo(1);
        await Assert.That(batch.DeprecationTransitions[eventId])
            .IsEqualTo(RegistryDeprecationTransition.SetOrChanged);
        await Assert.That(() => new RegistryEventBatch(EventCorrelationId, events,
            [new("id:1", (RegistryDeprecationTransition)99)])).Throws<ArgumentException>();
        await Assert.That(() => new RegistryEventBatch(EventCorrelationId, events,
            [new("id:1", RegistryDeprecationTransition.SetOrChanged),
             new("id:1", RegistryDeprecationTransition.Removed)])).Throws<ArgumentException>();
        await Assert.That(() => new RegistryEventBatch(EventCorrelationId, events,
            [new("", RegistryDeprecationTransition.Removed)])).Throws<ArgumentException>();
    }

    [Test]
    [Arguments("unknown")]
    [Arguments("duplicate")]
    [Arguments("empty")]
    [Arguments("without-source")]
    public async Task UnsafeChangedDisclosureAndCancellationReportNothing(string invalidDisclosure)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var eventBatch = Batch(Event("io.xregistry.resource.updated", "id:1", "/teams/g/files/r",
            Data(epoch: 4u, metaEpoch: 5u,
                changed: invalidDisclosure == "without-source" ? null : ["name", "description"])));
        var unsafeResolver = new TestEventRouteResolver(server.RegistryRootState,
            _ => invalidDisclosure switch
            {
                "unknown" => ["name", "restricted"],
                "duplicate" => ["name", "name"],
                "empty" => ["name", ""],
                "without-source" => [],
                _ => throw new ArgumentOutOfRangeException(nameof(invalidDisclosure))
            });
        var reported = 0;

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await server.CaptureEventsAsync(eventBatch, unsafeResolver, (_, _) => reported++));
        await Assert.That(reported).IsEqualTo(0);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var canceledResolver = new TestEventRouteResolver(server.RegistryRootState);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await server.CaptureEventsAsync(eventBatch, canceledResolver, cancellationToken: cancelled.Token));
        await Assert.That(canceledResolver.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TargetDeletionRoutesTheAliasVersionThroughTheSurvivingAliasWithoutDeletingIt()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "registry-a",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"versioned":{"singular":"artifact"}}}}}
                """))
        }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        const string target = "/teams/g/versioned/target";
        const string alias = "/teams/g/versioned/alias";
        const string aliasVersion = alias + "/versions/v1";
        const string targetVersion = target + "/versions/v1";
        using var bytes = new MemoryStream(ExpectedVersionDocument);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(targetVersion)) { Document = bytes }, caller);
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(alias + "$details"))
        {
            Metadata = RegistryJson.Parse("""{"meta":{"xref":"/teams/g/versioned/target"}}""")
        }, caller);
        var deleted = await engine.ExecuteAsync(new(RegistryAction.Delete, RegistryPath.Parse(target)), caller);
        var batch = (await engine.ReadEventBatchesAsync(caller)).Single(b => b.CorrelationId == deleted.CorrelationId);
        var update = batch.Events.RootElement.EnumerateArray().Single(e => e.GetProperty("subject").ValueEquals(alias));
        await Assert.That(update.GetProperty("type").GetString()).IsEqualTo("io.xregistry.resource.updated");
        await Assert.That(batch.UnavailableDefaultEpochs).Contains(update.GetProperty("id").GetString()!);

        var root = server.RegistryRootState;
        var groupNotifier = new BaseObjectState(root)
        {
            NodeId = new NodeId("g", root.NodeId.NamespaceIndex),
            BrowseName = new QualifiedName("g", root.NodeId.NamespaceIndex),
            DisplayName = new LocalizedText("g"),
            EventNotifier = EventNotifiers.SubscribeToEvents
        };
        var aliasNotifier = new BaseObjectState(groupNotifier)
        {
            NodeId = new NodeId("alias", root.NodeId.NamespaceIndex),
            BrowseName = new QualifiedName("alias", root.NodeId.NamespaceIndex),
            DisplayName = new LocalizedText("alias"),
            EventNotifier = EventNotifiers.SubscribeToEvents
        };
        var routes = new TestEventRouteResolver(root, createRoute: request => new(
            new NodeId(request.Type, root.NodeId.NamespaceIndex),
            new NodeId("source:" + request.Subject, root.NodeId.NamespaceIndex), request.Subject,
            request.DeletionNotifierXid == alias ? aliasNotifier : groupNotifier));
        var delivered = new Dictionary<string, NodeState>(StringComparer.Ordinal);
        var events = await server.CaptureEventsAsync(batch, routes,
            (notifier, item) => delivered.Add(item.SourceName!.Value!, notifier));
        await Assert.That(routes.Requests.Single(r => r.Subject == aliasVersion).DeletionNotifierXid).IsEqualTo(alias);
        await Assert.That(routes.Requests.Single(r => r.Subject == targetVersion).DeletionNotifierXid).IsEqualTo("/teams/g");
        await Assert.That(ReferenceEquals(delivered[aliasVersion], aliasNotifier)).IsTrue();
        await Assert.That(ReferenceEquals(delivered[targetVersion], groupNotifier)).IsTrue();
        await Assert.That(delivered.ContainsKey(alias)).IsFalse();
        var projected = events.Single(e => Equals(server.ReadEventField(e, "Subject"), aliasVersion));
        var original = events.Single(e => Equals(server.ReadEventField(e, "Subject"), targetVersion));
        await Assert.That(projected.SourceNode!.Value == original.SourceNode!.Value).IsFalse();
        var retained = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(alias + "/meta")), caller);
        await Assert.That(retained.Metadata!.RootElement.GetProperty("xref").GetString()).IsEqualTo(target);
    }

    [Test]
    public async Task FirstVersionAndResourceCreationRequireDistinctNativeSourcesBeforeAnyReport()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "registry-a",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse("""
                {"groups":{"teams":{"singular":"team","resources":{"versioned":{"singular":"artifact"}}}}}
                """))
        }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity("test")));
        const string resource = "/teams/g/versioned/a";
        const string version = resource + "/versions/v1";
        using var bytes = new MemoryStream(ExpectedVersionDocument);
        var created = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(version))
        {
            Document = bytes
        }, caller);
        var batch = (await engine.ReadEventBatchesAsync(caller)).Single(b => b.CorrelationId == created.CorrelationId);
        var root = server.RegistryRootState;
        var events = await server.CaptureEventsAsync(batch, new TestEventRouteResolver(root));
        var parent = events.Single(e => Equals(server.ReadEventField(e, "Subject"), resource));
        var child = events.Single(e => Equals(server.ReadEventField(e, "Subject"), version));
        await Assert.That(parent.Time!.Value).IsEqualTo(child.Time!.Value);
        await Assert.That(parent.SourceNode!.Value == child.SourceNode!.Value).IsFalse();
        await Assert.That(parent.SourceName!.Value == child.SourceName!.Value).IsFalse();
        await Assert.That(events.All(e => Equals(server.ReadEventField(e, "TxId"), created.CorrelationId))).IsTrue();
        foreach (var sameNode in new[] { true, false })
        {
            var reported = 0;
            var resolver = new TestEventRouteResolver(root, createRoute: request => new(
                new NodeId(request.Type, 1), new NodeId(sameNode ? resource : request.Subject, 1),
                sameNode ? request.Subject : resource, root));
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await server.CaptureEventsAsync(batch, resolver, (_, _) => reported++));
            await Assert.That(reported).IsZero();
        }
    }

    [Test]
    public async Task CommittedRegistryOutboxBatchIsDeliveredAndAcknowledgedThroughOpcUa()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var persistence = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "opcua-events",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"teams":{"singular":"team","resources":{}}}}""")),
        }, persistence, new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "integration-writer")], "test")));
        var result = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
        {
            Metadata = RegistryJson.Parse("{}"),
        }, caller);
        var committedIds = (await engine.ReadEventBatchesAsync(caller))
            .Single(batch => batch.CorrelationId == result.CorrelationId).Events.RootElement
            .EnumerateArray().Select(static item => item.GetProperty("id").GetString()!).ToArray();
        var reported = new List<BaseEventState>();
        var resolver = new TestEventRouteResolver(server.RegistryRootState);

        var delivered = await server.DeliverEventBatchesAsync(engine, caller, resolver,
            (_, eventState) => reported.Add(eventState));

        await Assert.That(delivered).IsEqualTo(1);
        await Assert.That(reported.Count).IsGreaterThan(0);
        await Assert.That(reported.Select(static eventState => eventState.SourceName!.Value)
            .Contains("/teams/g")).IsTrue();
        foreach (var eventState in reported)
        {
            await Assert.That(server.ReadEventField(eventState, "SourceUrl")).IsEqualTo(EventSourceUrl);
            await Assert.That(server.ReadEventField(eventState, "TxId")).IsEqualTo(result.CorrelationId);
            await Assert.That(eventState.EventId!.Value.ToArray().Length).IsGreaterThan(0);
        }
        await Assert.That((await engine.ReadEventBatchesAsync(caller)).Count).IsEqualTo(0);
        await Assert.That(resolver.Requests.All(request => request.SourceUrl == EventSourceUrl)).IsTrue();
        await Assert.That(resolver.Requests.Select(static request => request.Id).ToArray())
            .IsEquivalentTo(committedIds, StringComparer.Ordinal);
        await Assert.That(reported.Select(static item => Convert.ToBase64String(item.EventId!.Value.ToArray())).ToArray())
            .IsEquivalentTo(committedIds, StringComparer.Ordinal);
    }

    [Test]
    public async Task RetryingAfterPartialReportKeepsTheCommittedEventIds()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "opcua-events",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"teams":{"singular":"team","resources":{}}}}""")),
        }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "integration-writer")], "test")));
        var result = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
        {
            Metadata = RegistryJson.Parse("{}"),
        }, caller);
        var firstAttempt = new List<string>();
        await Assert.ThrowsAsync<IOException>(async () =>
            await server.DeliverEventBatchesAsync(engine, caller, new TestEventRouteResolver(server.RegistryRootState),
                (_, item) =>
                {
                    firstAttempt.Add(Convert.ToBase64String(item.EventId!.Value.ToArray()));
                    throw new IOException("The event reporter failed.");
                }));

        var pending = (await engine.ReadEventBatchesAsync(caller))
            .Single(batch => batch.CorrelationId == result.CorrelationId);
        var committedIds = pending.Events.RootElement.EnumerateArray()
            .Select(static item => item.GetProperty("id").GetString()!).ToArray();
        var retried = new List<string>();
        var delivered = await server.DeliverEventBatchesAsync(engine, caller,
            new TestEventRouteResolver(server.RegistryRootState),
            (_, item) => retried.Add(Convert.ToBase64String(item.EventId!.Value.ToArray())));

        await Assert.That(firstAttempt.Count).IsEqualTo(1);
        await Assert.That(retried.Contains(firstAttempt[0], StringComparer.Ordinal)).IsTrue();
        await Assert.That(retried.ToArray()).IsEquivalentTo(committedIds, StringComparer.Ordinal);
        await Assert.That(delivered).IsEqualTo(1);
        await Assert.That((await engine.ReadEventBatchesAsync(caller)).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DelayedDeprecationEventsUseTheStateOfTheirOwnCommit(bool resource)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var persistence = new InMemoryRegistryPersistence();
        var options = new RegistryEngineOptions
        {
            RegistryId = "opcua-events",
            PublicRoot = new Uri(EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"teams":{"singular":"team","resources":{"notes":{"singular":"note","hasdocument":false}}}}}""")),
            TimeProvider = new FixedTimeProvider(FixedEventTime),
        };
        var engine = new RegistryEngine(options, persistence, new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "integration-writer")], "test")));
        var subject = resource ? "/teams/g/notes/n" : "/teams/g";
        var path = resource ? subject + "/meta" : subject;
        await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse(subject))
        {
            Metadata = RegistryJson.Parse("{}"),
        }, caller);
        var deprecated = await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(path))
        {
            Metadata = RegistryJson.Parse("""{"deprecated":{"effective":"2025-01-01T00:00:00Z"}}"""),
        }, caller);
        var undeprecated = await engine.ExecuteAsync(new(RegistryAction.Patch, RegistryPath.Parse(path))
        {
            Metadata = RegistryJson.Parse("""{"deprecated":null}"""),
        }, caller);
        var current = await engine.ExecuteAsync(new(RegistryAction.Read, RegistryPath.Parse(path)), caller);
        var currentlyDeprecated = current.Metadata!.RootElement.TryGetProperty("deprecated", out var value) &&
            value.ValueKind != JsonValueKind.Null;
        await Assert.That(currentlyDeprecated).IsFalse();

        var prefix = resource ? "Resource" : "Group";
        var eventType = $"io.xregistry.{(resource ? "resource" : "group")}.deprecated";
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: request =>
        {
            var typeName = request.Type == eventType ? request.DeprecationTransition switch
            {
                RegistryDeprecationTransition.SetOrChanged => $"{prefix}DeprecatedEventType",
                RegistryDeprecationTransition.Removed => $"{prefix}UndeprecatedEventType",
                _ => throw new InvalidOperationException("The deprecation transition is missing.")
            } : $"Other:{request.Type}";
            return new(new NodeId(typeName, server.RegistryRootState.NodeId.NamespaceIndex),
                new NodeId($"Source:{request.Subject}", server.RegistryRootState.NodeId.NamespaceIndex),
                request.Subject, server.RegistryRootState);
        });
        var restarted = new RegistryEngine(options, persistence, new PermitAllPolicy());
        var batches = await restarted.ReadEventBatchesAsync(caller);
        var first = batches.Single(batch => batch.CorrelationId == deprecated.CorrelationId);
        var second = batches.Single(batch => batch.CorrelationId == undeprecated.CorrelationId);
        var firstCloudEvent = first.Events.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == eventType);
        var secondCloudEvent = second.Events.RootElement.EnumerateArray()
            .Single(item => item.GetProperty("type").GetString() == eventType);
        foreach (var (cloudEvent, batch) in new[] { (firstCloudEvent, first), (secondCloudEvent, second) })
        {
            var data = cloudEvent.GetProperty("data");
            await Assert.That(data.GetProperty("action").GetString()).IsEqualTo(eventType);
            await Assert.That(data.GetProperty("xid").GetString()).IsEqualTo(subject);
            await Assert.That(data.GetProperty("txid").GetString()).IsEqualTo(batch.CorrelationId);
            await Assert.That(data.TryGetProperty("deprecationtransitions", out _)).IsFalse();
        }
        await Assert.That(first.DeprecationTransitions[firstCloudEvent.GetProperty("id").GetString()!])
            .IsEqualTo(RegistryDeprecationTransition.SetOrChanged);
        await Assert.That(second.DeprecationTransitions[secondCloudEvent.GetProperty("id").GetString()!])
            .IsEqualTo(RegistryDeprecationTransition.Removed);
        var firstEvents = await server.CaptureEventsAsync(first, resolver);
        var secondEvents = await server.CaptureEventsAsync(second, resolver);

        static BaseEventState FindEvent(RegistryEventBatch batch, string type, IReadOnlyList<BaseEventState> events)
        {
            var id = batch.Events.RootElement.EnumerateArray()
                .Single(item => item.GetProperty("type").GetString() == type).GetProperty("id").GetString();
            return events.Single(item => Convert.ToBase64String(item.EventId!.Value.ToArray()) == id);
        }

        await Assert.That(FindEvent(first, eventType, firstEvents).EventType!.Value)
            .IsEqualTo(new NodeId($"{prefix}DeprecatedEventType", server.RegistryRootState.NodeId.NamespaceIndex));
        await Assert.That(FindEvent(second, eventType, secondEvents).EventType!.Value)
            .IsEqualTo(new NodeId($"{prefix}UndeprecatedEventType", server.RegistryRootState.NodeId.NamespaceIndex));
    }

    private static RegistryEventBatch Batch(params JsonObject[] events)
    {
        var array = new JsonArray();
        var transitions = new List<KeyValuePair<string, RegistryDeprecationTransition>>();
        foreach (var item in events)
        {
            if (item["type"]?.GetValue<string>() is "io.xregistry.group.deprecated" or
                "io.xregistry.resource.deprecated")
            {
                transitions.Add(new(item["id"]!.GetValue<string>(), RegistryDeprecationTransition.SetOrChanged));
            }
            array.Add((JsonNode)item);
        }
        return new(EventCorrelationId, RegistryJson.Parse(array.ToJsonString()), transitions);
    }

    private static RegistryEventBatch BatchWithRawId(string id)
    {
        var item = Event("io.xregistry.registry.created", "placeholder", "/", Data(epoch: 1u));
        item["id"] = id;
        return Batch(item);
    }

    private static string EncodedEventId(string id) => Convert.ToBase64String(Encoding.UTF8.GetBytes(id));

    private static JsonObject Event(
        string type,
        string id,
        string subject,
        JsonObject? data = null,
        string source = EventSourceUrl,
        string time = EventTime,
        string correlationId = EventCorrelationId)
    {
        var result = new JsonObject
        {
            ["specversion"] = "1.0",
            ["type"] = type,
            ["id"] = EncodedEventId(id),
            ["source"] = source,
            ["subject"] = subject,
            ["time"] = time,
            ["xregtxid"] = correlationId,
        };
        data ??= new JsonObject();
        data["action"] = type;
        data["registry"] = source;
        data["xid"] = subject;
        data["txid"] = correlationId;
        data["time"] ??= time;
        result["data"] = data;
        return result;
    }

    private static JsonObject Data(uint? epoch = null, uint? metaEpoch = null, string[]? changed = null)
    {
        var result = new JsonObject();
        if (epoch.HasValue)
        {
            result["epoch"] = epoch.Value;
        }
        if (metaEpoch.HasValue)
        {
            result["meta.epoch"] = metaEpoch.Value;
        }
        if (changed is not null)
        {
            var names = new JsonArray();
            foreach (var name in changed)
            {
                names.Add((JsonNode?)name);
            }
            result["changed"] = names;
        }
        return result;
    }

    private sealed class TestEventRouteResolver(
        NodeState notifier,
        Func<OpcUaRegistryEventRouteRequest, IReadOnlyList<string>?>? discloseChanged = null,
        Action<OpcUaRegistryEventRouteRequest>? onResolve = null,
        Func<OpcUaRegistryEventRouteRequest, OpcUaRegistryEventRoute>? createRoute = null)
        : IOpcUaRegistryEventRouteResolver
    {
        public List<OpcUaRegistryEventRouteRequest> Requests { get; } = [];

        public ValueTask<OpcUaRegistryEventRoute> ResolveAsync(
            OpcUaRegistryEventRouteRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            onResolve?.Invoke(request);
            var route = createRoute?.Invoke(request) ?? new(
                new NodeId($"EventType:{request.Type}", notifier.NodeId.NamespaceIndex),
                new NodeId($"Source:{request.Subject}", notifier.NodeId.NamespaceIndex),
                request.Subject,
                notifier,
                discloseChanged is null ? request.Changed : discloseChanged(request));
            return ValueTask.FromResult(route);
        }
    }

    private sealed class ChangingDisclosure : IReadOnlyList<string>
    {
        private int enumerations;

        public int Count => 1;
        public string this[int index] => index == 0 ? "name" : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<string> GetEnumerator()
        {
            var name = Interlocked.Increment(ref enumerations) <= 3 ? "name" : "restricted";
            return ((IEnumerable<string>)new[] { name }).GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class PermitAllPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(
            ClaimsPrincipal caller,
            RegistryAccess access,
            RegistryPath path,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(true);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Test]
    [Arguments(false, false, "none")]
    [Arguments(true, false, "none")]
    [Arguments(false, true, "none")]
    [Arguments(true, true, "none")]
    [Arguments(false, false, "service")]
    [Arguments(false, true, "service")]
    [Arguments(false, false, "repeated")]
    [Arguments(false, false, "already-absent")]
    [Arguments(false, false, "cancel")]
    [Arguments(false, false, "interrupted-without-cancellation")]
    public async Task SubscriptionCreatesAndRemovesAnEventMonitoredItemOnARealServer(
        bool cancelStop, bool concurrentStop, string deletionFailure)
    {
        var failDeletion = deletionFailure != "none";
        var expectedDeletionRequests = deletionFailure is "repeated" or "already-absent" ? 3 :
            failDeletion ? 2 : 1;
        await using var server = await InProcessRegistryServer.StartAsync();
        var telemetry = DefaultTelemetry.Create(static _ => { });
        await using var clientApplication = new ApplicationInstance(telemetry)
        {
            ApplicationName = "XRegistry OPC UA Integration Client",
            ApplicationType = ApplicationType.Client,
        };
        var clientCertificates = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
            "CN=XRegistry OPC UA Integration Client, O=xregistry-dotnet, DC=localhost",
            CertificateStoreType.Directory,
            server.PkiRoot);
        var clientConfiguration = await clientApplication
            .Build("urn:xregistry:opcua:integration:client", "uri:xregistry.org:opcua:integration:client")
            .AsClient()
            .AddSecurityConfiguration(clientCertificates, server.PkiRoot)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync();
        if (!await clientApplication.CheckApplicationInstanceCertificatesAsync(true))
        {
            throw new InvalidOperationException("The integration client certificate is invalid.");
        }
        var target = CreateTarget(server.Endpoint);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await using var connection = await OpcUaSessionConnection.OpenAsync(
            target,
            clientConfiguration,
            telemetry,
            new UserIdentity(),
            server.RegistryType,
            static endpoint => endpoint.SecurityMode == MessageSecurityMode.None &&
                endpoint.SecurityPolicyUri == SecurityPolicies.None,
            static profile => profile == Profiles.UaTcpTransport,
            static version => version == "1.0",
            cancellation.Token);
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection,
            connection.RegistryRoot,
            cancellation.Token);

        await Assert.That(connection.SpecVersion).IsEqualTo("1.0");
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
        if (!cancelStop && !concurrentStop && deletionFailure == "none")
        {
            var namespaceUris = await connection.Adapter.ReadNamespaceArrayAsync(cancellation.Token);
            var discovered = await OpcUaRegistryEventSubscription.DiscoverEventTypesAsync(
                connection.Session, namespaceUris, connection.RegistryRoot, cancellationToken: cancellation.Token);
            await Assert.That(discovered.Count).IsEqualTo(2);
            await Assert.That(discovered[server.GroupCreatedEventType]).IsEqualTo("io.xregistry.group.created");
            await Assert.That(discovered.ContainsKey(server.ForeignGroupCreatedEventType)).IsFalse();
        }
        if (cancelStop)
        {
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                    await subscription.StopAsync(cancelled.Token));
                await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
            }
        }
        var nativeSubscription = connection.Session.Subscriptions.Single();
        var originalSubscriptionId = nativeSubscription.Id;
        server.ExpectSubscriptionDeletionToken(
            connection.Session.SaveSessionConfiguration().AuthenticationToken);
        await Assert.That(nativeSubscription.Created).IsTrue();
        await Assert.That(nativeSubscription.CurrentPublishingEnabled).IsTrue();
        var nativeMonitoredItem = nativeSubscription.MonitoredItems.Single();
        await Assert.That(nativeMonitoredItem.Status.Created).IsTrue();
        var received = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = 0;
        subscription.EventReceived += (_, args) =>
        {
            Interlocked.Increment(ref delivered);
            if (args.Value.Type == "io.xregistry.group.created")
            {
                received.TrySetResult(args.Value);
            }
        };
        subscription.NotificationFailed += (_, error) => received.TrySetException(error);
        var time = FixedEventTime;
        var engine = new RegistryEngine(new()
        {
            RegistryId = "opcuaevents",
            PublicRoot = new Uri(InProcessRegistryServer.EventSourceUrl),
            Model = RegistryModel.Compile(RegistryJson.Parse(
                """{"groups":{"teams":{"singular":"team","attributes":{"region":{"type":"string","required":true}},"resources":{}}}}""")),
            TimeProvider = new FixedTimeProvider(time),
        }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
        var caller = new RegistryOperationContext(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "integration-writer")], "test")));
        var result = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/g"))
        {
            Metadata = RegistryJson.Parse("""{"region":"east"}"""),
        }, caller);
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: request =>
            request.Type switch
            {
                "io.xregistry.registry.updated" => new(server.RegistryUpdatedEventType,
                    server.RegistryRootState.NodeId, "Registry", server.RegistryRootState),
                "io.xregistry.group.created" => new(server.GroupCreatedEventType,
                    server.GroupNode, "Group", server.RegistryRootState),
                _ => throw new InvalidOperationException($"Unexpected event type '{request.Type}'."),
            });
        await server.DeliverEventBatchesAsync(engine, caller, resolver);

        var notification = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);

        var groupEventId = resolver.Requests.Single(request =>
            request.Type == "io.xregistry.group.created").Id;
        await Assert.That(notification.Type).IsEqualTo("io.xregistry.group.created");
        await Assert.That(notification.EventType)
            .IsEqualTo(server.GroupCreatedEventType);
        await Assert.That(notification.Id).IsEqualTo(groupEventId);
        await Assert.That(notification.SourceNode).IsEqualTo(server.GroupNode);
        await Assert.That(notification.SourceName).IsEqualTo("Group");
        await Assert.That(notification.SourceUrl).IsEqualTo(InProcessRegistryServer.EventSourceUrl);
        await Assert.That(notification.Subject).IsEqualTo("/teams/g");
        await Assert.That(notification.Time).IsEqualTo(time);
        await Assert.That(notification.Epoch).IsEqualTo(0u);
        await Assert.That(notification.MetaEpoch).IsNull();
        await Assert.That(notification.Changed).IsNull();
        await Assert.That(notification.TxId).IsEqualTo(result.CorrelationId);
        if (deletionFailure == "cancel")
        {
            server.BlockSubscriptionDeletion();
            using var interrupted = new CancellationTokenSource();
            var stopping = subscription.StopAsync(interrupted.Token).AsTask();
            Task? joinedStop = null;
            try
            {
                await server.SubscriptionDeletionEntered.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
                joinedStop = subscription.StopAsync().AsTask();
                await interrupted.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(async () => await stopping);
            }
            finally
            {
                server.ReleaseSubscriptionDeletion();
            }
            var interruption = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await joinedStop!);
            await Assert.That(interruption!.CancellationToken).IsEqualTo(interrupted.Token);
            await Assert.That(interruption.InnerException is FederationException).IsTrue();
            var nativeFailure = (FederationException)interruption.InnerException!;
            await Assert.That(nativeFailure.InnerException is ServiceResultException).IsTrue();
            await Assert.That(((ServiceResultException)nativeFailure.InnerException!).StatusCode)
                .IsEqualTo(StatusCodes.BadRequestInterrupted);
            await Assert.That(nativeSubscription.Created).IsTrue();
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(1);
        }
        else if (failDeletion)
        {
            var remoteSubscriptionId = nativeSubscription.Id;
            var expectedStatus = deletionFailure == "interrupted-without-cancellation"
                ? StatusCodes.BadRequestInterrupted : StatusCodes.BadResourceUnavailable;
            server.FailNextSubscriptionDeletion(expectedStatus);
            var failure = await Assert.ThrowsAsync<FederationException>(
                async () => await subscription.StopAsync(cancellation.Token));
            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
            await Assert.That(failure.InnerException is ServiceResultException).IsTrue();
            await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode)
                .IsEqualTo(expectedStatus);
            await Assert.That(cancellation.IsCancellationRequested).IsFalse();
            await Assert.That(nativeSubscription.Created).IsTrue();
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(1);
            if (deletionFailure == "service")
            {
                var deliveredAfterFailure = new TaskCompletionSource<OpcUaRegistryEvent>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                subscription.EventReceived += (_, args) =>
                {
                    if (args.Value.Subject == "/teams/h")
                    {
                        deliveredAfterFailure.TrySetResult(args.Value);
                    }
                };
                _ = await engine.ExecuteAsync(new(RegistryAction.Replace, RegistryPath.Parse("/teams/h"))
                {
                    Metadata = RegistryJson.Parse("""{"region":"west"}"""),
                }, caller);
                await server.DeliverEventBatchesAsync(engine, caller, resolver);
                var later = await deliveredAfterFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
                await Assert.That(later.Subject).IsEqualTo("/teams/h");
            }
            if (deletionFailure == "repeated")
            {
                server.FailNextSubscriptionDeletion();
                var retryFailure = await Assert.ThrowsAsync<FederationException>(
                    async () => await subscription.StopAsync(cancellation.Token));
                await Assert.That(retryFailure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
                await Assert.That(retryFailure.InnerException is ServiceResultException).IsTrue();
                await Assert.That(((ServiceResultException)retryFailure.InnerException!).StatusCode)
                    .IsEqualTo(StatusCodes.BadResourceUnavailable);
                await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
                await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(2);
            }
            else if (deletionFailure == "already-absent")
            {
                var removed = await connection.Session.DeleteSubscriptionsAsync(
                    new RequestHeader(), [remoteSubscriptionId], cancellation.Token);
                await Assert.That(removed.Results.Count).IsEqualTo(1);
                await Assert.That(StatusCode.IsGood(removed.Results[0])).IsTrue();
                await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(2);
            }
        }
        if (concurrentStop)
        {
            server.BlockSubscriptionDeletion();
            var firstStop = subscription.StopAsync(cancellation.Token).AsTask();
            try
            {
                await server.SubscriptionDeletionEntered.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
                var secondStop = subscription.StopAsync(cancellation.Token).AsTask();
                var disposal = subscription.DisposeAsync().AsTask();
                try
                {
                    await Assert.That(firstStop.IsCompleted).IsFalse();
                    await Assert.That(secondStop.IsCompleted).IsFalse();
                    await Assert.That(disposal.IsCompleted).IsFalse();
                    using var waiting = new CancellationTokenSource();
                    var cancelledStop = subscription.StopAsync(waiting.Token).AsTask();
                    await waiting.CancelAsync();
                    await Assert.ThrowsAsync<OperationCanceledException>(async () => await cancelledStop);
                    await Assert.That(firstStop.IsCompleted).IsFalse();
                    await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
                }
                finally
                {
                    server.ReleaseSubscriptionDeletion();
                    await Task.WhenAll(firstStop, secondStop, disposal).WaitAsync(cancellation.Token);
                }
            }
            finally
            {
                server.ReleaseSubscriptionDeletion();
                await firstStop.WaitAsync(cancellation.Token);
            }
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(expectedDeletionRequests);
        }
        else
        {
            await subscription.StopAsync(cancellation.Token);
        }
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
        await Assert.That(nativeSubscription.Session).IsNull();
        await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(expectedDeletionRequests);
        await Assert.That(server.InspectedSubscriptionDeletion).IsTrue();
        await Assert.That(server.SubscriptionDeletionUsedExpectedToken).IsTrue();
        var absence = await connection.Session.DeleteSubscriptionsAsync(
            new RequestHeader(), [originalSubscriptionId], cancellation.Token);
        await Assert.That(absence.Results.Count).IsEqualTo(1);
        await Assert.That(absence.Results[0]).IsEqualTo(StatusCodes.BadSubscriptionIdInvalid);
        expectedDeletionRequests++;
        await subscription.StopAsync(cancellation.Token);
        await subscription.DisposeAsync();
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
        await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(expectedDeletionRequests);
        await Assert.That(Volatile.Read(ref delivered)).IsEqualTo(deletionFailure == "service" ? 4 : 2);
    }

    [Test]
    [Arguments("monitored-service", false)]
    [Arguments("monitored-service", true)]
    [Arguments("monitored-status", false)]
    [Arguments("monitored-status", true)]
    [Arguments("monitored-uncertain", false)]
    [Arguments("monitored-uncertain", true)]
    [Arguments("publishing-service", false)]
    [Arguments("publishing-service", true)]
    [Arguments("publishing-status", false)]
    [Arguments("publishing-status", true)]
    [Arguments("publishing-uncertain", false)]
    [Arguments("publishing-uncertain", true)]
    public async Task SubscriptionCreationReportsSetupAndCleanupFailures(string phase, bool failCleanup)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, cancellation.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;

        switch (phase)
        {
            case "monitored-service":
                server.FailNextMonitoredItemCreation();
                break;
            case "monitored-status":
                server.FailNextMonitoredItemStatus();
                break;
            case "monitored-uncertain":
                server.FailNextMonitoredItemStatus(StatusCodes.Uncertain);
                break;
            case "publishing-service":
                server.FailNextPublishingMode();
                break;
            case "publishing-status":
                server.FailNextPublishingModeStatus();
                break;
            case "publishing-uncertain":
                server.FailNextPublishingModeStatus(StatusCodes.Uncertain, 2);
                break;
            default:
                throw new InvalidOperationException($"Unexpected setup phase '{phase}'.");
        }
        if (failCleanup)
        {
            server.FailNextSubscriptionDeletion();
            var failure = await Assert.ThrowsAsync<AggregateException>(async () =>
                await OpcUaRegistryEventSubscription.CreateAsync(
                    connection, connection.RegistryRoot, cancellation.Token));
            await Assert.That(failure!.InnerExceptions.Count).IsEqualTo(2);
            await Assert.That(failure.InnerExceptions[0] is FederationException).IsTrue();
            await AssertSetupFailureAsync((FederationException)failure.InnerExceptions[0], phase);
            await Assert.That(failure.InnerExceptions[1] is FederationException).IsTrue();
            await Assert.That(((FederationException)failure.InnerExceptions[1]).Code)
                .IsEqualTo(FederationErrorCode.Unavailable);
            await Assert.That(server.SubscriptionIds.Count).IsEqualTo(1);
            await Assert.That(failure.Data["OpcUa.SubscriptionId"])
                .IsEqualTo(server.SubscriptionIds.Single());
            var pending = (OpcUaRegistryEventSubscription)failure.Data["OpcUa.PendingSubscription"]!;
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
            await pending.StopAsync(cancellation.Token);
            await Assert.That(server.SubscriptionIds.Count).IsEqualTo(0);
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
        }
        else
        {
            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
                await OpcUaRegistryEventSubscription.CreateAsync(
                    connection, connection.RegistryRoot, cancellation.Token));
            await AssertSetupFailureAsync(failure!, phase);
            await Assert.That(server.SubscriptionIds.Count).IsEqualTo(0);
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
        }
        await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(failCleanup ? 2 : 1);
    }

    private static async Task AssertSetupFailureAsync(FederationException failure, string phase)
    {
        var status = phase switch
        {
            "monitored-status" => StatusCodes.BadUserAccessDenied,
            "monitored-uncertain" or "publishing-uncertain" => StatusCodes.Uncertain,
            _ => StatusCodes.BadResourceUnavailable,
        };
        await Assert.That(failure.Code).IsEqualTo(
            phase == "monitored-status" ? FederationErrorCode.PolicyDenied : FederationErrorCode.Unavailable);
        await Assert.That(failure.InnerException is ServiceResultException).IsTrue();
        await Assert.That(((ServiceResultException)failure.InnerException!).StatusCode).IsEqualTo(status);
    }

    [Test]
    public async Task SubscriptionCreationConfirmsPublishingAfterAnUncertainResult()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        server.FailNextPublishingModeStatus(StatusCodes.Uncertain);

        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        await Assert.That(server.PublishingModeRequests).IsEqualTo(2);
        await Assert.That(connection.Session.Subscriptions.Single().CurrentPublishingEnabled).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RejectedRequiredEventFieldReportsDiagnosticsAndCleanup(bool failCleanup)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        server.SetMonitoredItemFilterResult(FilterResult(7, StatusCodes.BadUserAccessDenied));
        if (failCleanup)
        {
            server.FailNextSubscriptionDeletion();
        }

        FederationException failure;
        if (failCleanup)
        {
            var aggregate = await Assert.ThrowsAsync<AggregateException>(async () =>
                await OpcUaRegistryEventSubscription.CreateAsync(connection, connection.RegistryRoot, deadline.Token));
            failure = (FederationException)aggregate!.InnerExceptions[0];
            var cleanup = (FederationException)aggregate.InnerExceptions[1];
            await Assert.That(cleanup.Code).IsEqualTo(FederationErrorCode.Unavailable);
            await Assert.That(aggregate.Data["OpcUa.SubscriptionId"])
                .IsEqualTo(server.SubscriptionIds.Single());
            var pending = (OpcUaRegistryEventSubscription)aggregate.Data["OpcUa.PendingSubscription"]!;
            await pending.StopAsync(deadline.Token);
        }
        else
        {
            failure = (await Assert.ThrowsAsync<FederationException>(async () =>
                await OpcUaRegistryEventSubscription.CreateAsync(
                    connection, connection.RegistryRoot, deadline.Token)))!;
        }

        await Assert.That(failure.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(failure.Data["OpcUa.EventFilterField"]).IsEqualTo("Epoch");
        var native = (ServiceResultException)failure.InnerException!;
        await Assert.That(native.StatusCode.CodeBits).IsEqualTo(StatusCodes.BadUserAccessDenied.CodeBits);
        await Assert.That(native.Result.AdditionalInfo).IsEqualTo("filter-field-7");
        await Assert.That(server.SubscriptionIds.Count).IsEqualTo(0);
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(8, "MetaEpoch")]
    [Arguments(9, "Changed")]
    [Arguments(10, "TxId")]
    public async Task OptionalEventFieldRejectionIsExposedWithoutDiscardingEvents(int index, string field)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        server.SetMonitoredItemFilterResult(FilterResult(index, StatusCodes.BadNodeIdUnknown));

        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        await Assert.That(subscription.FilterIssues.Count).IsEqualTo(1);
        await Assert.That(subscription.FilterIssues[0].FieldName).IsEqualTo(field);
        await Assert.That(subscription.FilterIssues[0].FieldIndex).IsEqualTo(index);
        await Assert.That(subscription.FilterIssues[0].Result.StatusCode.CodeBits)
            .IsEqualTo(StatusCodes.BadNodeIdUnknown.CodeBits);
        await Assert.That(subscription.FilterIssues[0].Result.AdditionalInfo).IsEqualTo($"filter-field-{index}");

        var received = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.EventReceived += (_, args) => received.TrySetResult(args.Value);
        subscription.NotificationFailed += (_, error) => received.TrySetException(error);
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "optional-field", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: deadline.Token);
        var notification = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);

        await Assert.That(notification.Subject).IsEqualTo("/teams/g");
        await Assert.That(notification.Epoch).IsEqualTo(1u);
        await Assert.That(notification.MetaEpoch).IsNull();
        await Assert.That(notification.Changed).IsNull();
        await Assert.That(notification.TxId).IsEqualTo(EventCorrelationId);
    }

    [Test]
    [Arguments(5, "SourceUrl")]
    [Arguments(9, "Changed")]
    public async Task UnavailableEventFieldReportsItsNativeStatus(int index, string field)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = 0;
        subscription.NotificationFailed += (_, error) => failed.TrySetResult(error);
        subscription.EventReceived += (_, _) => Interlocked.Increment(ref delivered);
        server.MakeNextEventFieldUnavailable(index);

        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "unavailable-field", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: deadline.Token);
        var error = (FederationException)await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);

        await Assert.That(error.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
        await Assert.That(error.Data["OpcUa.EventField"]).IsEqualTo(field);
        await Assert.That(error.Data["OpcUa.EventFieldIndex"]).IsEqualTo(index);
        await Assert.That(((ServiceResultException)error.InnerException!).StatusCode)
            .IsEqualTo(StatusCodes.BadUserAccessDenied);
        await Assert.That(Volatile.Read(ref delivered)).IsEqualTo(0);
    }

    private static EventFilterResult FilterResult(int index, StatusCode status)
    {
        var statuses = Enumerable.Repeat(StatusCodes.Good, 11).ToArray();
        statuses[index] = status;
        return new EventFilterResult
        {
            SelectClauseResults = new ArrayOf<StatusCode>(statuses),
            SelectClauseDiagnosticInfos = new ArrayOf<DiagnosticInfo>(Enumerable.Range(0, 11)
                .Select(i => new DiagnosticInfo { AdditionalInfo = $"filter-field-{i}" }).ToArray()),
        };
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancelledMonitoredItemCreationRetainsCleanupFailure(bool failCleanup)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        using var cancellation = new CancellationTokenSource();
        server.BlockMonitoredItemCreation();
        if (failCleanup)
        {
            server.FailNextSubscriptionDeletion();
        }

        var creating = OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, cancellation.Token).AsTask();
        try
        {
            await server.MonitoredItemCreationEntered.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
            await cancellation.CancelAsync();
            var failure = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await creating.WaitAsync(deadline.Token));
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
            if (failCleanup)
            {
                var cleanup = (FederationException)failure.Data["OpcUa.SubscriptionCleanupFailure"]!;
                await Assert.That(cleanup.Code).IsEqualTo(FederationErrorCode.Unavailable);
                await Assert.That(((ServiceResultException)cleanup.InnerException!).StatusCode)
                    .IsEqualTo(StatusCodes.BadResourceUnavailable);
                await Assert.That(server.SubscriptionIds.Count).IsEqualTo(1);
                await Assert.That(failure.Data["OpcUa.SubscriptionId"])
                    .IsEqualTo(server.SubscriptionIds.Single());
                var pending = (OpcUaRegistryEventSubscription)failure.Data["OpcUa.PendingSubscription"]!;
                await pending.StopAsync(deadline.Token);
            }
            else
            {
                await Assert.That(failure.Data.Contains("OpcUa.SubscriptionCleanupFailure")).IsFalse();
            }
            await Assert.That(server.SubscriptionIds.Count).IsEqualTo(0);
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(failCleanup ? 2 : 1);
        }
        finally
        {
            server.ReleaseMonitoredItemCreation();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SubsequentPublishAcknowledgesTheDeliveredEventOnTheSelectedChannel(bool encrypted)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, requireEncryption: encrypted);
        await using var application = client.Application;
        await using var connection = client.Connection;
        server.RequestFastKeepAliveForNextSubscription();
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var id = connection.Session.Subscriptions.Single().Id;
        var monitored = server.EventMonitor;
        await Assert.That(monitored.SubscriptionId).IsEqualTo(id);
        await Assert.That(monitored.Node).IsEqualTo(connection.RegistryRoot);
        await Assert.That(monitored.Attribute).IsEqualTo(Attributes.EventNotifier);
        await Assert.That(monitored.Mode).IsEqualTo(MonitoringMode.Reporting);
        await Assert.That(monitored.HasEventFilter).IsTrue();
        var received = new TaskCompletionSource<OpcUaRegistryEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.EventReceived += (_, args) => received.TrySetResult(args.Value);
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "acknowledge", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: deadline.Token);
        var notification = await received.Task.WaitAsync(deadline.Token);
        await Assert.That(notification.Id).IsEqualTo(EncodedEventId("acknowledge"));
        var (acknowledgement, status) = await server.EventAcknowledged.WaitAsync(deadline.Token);
        await Assert.That(acknowledgement.SubscriptionId).IsEqualTo(id);
        await Assert.That(acknowledgement.SequenceNumber).IsGreaterThan(0u);
        await Assert.That(status).IsEqualTo(StatusCodes.Good);
        await Assert.That(server.HistoryReadRequests).IsZero();
        await Assert.That(connection.Session.Endpoint.SecurityMode)
            .IsEqualTo(encrypted ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None);
    }

    [Test]
    public async Task LatePublishResponseDoesNotDeleteAStoppedSubscriptionAgain()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        var deleteSubscriptionsOnClose = connection.Session.DeleteSubscriptionsOnClose;
        await Assert.That(connection.Session.TryGetSubscriptionManager(out _)).IsTrue();
        await using var stopped = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var stoppedId = connection.Session.Subscriptions.Single().Id;
        await using var remaining = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remaining.EventReceived += (_, _) => received.TrySetResult();
        server.BlockPublishResponse(stoppedId);
        try
        {
            var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
                new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
            await server.CaptureEventsAsync(
                Batch(Event("io.xregistry.group.created", "late-publish", "/teams/g", Data(epoch: 1u))),
                resolver, cancellationToken: deadline.Token);
            await Task.WhenAll(server.PublishResponseEntered, received.Task).WaitAsync(deadline.Token);

            await stopped.StopAsync(deadline.Token);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(1);
            server.WatchUnexpectedDeletion(stoppedId);
            var ignored = connection.IgnoredEventSubscriptionPublishResponses;
            server.ReleasePublishResponse();
            await WaitForIgnoredEventSubscriptionResponseAsync(connection, server, ignored, deadline.Token);

            await Assert.That(server.UnexpectedDeletionEntered.IsCompleted).IsFalse();
            await Assert.That(connection.IgnoredEventSubscriptionPublishResponses).IsEqualTo(ignored + 1);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(1);
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
            await Assert.That(connection.Session.DeleteSubscriptionsOnClose).IsEqualTo(deleteSubscriptionsOnClose);
            await Assert.That(connection.Session.TryGetSubscriptionManager(out _)).IsTrue();
        }
        finally
        {
            server.ReleasePublishResponse();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReusedEventSubscriptionIdIsRejectedWhileAnOldPublishIsInFlight(bool fastKeepAlives)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        await using var stopped = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var stoppedId = connection.Session.Subscriptions.Single().Id;
        await using var remaining = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        remaining.EventReceived += (_, _) => received.TrySetResult();
        server.BlockPublishResponse(stoppedId);
        OpcUaRegistryEventSubscription? unexpected = null;
        try
        {
            var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
                new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
            await server.CaptureEventsAsync(
                Batch(Event("io.xregistry.group.created", "reused-id", "/teams/g", Data(epoch: 1u))),
                resolver, cancellationToken: deadline.Token);
            await Task.WhenAll(server.PublishResponseEntered, received.Task).WaitAsync(deadline.Token);
            server.BlockKeepAliveResponses(stoppedId);
            await stopped.StopAsync(deadline.Token);
            server.ReuseNextSubscriptionId(stoppedId);
            if (fastKeepAlives)
            {
                server.RequestFastKeepAliveForNextSubscription();
            }

            var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            {
                unexpected = await OpcUaRegistryEventSubscription.CreateAsync(
                    connection, connection.RegistryRoot, deadline.Token);
            });

            await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
            await Assert.That(failure.Data["OpcUa.SubscriptionId"]).IsEqualTo(stoppedId);
            await Assert.That(failure.Data["OpcUa.SubscriptionIdReused"] is true).IsTrue();
            await Assert.That(failure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] is true).IsTrue();
            await Assert.That(server.HasSubscription(stoppedId)).IsTrue();
            await Assert.That(server.SubscriptionIds.Count).IsEqualTo(2);
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(1);

            server.WatchUnexpectedDeletion(stoppedId);
            if (fastKeepAlives)
            {
                await server.KeepAliveResponseEntered.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
            }
            var ignored = connection.IgnoredEventSubscriptionPublishResponses;
            server.ReleasePublishResponse();
            await WaitForIgnoredEventSubscriptionResponseAsync(connection, server, ignored, deadline.Token);
            await Assert.That(connection.IgnoredEventSubscriptionPublishResponses).IsEqualTo(ignored + 1);
            server.ReleaseKeepAliveResponses();
            if (fastKeepAlives)
            {
                await WaitForIgnoredEventSubscriptionResponseAsync(connection, server, ignored + 1, deadline.Token);
                await Assert.That(connection.IgnoredEventSubscriptionPublishResponses)
                    .IsGreaterThanOrEqualTo(ignored + 2);
            }
            await Assert.That(server.UnexpectedDeletionEntered.IsCompleted).IsFalse();
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(1);
            await Assert.That(server.HasSubscription(stoppedId)).IsTrue();
            var cleanup = await connection.Session.DeleteSubscriptionsAsync(
                new RequestHeader(), [stoppedId], deadline.Token);
            await Assert.That(StatusCode.IsGood(cleanup.Results[0])).IsTrue();
        }
        finally
        {
            if (unexpected is not null)
            {
                await unexpected.StopAsync(deadline.Token);
            }
            server.ReleasePublishResponse();
            server.ReleaseKeepAliveResponses();
        }
    }

    [Test]
    public async Task ReusedResponseIdDoesNotDeleteAnActiveSubscription()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        await using var existing = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var existingId = connection.Session.Subscriptions.Single().Id;
        server.WatchUnexpectedDeletion(existingId);
        server.OverrideNextCreatedSubscriptionId(existingId);

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.CreateAsync(connection, connection.RegistryRoot, deadline.Token));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        await Assert.That(server.HasSubscription(existingId)).IsTrue();
        await Assert.That(server.UnexpectedDeletionEntered.IsCompleted).IsFalse();
        await Assert.That(failure.Data["OpcUa.SubscriptionId"]).IsEqualTo(existingId);
        await Assert.That(failure.Data["OpcUa.SubscriptionIdReused"] is true).IsTrue();
        await Assert.That(failure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] is true).IsTrue();
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);

        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        existing.EventReceived += (_, _) => received.TrySetResult();
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "existing-active", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: deadline.Token);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
        await Assert.That(server.HasSubscription(existingId)).IsTrue();
        await Assert.That(server.UnexpectedDeletionEntered.IsCompleted).IsFalse();
    }

    [Test]
    public async Task RememberedEventSubscriptionIdIsGuardedAfterSessionReplacement()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        await using var stopped = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var stoppedId = connection.Session.Subscriptions.Single().Id;
        await stopped.StopAsync(deadline.Token);
        var retained = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        var nativeSubscription = connection.Session.Subscriptions.Single();
        var originalId = nativeSubscription.Id;
        var originalSession = connection.Session.SessionId;
        connection.Session.TransferSubscriptionsOnReconnect = false;
        await server.InvalidateSessionAsync(originalSession, deadline.Token);
        await connection.Session.ReconnectAsync(null, null, deadline.Token);
        while (connection.Session.SessionId == originalSession || !nativeSubscription.Created ||
            nativeSubscription.Id == originalId || !nativeSubscription.MonitoredItems.Single().Status.Created)
        {
            await Task.Delay(25, deadline.Token);
        }

        server.WatchUnexpectedDeletion(stoppedId);
        server.OverrideNextEventSubscriptionId(stoppedId);
        var ignored = connection.IgnoredEventSubscriptionPublishResponses;
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "replacement-guard", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: deadline.Token);
        await WaitForIgnoredEventSubscriptionResponseAsync(connection, server, ignored, deadline.Token);

        await Assert.That(connection.IgnoredEventSubscriptionPublishResponses).IsEqualTo(ignored + 1);
        await Assert.That(server.UnexpectedDeletionEntered.IsCompleted).IsFalse();
        await Assert.That(connection.Session.TryGetSubscriptionManager(out _)).IsTrue();
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await retained.StopAsync(deadline.Token));
        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.Unavailable);
    }

    private static async Task WaitForIgnoredEventSubscriptionResponseAsync(
        OpcUaSessionConnection connection, InProcessRegistryServer server, long previous,
        CancellationToken cancellationToken)
    {
        using var responseDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        responseDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (connection.IgnoredEventSubscriptionPublishResponses == previous)
        {
            await Assert.That(server.UnexpectedDeletionEntered.IsCompleted).IsFalse();
            await Task.Delay(20, responseDeadline.Token);
        }
    }

    [Test]
    public async Task UnknownPublishSubscriptionStillUsesSdkOrphanCleanup()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        await using var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        const uint unknownId = uint.MaxValue;
        server.WatchUnexpectedDeletion(unknownId);
        server.OverrideNextEventSubscriptionId(unknownId);

        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "unknown-subscription", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: deadline.Token);
        await server.UnexpectedDeletionEntered.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);

        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
        await Assert.That(connection.Session.TryGetSubscriptionManager(out _)).IsTrue();
    }

    [Test]
    public async Task EventSubscriptionIdLimitRejectsCreationBeforeAnotherRemoteSubscription()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token, maxRememberedIds: 1);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token);
        await subscription.StopAsync(deadline.Token);
        var creationRequests = server.SubscriptionCreationRequests;

        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await OpcUaRegistryEventSubscription.CreateAsync(connection, connection.RegistryRoot, deadline.Token));

        await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.LimitExceeded);
        await Assert.That(server.SubscriptionCreationRequests).IsEqualTo(creationRequests);
        await Assert.That(server.SubscriptionIds.Count).IsEqualTo(0);
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
    }

    [Test]
    public async Task CancelledSubscriptionCreationReportsUnknownRemoteOutcome()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        using var cancellation = new CancellationTokenSource();
        server.BlockSubscriptionCreationResponse();

        var creating = OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, cancellation.Token).AsTask();
        try
        {
            await server.SubscriptionCreationEntered.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
            await Assert.That(server.SubscriptionIds.Count).IsEqualTo(1);
            await cancellation.CancelAsync();
            var failure = await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await creating.WaitAsync(deadline.Token));
            await Assert.That(failure!.CancellationToken).IsEqualTo(cancellation.Token);
            await Assert.That(failure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] is true).IsTrue();
            await Assert.That(failure.Data.Contains("OpcUa.SubscriptionId")).IsFalse();
            await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(0);
            await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(0);
        }
        finally
        {
            server.ReleaseSubscriptionCreationResponse();
        }
        var cleanup = await connection.Session.DeleteSubscriptionsAsync(
            new RequestHeader(), [server.SubscriptionIds.Single()], deadline.Token);
        await Assert.That(StatusCode.IsGood(cleanup.Results[0])).IsTrue();
        await Assert.That(server.SubscriptionIds.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SubscriptionCreationReportsUnknownOutcomeAfterSessionReplacement()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var client = await OpenEventClientAsync(server, deadline.Token);
        await using var clientApplication = client.Application;
        await using var connection = client.Connection;
        connection.Session.TransferSubscriptionsOnReconnect = false;
        var originalSession = connection.Session.SessionId;
        server.ExpectSubscriptionDeletionToken(
            connection.Session.SaveSessionConfiguration().AuthenticationToken);
        server.BlockSubscriptionCreationResponse();

        var creating = OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, deadline.Token).AsTask();
        Task? reconnect = null;
        try
        {
            await server.SubscriptionCreationEntered.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
            var originalSubscription = server.SubscriptionIds.Single();
            server.BlockSessionActivation();
            reconnect = connection.Session.ReconnectAsync(null, null, deadline.Token);
            await server.SessionActivationEntered.WaitAsync(TimeSpan.FromSeconds(5), deadline.Token);
            await server.InvalidateSessionAsync(originalSession, deadline.Token);
            server.ReleaseSessionActivation();
            await reconnect.WaitAsync(deadline.Token);
            await Assert.That(connection.Session.SessionId).IsNotEqualTo(originalSession);

            server.ReleaseSubscriptionCreationResponse();
            var failure = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await creating.WaitAsync(deadline.Token));
            await Assert.That(failure!.StatusCode).IsEqualTo(StatusCodes.BadSecureChannelClosed);
            await Assert.That(failure.Data["OpcUa.SubscriptionCreationOutcomeUnknown"] is true).IsTrue();
            await Assert.That(failure.Data.Contains("OpcUa.SubscriptionId")).IsFalse();
            await Assert.That(server.HasSubscription(originalSubscription)).IsTrue();
            await Assert.That(server.InspectedSubscriptionDeletion).IsFalse();
        }
        finally
        {
            server.ReleaseSessionActivation();
            server.ReleaseSubscriptionCreationResponse();
            if (reconnect is not null)
            {
                await reconnect.WaitAsync(deadline.Token);
            }
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EncryptedUsernameSessionDeploysExactBytesAndThenConverges(bool abandonCommitCall)
    {
        var fixture = Directory.CreateTempSubdirectory("xregistry-opcua-deployment-live-");
        var password = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"));
        var otherPassword = Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N"));
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            var group = RegistryPath.Parse("/teams/team-a");
            var source = RegistryPath.Parse("/teams/origin/schemas/new/versions/1");
            var target = RegistryPath.Parse("/teams/team-a/schemas/new/versions/1");
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "native-test"));
            var otherCaller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "other")], "native-test"));
            var context = new RegistryOperationContext(caller);
            var engine = new RegistryEngine(new()
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"teams":{"singular":"team","resources":{"schemas":{"singular":"schema"}}}}}"""))
            }, new InMemoryRegistryPersistence(), new PermitAllPolicy());
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, context, token);
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "opcua-deploy/1:test",
                StagingDirectory = fixture.CreateSubdirectory("staging").FullName,
                MaxChunkBytes = 2
            });
            var grant = await receiver.ProvisionGrantAsync(new("deployer", group, "schemas", ["new", "probe"], ["name"])
            { AllowReplace = true }, token);
            await receiver.ProvisionGrantAsync(new("other", group, "schemas", ["other"], ["name"]), token);
            var resultBudget = """{"error":{"code":"limit_exceeded"}}"""u8.Length;
            var dispatches = 0;
            var handler = new OpcUaDeploymentMethodHandler(receiver, (identity, _) =>
            {
                Interlocked.Increment(ref dispatches);
                return ValueTask.FromResult(identity.DisplayName switch
                {
                    "deployer" => new OpcUaDeploymentPrincipal("deployer", caller),
                    "other" => new OpcUaDeploymentPrincipal("other", otherCaller),
                    _ => null
                });
            }, 4096, _ => Volatile.Read(ref resultBudget));
            var commitReply = new DeploymentCommitReplyGate(abandonCommitCall);
            await using var server = await InProcessRegistryServer.StartAsync(deployment: new(handler, password, otherPassword, commitReply));
            var (application, connection) = await OpenEventClientAsync(server, token,
                deploymentIdentity: new UserIdentity("deployer", password));
            await using var clientApplication = application;
            await using var ownedConnection = connection;
            var journal = fixture.CreateSubdirectory("journal").FullName;
            var unexpectedApplication = await Assert.That(() =>
            {
                using var unexpected = new OpcUaDeploymentSender(connection, server.ApplicationUri + ":other",
                    journal, grant.Generation, static (_, _, _) => false);
            }).Throws<FederationException>();
            await Assert.That(unexpectedApplication!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            await Assert.That(commitReply.CommitCalls).IsEqualTo(0);
            var deploymentIndex = checked((ushort)connection.Session.NamespaceUris.GetIndex(OpcUaDeploymentAddressSpace.NamespaceUri));
            var missing = await connection.Session.CallAsync(new RequestHeader(),
                [new CallMethodRequest
                {
                    ObjectId = new NodeId("Registry.Deployment", deploymentIndex),
                    MethodId = new NodeId("Registry.Deployment.Append", deploymentIndex),
                    InputArguments = [new Variant("stage"), new Variant(0UL)]
                }], token);
            await Assert.That(missing.ResponseHeader.ServiceResult).IsEqualTo(StatusCodes.Good);
            await Assert.That(missing.Results.Count).IsEqualTo(1);
            await Assert.That(missing.Results[0].StatusCode).IsEqualTo(StatusCodes.BadArgumentsMissing);
            await Assert.That(missing.Results[0].OutputArguments.Count).IsEqualTo(0);
            await Assert.That(Volatile.Read(ref dispatches)).IsEqualTo(0);
            await Assert.That(await Call(connection, new DeploymentRequest.Limits()))
                .IsEqualTo(new HttpsDeploymentReply.Error("limit_exceeded", null, null, null));
            await Assert.That(Volatile.Read(ref dispatches)).IsEqualTo(1);
            Volatile.Write(ref resultBudget, 4096);
            using var sender = CreateSender(connection);
            byte[] expected = [0xff, 0x00, 0x0d, 0x0a, 0xfb];
            var descriptor = new DeploymentDescriptor((ulong)expected.Length,
                "sha256:" + Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant(), "application/octet-stream");
            if (abandonCommitCall)
            {
                var probe = RegistryPath.Parse("/teams/team-a/schemas/probe/versions/1");
                var staged = await Call(connection, new DeploymentRequest.Begin(probe, DeploymentMode.Create, descriptor));
                await Assert.That(staged is HttpsDeploymentReply.Stage).IsTrue();
                var stageId = ((HttpsDeploymentReply.Stage)staged).Id;
                var other = await OpenEventClientAsync(server, token,
                    deploymentIdentity: new UserIdentity("other", otherPassword));
                await using var otherApplication = other.Application;
                await using var otherConnection = other.Connection;
                await Assert.That(otherConnection.Session.SessionId).IsNotEqualTo(connection.Session.SessionId);
                await Assert.That(await Call(otherConnection, new DeploymentRequest.Limits()) is HttpsDeploymentReply.Limits).IsTrue();
                await Assert.That(await Call(otherConnection, new DeploymentRequest.InspectStage(probe, stageId))
                    is HttpsDeploymentReply.Error { Code: "policy_denied" }).IsTrue();
                await Assert.That(await Call(otherConnection, new DeploymentRequest.Abort(probe, stageId))
                    is HttpsDeploymentReply.Error { Code: "policy_denied" }).IsTrue();
                var owner = await OpenEventClientAsync(server, token,
                    deploymentIdentity: new UserIdentity("deployer", password));
                await using var ownerApplication = owner.Application;
                await using var ownerConnection = owner.Connection;
                await Assert.That(ownerConnection.Session.SessionId).IsNotEqualTo(connection.Session.SessionId);
                await Assert.That(await Call(ownerConnection, new DeploymentRequest.InspectStage(probe, stageId))
                    is HttpsDeploymentReply.Stage { NextOffset: 0 }).IsTrue();
                await Assert.That(await Call(ownerConnection, new DeploymentRequest.Append(stageId, 0, expected.AsMemory(0, 2)))
                    is HttpsDeploymentReply.Progress { NextOffset: 2 }).IsTrue();
                await Assert.That(await Call(connection, new DeploymentRequest.InspectStage(probe, stageId))
                    is HttpsDeploymentReply.Stage { NextOffset: 2 }).IsTrue();
                await Assert.That(await Call(ownerConnection, new DeploymentRequest.Abort(probe, stageId))
                    is HttpsDeploymentReply.Aborted { Removed: true }).IsTrue();
            }
            var mapping = HttpsDeploymentMapping.FromCapturedVersion("test", source, target,
                new Dictionary<string, JsonElement> { ["name"] = RegistryJson.Parse("\"native-write\"").RootElement }, descriptor,
                _ => ValueTask.FromResult<Stream>(new MemoryStream(expected, writable: false)), _ => ValueTask.FromResult(true),
                continuityVerified: true, independentlyNew: true);

            HttpsDeploymentBatchResult report;
            if (abandonCommitCall)
            {
                using var callLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
                var pending = sender.RunAsync([mapping], callLifetime.Token).AsTask();
                try
                {
                    await commitReply.Entered.Task.WaitAsync(token);
                    var published = await engine.ExecuteAsync(new(RegistryAction.Read, target), context, token);
                    await Assert.That(published.Document).IsNotNull();
                    await callLifetime.CancelAsync();
                    report = await pending.WaitAsync(token);
                }
                finally
                {
                    commitReply.Release.TrySetResult();
                    await callLifetime.CancelAsync();
                }
            }
            else
            {
                report = await sender.RunAsync([mapping], token);
            }
            await Assert.That(report.LimitsRejectionCode).IsNull();
            var written = report.Items.Single();
            await Assert.That(written.Status).IsEqualTo(abandonCommitCall
                    ? HttpsDeploymentSyncStatus.Unresolved : HttpsDeploymentSyncStatus.Written)
                .Because(written.Failure?.Message ?? written.RejectionCode ?? "No commit result");
            if (abandonCommitCall)
            {
                await Assert.That(written.Write).IsNull();
                await Assert.That(written.Failure is DeploymentCommitIndeterminateException
                { InnerException: NativeDeploymentCommitUnknownException }).IsTrue();
            }
            else
            {
                await Assert.That(written.Write?.Document).IsEqualTo(descriptor);
            }
            var stored = await engine.ExecuteAsync(new(RegistryAction.Read, target), context, token);
            await using var document = stored.Document!.OpenRead();
            using var buffer = new MemoryStream();
            await document.CopyToAsync(buffer, token);
            await Assert.That(buffer.ToArray().SequenceEqual(expected)).IsTrue();
            await Assert.That(stored.ContentType).IsEqualTo("application/octet-stream");
            if (abandonCommitCall)
            {
                sender.Dispose();
                var reopened = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
                await using var reopenedApplication = reopened.Application;
                await using var reopenedConnection = reopened.Connection;
                await Assert.That(reopenedConnection.Session.SessionId).IsNotEqualTo(connection.Session.SessionId);
                using var recoveringSender = CreateSender(reopenedConnection);
                await VerifyConvergence(recoveringSender);
            }
            else
            {
                await VerifyConvergence(sender);
            }

            OpcUaDeploymentSender CreateSender(OpcUaSessionConnection session) => new(session, server.ApplicationUri,
                journal, grant.Generation, static (_, left, right) => left.GetRawText() == right.GetRawText());

            ValueTask<HttpsDeploymentReply> Call(OpcUaSessionConnection session, DeploymentRequest request) =>
                session.Adapter.CallDeploymentAsync(session.RegistryRoot, session.VerifiedSessionId, server.ApplicationUri,
                    request, new(), 2, null, null, token);

            async Task VerifyConvergence(OpcUaDeploymentSender activeSender)
            {
                var converged = (await activeSender.RunAsync([mapping], token)).Items.Single();
                await Assert.That(converged.Status).IsEqualTo(HttpsDeploymentSyncStatus.Converged);
                await Assert.That(converged.Write).IsNull();
                await Assert.That(commitReply.CommitCalls).IsEqualTo(1);
                await Assert.That(await receiver.RevokeGrantAsync(grant, token)).IsTrue();
                var denied = await activeSender.RunAsync([mapping], token);
                await Assert.That(denied.LimitsRejectionCode).IsEqualTo("policy_denied");
                await Assert.That(denied.Items).IsEmpty();
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
            CryptographicOperations.ZeroMemory(otherPassword);
            fixture.Delete(recursive: true);
        }
    }

    [Test]
    public async Task MatchingCatalogApplicationUriDoesNotTrustAnUnknownServerCertificate()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rejected = new TaskCompletionSource<StatusCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            var client = await OpenEventClientAsync(server, deadline.Token, requireEncryption: true,
                onRejected: status =>
                {
                    rejected.TrySetResult(status);
                    // ManagedSession retries failed connections until cancelled.
                    deadline.Cancel();
                });
            await using var application = client.Application;
            await using var connection = client.Connection;
        });
        await Assert.That(rejected.Task.IsCompletedSuccessfully).IsTrue();
        await Assert.That((await rejected.Task).CodeBits).IsEqualTo(StatusCodes.BadCertificateUntrusted.CodeBits);
    }

    [Test]
    public async Task MixedNativeWritesReportIndependentOutcomes()
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var client = await OpenEventClientAsync(server, token, requireEncryption: true);
        await using var application = client.Application;
        await using var connection = client.Connection;
        var result = await connection.Session.WriteAsync(new RequestHeader(),
        [
            new WriteValue { NodeId = server.GroupNode, AttributeId = Attributes.Value, Value = new DataValue(new Variant("invalid")) },
            new WriteValue { NodeId = server.WriteProbe, AttributeId = Attributes.Value, Value = new DataValue(new Variant("accepted")) }
        ], token);
        await Assert.That(result.ResponseHeader.ServiceResult).IsEqualTo(StatusCodes.Good);
        await Assert.That(result.Results.Count).IsEqualTo(2);
        await Assert.That(StatusCode.IsBad(result.Results[0])).IsTrue();
        await Assert.That(result.Results[1]).IsEqualTo(StatusCodes.Good);
        await Assert.That(await connection.Adapter.ReadStringAsync(server.WriteProbe, token)).IsEqualTo("accepted");
    }

    [Test]
    public async Task EncryptedGroupDeleteChecksTheGuardInsideTheCoreCommit()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
        var context = new RegistryOperationContext(caller);
        var store = new InMemoryRegistryPersistence();
        var engine = new RegistryEngine(new()
        {
            RegistryId = "registry",
            PublicRoot = new("https://registry.example.test"),
            Model = RegistryModel.Compile(RegistryJson.Parse("""{"groups":{"teams":{"singular":"team"}}}"""))
        }, store, new PermitAllPolicy());
        var path = RegistryPath.Parse("/teams/team-a");
        await engine.ExecuteAsync(new(RegistryAction.Replace, path) { Metadata = RegistryJson.Parse("{}") }, context, token);
        ValueTask<ClaimsPrincipal?> Resolve(IUserIdentity identity, CancellationToken _) =>
            ValueTask.FromResult(identity.DisplayName == "deployer" ? caller : null);
        var handler = new OpcUaEntityMethodHandler(engine, Resolve);
        var metadata = new OpcUaMetadataWriter(engine, Resolve);
        var password = RandomNumberGenerator.GetBytes(24);
        await using var server = await InProcessRegistryServer.StartAsync(deployment:
            new(null, password, RandomNumberGenerator.GetBytes(24), new(false), handler, metadata));
        var client = await OpenEventClientAsync(server, token, deploymentIdentity: new UserIdentity("deployer", password));
        await using var application = client.Application;
        await using var connection = client.Connection;
        var writer = new OpcUaRegistryWriter(connection.Reader);
        static JsonElement Decode(Variant output) => output.TryGetValue(out ByteString bytes)
            ? RegistryJson.Parse(bytes.Span).RootElement
            : throw new InvalidOperationException("The domain result must be a ByteString.");
        async Task<string> ReplaceTeam(uint expected)
        {
            var result = await writer.CallStructuredMutationAsync(server.GroupNode, "ReplaceTeam",
                [new Variant(expected), new Variant("changed")], static output =>
                {
                    var record = Decode(output);
                    return ((StatusCode)record.GetProperty("status").GetUInt32(),
                        record.GetProperty("issues").EnumerateArray().Select(static item => (StatusCode)item.GetUInt32()).ToArray());
                }, token);
            return Decode(result).GetProperty("transaction").GetString()!;
        }
        using var initial = await store.ReadSnapshotAsync(token);
        var failed = await Assert.ThrowsAsync<FederationException>(() => ReplaceTeam(2));
        await Assert.That(failed!.Data["OpcUa.ResultStatusCode"]).IsEqualTo(StatusCodes.BadInvalidState);
        await Assert.That(((StatusCode[])failed.Data["OpcUa.Issues"]!).Single()).IsEqualTo(StatusCodes.BadInvalidState);
        using var unchanged = await store.ReadSnapshotAsync(token);
        await Assert.That(unchanged.Generation).IsEqualTo(initial.Generation);
        var transaction = await ReplaceTeam(0);
        await Assert.That(string.IsNullOrEmpty(transaction)).IsFalse();
        var committed = (await engine.ReadEventBatchesAsync(context, cancellationToken: token))
            .Single(batch => batch.CorrelationId == transaction);
        var native = await server.CaptureEventsAsync(committed, new TestEventRouteResolver(server.RegistryRootState),
            cancellationToken: token);
        await Assert.That(native.Count).IsGreaterThan(0);
        foreach (var item in native)
        {
            await Assert.That(server.ReadEventField(item, "TxId")).IsEqualTo(transaction);
        }
        var team = await engine.ExecuteAsync(new(RegistryAction.Read, path), context, token);
        await Assert.That(team.Metadata!.RootElement.GetProperty("name").GetString()).IsEqualTo("changed");
        await writer.AddAttributeAsync(server.LabelsNode, "site", "", 1, token);
        var labelled = await engine.ExecuteAsync(new(RegistryAction.Read, path), context, token);
        await Assert.That(labelled.Metadata!.RootElement.GetProperty("labels").GetProperty("site").GetString()).IsEqualTo("");
        var stale = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.RemoveAttributeAsync(server.LabelsNode, "site", 1, token));
        await Assert.That(((ServiceResultException)stale!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadInvalidState);
        await writer.RemoveAttributeAsync(server.LabelsNode, "site", 2, token);
        using var before = await store.ReadSnapshotAsync(token);
        var failure = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.DeleteAsync(server.GroupNode, 2, token));
        await Assert.That(((ServiceResultException)failure!.InnerException!).StatusCode).IsEqualTo(StatusCodes.BadInvalidState);
        using var rejected = await store.ReadSnapshotAsync(token);
        await Assert.That(rejected.Generation).IsEqualTo(before.Generation);
        await writer.DeleteAsync(server.GroupNode, 3, token);
        using var after = await store.ReadSnapshotAsync(token);
        await Assert.That(after.Generation).IsEqualTo(before.Generation + 1);
        await Assert.That(after.Find(path.ToXid())).IsNull();
        var batches = await engine.ReadEventBatchesAsync(context, cancellationToken: token);
        await Assert.That(batches.SelectMany(batch => batch.Events.RootElement.EnumerateArray())
            .Count(item => item.GetProperty("type").GetString() == "io.xregistry.group.deleted")).IsEqualTo(1);
    }

    private static async ValueTask<(ApplicationInstance Application, OpcUaSessionConnection Connection)>
        OpenEventClientAsync(InProcessRegistryServer server, CancellationToken cancellationToken,
            int maxRememberedIds = OpcUaSessionConnection.DefaultMaxRememberedEventSubscriptionIds,
            Func<OpcUaPropertyMappingContext, bool>? wildcardPropertyMapping = null,
            Func<OpcUaPropertyMappingContext, bool>? bindingNameDomainMapping = null,
            Func<OpcUaResourceUrlContext, OpcUaResourceUrlMapping?>? resourceUrlMapping = null,
            IUserIdentity? deploymentIdentity = null, bool requireEncryption = false, string? modelSourceProperty = null,
            Action<StatusCode>? onRejected = null, Func<NodeId, string, NodeId?>? collectionReference = null,
            Func<NodeId, RegistryJson?>? resolvedModelSource = null)
    {
        var telemetry = DefaultTelemetry.Create(static _ => { });
        var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = "XRegistry OPC UA Integration Client",
            ApplicationType = ApplicationType.Client,
        };
        try
        {
            var pki = onRejected is null ? server.PkiRoot : Path.Combine(server.PkiRoot, "isolated-client");
            var certificates = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                "CN=XRegistry OPC UA Integration Client, O=xregistry-dotnet, DC=localhost",
                CertificateStoreType.Directory,
                pki);
            var configuration = await application
                .Build("urn:xregistry:opcua:integration:client", "uri:xregistry.org:opcua:integration:client")
                .AsClient()
                .AddSecurityConfiguration(certificates, pki)
                .SetAutoAcceptUntrustedCertificates(onRejected is null)
                .CreateAsync(cancellationToken);
            if (!await application.CheckApplicationInstanceCertificatesAsync(true, ct: cancellationToken))
            {
                throw new InvalidOperationException("The integration client certificate is invalid.");
            }
            if (onRejected is not null)
            {
                configuration.CertificateManager!.AcceptError = (_, error) =>
                {
                    onRejected(error.StatusCode);
                    return false;
                };
            }
            var target = CreateTarget(server.Endpoint, onRejected is null ? null : server.ApplicationUri,
                cancellationToken);
            var connection = await OpcUaSessionConnection.OpenAsync(
                target, configuration, telemetry, deploymentIdentity ?? new UserIdentity(), server.RegistryType,
                endpoint => deploymentIdentity is not null || requireEncryption
                    ? endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                        endpoint.SecurityPolicyUri == SecurityPolicies.Basic256Sha256
                    : endpoint.SecurityMode == MessageSecurityMode.None && endpoint.SecurityPolicyUri == SecurityPolicies.None,
                static profile => profile == Profiles.UaTcpTransport,
                static version => version == "1.0", maxRememberedIds, resourceUrlMapping, wildcardPropertyMapping,
                bindingNameDomainMapping, modelSourceProperty, collectionReference, resolvedModelSource,
                cancellationToken);
            return (application, connection);
        }
        catch
        {
            await application.DisposeAsync();
            throw;
        }
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RecreatedSubscriptionDoesNotHideAnUnconfirmedOriginal(
        bool failFirstDeletion, bool retryDuringReconnect)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var telemetry = DefaultTelemetry.Create(static _ => { });
        await using var clientApplication = new ApplicationInstance(telemetry)
        {
            ApplicationName = "XRegistry OPC UA Integration Client",
            ApplicationType = ApplicationType.Client,
        };
        var clientCertificates = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
            "CN=XRegistry OPC UA Integration Client, O=xregistry-dotnet, DC=localhost",
            CertificateStoreType.Directory,
            server.PkiRoot);
        var clientConfiguration = await clientApplication
            .Build("urn:xregistry:opcua:integration:client", "uri:xregistry.org:opcua:integration:client")
            .AsClient()
            .AddSecurityConfiguration(clientCertificates, server.PkiRoot)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync();
        if (!await clientApplication.CheckApplicationInstanceCertificatesAsync(true))
        {
            throw new InvalidOperationException("The integration client certificate is invalid.");
        }
        var target = CreateTarget(server.Endpoint);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var connection = await OpcUaSessionConnection.OpenAsync(
            target, clientConfiguration, telemetry, new UserIdentity(), server.RegistryType,
            static endpoint => endpoint.SecurityMode == MessageSecurityMode.None &&
                endpoint.SecurityPolicyUri == SecurityPolicies.None,
            static profile => profile == Profiles.UaTcpTransport,
            static version => version == "1.0", cancellation.Token);
        var subscription = await OpcUaRegistryEventSubscription.CreateAsync(
            connection, connection.RegistryRoot, cancellation.Token);
        var notification = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscription.EventReceived += (_, args) => notification.TrySetResult(args.Value);
        subscription.NotificationFailed += (_, error) => notification.TrySetResult(error);
        connection.Session.TransferSubscriptionsOnReconnect = false;
        var nativeSubscription = connection.Session.Subscriptions.Single();
        var originalSession = connection.Session.SessionId;
        var originalSubscription = nativeSubscription.Id;

        if (failFirstDeletion)
        {
            server.FailNextSubscriptionDeletion();
            await Assert.ThrowsAsync<FederationException>(
                async () => await subscription.StopAsync(cancellation.Token));
            await Assert.That(nativeSubscription.Created).IsTrue();
        }
        var deletionRequests = failFirstDeletion ? 1 : 0;
        await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(deletionRequests);
        if (retryDuringReconnect)
        {
            server.ExpectSubscriptionDeletionToken(
                connection.Session.SaveSessionConfiguration().AuthenticationToken);
            server.BlockSessionActivation();
            var reconnect = connection.Session.ReconnectAsync(null, null, cancellation.Token);
            try
            {
                await server.SessionActivationEntered.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
                var retry = subscription.StopAsync(cancellation.Token).AsTask();
                await Assert.That(retry.IsCompleted).IsFalse();
                await server.InvalidateSessionAsync(originalSession, cancellation.Token);
                server.ReleaseSessionActivation();
                await reconnect;
                var retryError = await Assert.ThrowsAsync<FederationException>(async () => await retry);
                await Assert.That(retryError!.Code).IsEqualTo(FederationErrorCode.Unavailable);
                await Assert.That(server.InspectedSubscriptionDeletion).IsTrue();
                await Assert.That(server.SubscriptionDeletionUsedExpectedToken).IsTrue();
                deletionRequests = server.SubscriptionDeletionRequests;
            }
            finally
            {
                server.ReleaseSessionActivation();
                await reconnect.WaitAsync(cancellation.Token);
            }
        }
        else
        {
            await server.InvalidateSessionAsync(originalSession, cancellation.Token);
            await connection.Session.ReconnectAsync(null, null, cancellation.Token);
        }
        while (connection.Session.SessionId == originalSession || !nativeSubscription.Created ||
            nativeSubscription.Id == originalSubscription ||
            !nativeSubscription.MonitoredItems.Single().Status.Created)
        {
            await Task.Delay(25, cancellation.Token);
        }
        await Assert.That(connection.Session.SessionId).IsNotEqualTo(originalSession);
        await Assert.That(nativeSubscription.Created).IsTrue();
        await Assert.That(nativeSubscription.Id).IsNotEqualTo(originalSubscription);
        if (!retryDuringReconnect)
        {
            await Assert.That(server.HasSubscription(originalSubscription)).IsTrue();
        }
        await Assert.That(server.HasSubscription(nativeSubscription.Id)).IsTrue();
        var resolver = new TestEventRouteResolver(server.RegistryRootState, createRoute: _ =>
            new(server.GroupCreatedEventType, server.GroupNode, "Group", server.RegistryRootState));
        await server.CaptureEventsAsync(
            Batch(Event("io.xregistry.group.created", "after-reconnect", "/teams/g", Data(epoch: 1u))),
            resolver, cancellationToken: cancellation.Token);
        var notificationResult = await notification.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        await Assert.That(notificationResult is FederationException).IsTrue();
        await Assert.That(((FederationException)notificationResult).Code).IsEqualTo(FederationErrorCode.Unavailable);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<FederationException>(
                async () => await subscription.StopAsync(cancellation.Token));
            await Assert.That(error!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        }
        var disposalError = await Assert.ThrowsAsync<FederationException>(
            async () => await subscription.DisposeAsync());
        await Assert.That(disposalError!.Code).IsEqualTo(FederationErrorCode.Unavailable);
        if (!retryDuringReconnect)
        {
            await Assert.That(server.HasSubscription(originalSubscription)).IsTrue();
        }
        await Assert.That(server.HasSubscription(nativeSubscription.Id)).IsTrue();
        await Assert.That(server.SubscriptionDeletionRequests).IsEqualTo(deletionRequests);
        await Assert.That(connection.Session.SubscriptionCount).IsEqualTo(1);
    }

    [Test]
    [Arguments("target-only")]
    [Arguments("stable")]
    [Arguments("application")]
    public async Task TrustedProviderResolverReadsAnExternalVersionFromAnAlternateTargetModel(string originForm)
    {
        await using var targetServer = await InProcessRegistryServer.StartAsync(
            alternateModelLayout: true, includeDataVariableDecoys: true);
        await using var sourceServer = await InProcessRegistryServer.StartAsync(targetServer.ApplicationUri);
        var telemetry = DefaultTelemetry.Create(static _ => { });
        await using var clientApplication = new ApplicationInstance(telemetry)
        {
            ApplicationName = "XRegistry OPC UA Federation Integration Client",
            ApplicationType = ApplicationType.Client,
        };
        var clientCertificates = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
            "CN=XRegistry OPC UA Federation Integration Client, O=xregistry-dotnet, DC=localhost",
            CertificateStoreType.Directory,
            sourceServer.PkiRoot);
        var clientConfiguration = await clientApplication
            .Build("urn:xregistry:opcua:federation:integration:client",
                "uri:xregistry.org:opcua:federation:integration:client")
            .AsClient()
            .AddSecurityConfiguration(clientCertificates, sourceServer.PkiRoot)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync();
        if (!await clientApplication.CheckApplicationInstanceCertificatesAsync(true))
        {
            throw new InvalidOperationException("The federation integration client certificate is invalid.");
        }

        var sourceTarget = CreateTarget(sourceServer.Endpoint);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var sourceConnection = await OpcUaSessionConnection.OpenAsync(
            sourceTarget,
            clientConfiguration,
            telemetry,
            new UserIdentity(),
            sourceServer.RegistryType,
            static endpoint => endpoint.SecurityMode == MessageSecurityMode.None &&
                endpoint.SecurityPolicyUri == SecurityPolicies.None,
            static profile => profile == Profiles.UaTcpTransport,
            static version => version == "1.0",
            cancellation.Token);
        _ = await sourceConnection.Reader.ReadModelDefinitionAsync(
            sourceConnection.RegistryRoot, cancellationToken: cancellation.Token);
        var identity = await sourceConnection.Reader.ReadExternalNodeIdAsync(
            await sourceConnection.Reader.ResolveResourceCollectionNodeAsync(sourceServer.GroupNode, "/teams/team-a",
                "metadata", sourceServer.ResourceCollectionType, cancellation.Token),
            "/teams/team-a",
            "metadata",
            "metadata-a",
            sourceServer.MetadataResourceType,
            cancellationToken: cancellation.Token);

        await Assert.That(identity).IsNotNull();
        await Assert.That(identity!.ServerApplicationUri).IsEqualTo(targetServer.ApplicationUri);
        await Assert.That(identity.NamespaceUri).IsEqualTo(InProcessRegistryServer.NamespaceUri);
        await Assert.That(identity.Identifier).IsEqualTo("Registry.MetadataResource");

        var versionIdentity = await sourceConnection.Reader.ReadExternalNodeIdAsync(
            await sourceConnection.Reader.ResolveResourceCollectionNodeAsync(sourceServer.GroupNode, "/teams/team-a",
                "versioned", sourceServer.ResourceCollectionType, cancellation.Token),
            "/teams/team-a",
            "versioned",
            "versioned-a",
            sourceServer.VersionedResourceType,
            "v1",
            sourceServer.ResourceVersionsType,
            cancellation.Token);
        await Assert.That(versionIdentity).IsNotNull();
        await Assert.That(versionIdentity!.ServerApplicationUri).IsEqualTo(targetServer.ApplicationUri);
        await Assert.That(versionIdentity.NamespaceUri).IsEqualTo(InProcessRegistryServer.NamespaceUri);
        await Assert.That(versionIdentity.Identifier).IsEqualTo("Registry.VersionedResource.Versions.v1");

        var receivedIdentities = new List<OpcUaExternalNodeId>();
        var activeTargetServer = targetServer;
        OpcUaTrustedProviderResolver resolver = async (requested, token) =>
        {
            if (!string.Equals(requested.ServerApplicationUri, targetServer.ApplicationUri,
                    StringComparison.Ordinal) ||
                !string.Equals(requested.NamespaceUri, InProcessRegistryServer.NamespaceUri,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The resolver received an unexpected provider identity.");
            }

            receivedIdentities.Add(requested);
            var targetConnection = await OpcUaSessionConnection.OpenAsync(
                CreateTarget(activeTargetServer.Endpoint, token),
                clientConfiguration,
                telemetry,
                new UserIdentity(),
                activeTargetServer.RegistryType,
                static endpoint => endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    endpoint.SecurityPolicyUri == SecurityPolicies.Basic256Sha256,
                static profile => profile == Profiles.UaTcpTransport,
                static version => version == "1.0",
                token);
            return new OpcUaTrustedProviderLease(
                targetConnection,
                new NativeRegistryContext("opcua", activeTargetServer.Endpoint),
                CreateMetadataTypeMap(activeTargetServer));
        };
        var trustedOrigin = originForm == "application"
            ? OpcUaRegistryOrigin.Application(new(targetServer.ApplicationUri,
                InProcessRegistryServer.NamespaceUri, IdType.String, "Registry"))
            : OpcUaRegistryOrigin.Stable("urn:xregistry:integration:stable-origin");
        var sourceServers = await sourceConnection.Adapter.ReadServerArrayAsync(cancellation.Token);
        var targetServerIndex = sourceServers.ToList().IndexOf(targetServer.ApplicationUri);
        var capturedOrigin = await OpcUaRegistryOrigin.CaptureAsync(originForm == "application"
            ? new("", targetServer.ApplicationUri, new ExpandedNodeId(new NodeId("Registry", 0),
                InProcessRegistryServer.NamespaceUri, checked((uint)targetServerIndex)))
            : new("urn:xregistry:integration:stable-origin", "", ExpandedNodeId.Null),
            sourceConnection.Adapter, cancellation.Token);
        ValueTask<OpcUaResolvedExternalResource> Resolve(OpcUaExternalNodeId requested, OpcUaExternalTargetRole role) =>
            originForm == "target-only"
                ? OpcUaRegistryReadSource.ResolveExternalTargetAsync(requested, resolver,
                    static version => version == "1.0", role, cancellation.Token)
                : OpcUaRegistryReadSource.ResolveOriginTargetAsync(capturedOrigin, trustedOrigin, requested,
                    (_, node, token) => resolver(node, token), static version => version == "1.0", role,
                    cancellation.Token);
        var rejected = await Assert.ThrowsAsync<FederationException>(async () =>
            await Resolve(identity, OpcUaExternalTargetRole.LogicalResource));
        await Assert.That(rejected!.Code).IsEqualTo(FederationErrorCode.InvalidPackage);

        await using var resolvedVersion = await Resolve(versionIdentity, OpcUaExternalTargetRole.ExactVersion);

        await Assert.That(resolvedVersion.Node).IsEqualTo(targetServer.VersionNode);
        await Assert.That(resolvedVersion.SpecVersion).IsEqualTo("1.0");
        await Assert.That(resolvedVersion.Origin?.Equals(trustedOrigin) ?? false).IsEqualTo(originForm != "target-only");
        await Assert.That(resolvedVersion.Xid)
            .IsEqualTo("/departments/team-a/artifacts/versioned-a/versions/v1");
        var targetVersionDocument = await resolvedVersion.ReadSource.ReadAsync(
            new(FederationOperation.Document, resolvedVersion.Xid), cancellation.Token);
        await Assert.That(targetVersionDocument.SelectedXid).IsEqualTo(resolvedVersion.Xid);
        await Assert.That(targetVersionDocument.Document).IsNotNull();
        await Assert.That(targetVersionDocument.Document!.Length).IsEqualTo(ExpectedVersionDocument.Length);
        await Assert.That(targetVersionDocument.Document.ContentType).IsEqualTo("application/octet-stream");
        using (var stream = targetVersionDocument.Document.OpenRead())
        {
            var actual = new byte[ExpectedVersionDocument.Length];
            await stream.ReadExactlyAsync(actual, cancellation.Token);
            await Assert.That(actual).IsEquivalentTo(ExpectedVersionDocument, EqualityComparer<byte>.Default);
        }
        if (originForm != "target-only")
        {
            await Assert.That(resolvedVersion.SourcePin).IsNotNull();
            var storedPin = resolvedVersion.SourcePin!.Serialize();
            var pinPath = Path.Combine(sourceServer.PkiRoot, "native-source-pin.json");
            using (var file = new FileStream(pinPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(storedPin);
                file.Flush(flushToDisk: true);
            }
            await using var relocatedServer = await InProcessRegistryServer.StartAsync(
                alternateModelLayout: true, serverApplicationUri: targetServer.ApplicationUri, extraNamespace: true);
            activeTargetServer = relocatedServer;
            var pin = OpcUaFederationSourcePin.Parse(await File.ReadAllBytesAsync(pinPath, cancellation.Token));
            await using var reconnected = await OpcUaRegistryReadSource.ResolvePinnedTargetAsync(
                pin, trustedOrigin, (_, node, token) => resolver(node, token),
                static version => version == "1.0", cancellation.Token);
            pin.ValidateReconnect(reconnected.SourcePin!);
            var document = await reconnected.ReadSource.ReadAsync(
                new(FederationOperation.Document, reconnected.Xid), cancellation.Token);
            using var stream = document.Document!.OpenRead();
            var bytes = new byte[ExpectedVersionDocument.Length];
            await stream.ReadExactlyAsync(bytes, cancellation.Token);
            await Assert.That(bytes).IsEquivalentTo(ExpectedVersionDocument, EqualityComparer<byte>.Default);
            await Assert.That(reconnected.Xid).IsEqualTo(resolvedVersion.Xid);
            await Assert.That(relocatedServer.Endpoint == targetServer.Endpoint).IsFalse();
            await Assert.That(reconnected.ReadSource.Context.Source).IsEqualTo(relocatedServer.Endpoint);
            await Assert.That(reconnected.Node.NamespaceIndex == resolvedVersion.Node.NamespaceIndex).IsFalse();
            await Assert.That(reconnected.Node).IsEqualTo(relocatedServer.VersionNode);
            await Assert.That(reconnected.SourcePin!.Serialize()).IsEquivalentTo(storedPin, EqualityComparer<byte>.Default);
        }
        else
        {
            await Assert.That(resolvedVersion.SourcePin).IsNull();
        }
        await Assert.That(receivedIdentities).Count().IsEqualTo(originForm == "target-only" ? 2 : 3);
        await Assert.That(receivedIdentities[0]).IsEqualTo(identity);
        await Assert.That(receivedIdentities[1]).IsEqualTo(versionIdentity);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WriterWritesPropertiesDeleteAndFileDocumentsOnARealServer(bool secured)
    {
        await using var server = await InProcessRegistryServer.StartAsync();
        var telemetry = DefaultTelemetry.Create(static _ => { });
        await using var clientApplication = new ApplicationInstance(telemetry)
        {
            ApplicationName = "XRegistry OPC UA Integration Client",
            ApplicationType = ApplicationType.Client,
        };
        var clientCertificates = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
            "CN=XRegistry OPC UA Integration Client, O=xregistry-dotnet, DC=localhost",
            CertificateStoreType.Directory,
            server.PkiRoot);
        var clientConfiguration = await clientApplication
            .Build("urn:xregistry:opcua:integration:client", "uri:xregistry.org:opcua:integration:client")
            .AsClient()
            .AddSecurityConfiguration(clientCertificates, server.PkiRoot)
            .SetAutoAcceptUntrustedCertificates(true)
            .CreateAsync();
        if (!await clientApplication.CheckApplicationInstanceCertificatesAsync(true))
        {
            throw new InvalidOperationException("The integration client certificate is invalid.");
        }
        var target = CreateTarget(server.Endpoint);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var connection = await OpcUaSessionConnection.OpenAsync(
            target,
            clientConfiguration,
            telemetry,
            new UserIdentity(),
            server.RegistryType,
            endpoint => secured
                ? endpoint.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    endpoint.SecurityPolicyUri == SecurityPolicies.Basic256Sha256
                : endpoint.SecurityMode == MessageSecurityMode.None &&
                    endpoint.SecurityPolicyUri == SecurityPolicies.None,
            static profile => profile == Profiles.UaTcpTransport,
            static version => version == "1.0",
            cancellation.Token);
        _ = await connection.Reader.ReadModelDefinitionAsync(
            connection.RegistryRoot, cancellationToken: cancellation.Token);
        var groupEntity = await connection.Reader.ReadGroupPropertiesAsync(
            connection.RegistryRoot, "teams", "team-a", server.GroupType, server.GroupCollectionType, cancellation.Token);
        await Assert.That(groupEntity.GetProperty("region").GetString()).IsEqualTo("west");

        var appendedReadHandle = await connection.Adapter.OpenAsync(
            server.DocumentFile, 9, cancellation.Token);
        try
        {
            var eof = await connection.Adapter.ReadAsync(
                server.DocumentFile, appendedReadHandle, 3, cancellation.Token);
            await Assert.That(eof.Length).IsEqualTo(0);
            await connection.Adapter.SetPositionAsync(server.DocumentFile, appendedReadHandle, 0,
                cancellation.Token);
            var contents = await connection.Adapter.ReadAsync(
                server.DocumentFile, appendedReadHandle, 3, cancellation.Token);
            await Assert.That(contents).IsEquivalentTo(InitialWritableDocument.Take(3), EqualityComparer<byte>.Default);
        }
        finally
        {
            await connection.Adapter.CloseAsync(server.DocumentFile, appendedReadHandle, CancellationToken.None);
        }

        var initial = await connection.Adapter.ReadJsonValueAsync(server.WriteProbe, cancellation.Token);
        await Assert.That(initial.Value.GetString()).IsEqualTo("before");
        using var value = JsonDocument.Parse("\"after\"");
        var writer = new OpcUaRegistryWriter(connection.Reader);
        if (!secured)
        {
            Func<ValueTask>[] mutations =
            [
                () => writer.WritePropertyAsync(server.WriteProbe,
                    new OpcUaJsonValue(value.RootElement.Clone(), BuiltInType.String), cancellation.Token),
                async () => { _ = await writer.CreateGroupAsync(connection.RegistryRoot, "new", cancellation.Token); },
                async () => { _ = await writer.GetOrCreateGroupAsync(connection.RegistryRoot, "team-a", cancellation.Token); },
                async () => { _ = await writer.CreateResourceAsync(server.GroupNode, "new",
                    cancellationToken: cancellation.Token); },
                async () => { _ = await writer.GetOrCreateResourceAsync(server.GroupNode, "existing",
                    cancellationToken: cancellation.Token); },
                () => writer.DeleteAsync(connection.RegistryRoot, 5, cancellation.Token),
                () => writer.AddAttributeAsync(server.LabelsNode, "label", "value", 1, cancellation.Token),
                () => writer.RemoveAttributeAsync(server.LabelsNode, "label", 1, cancellation.Token),
                () => writer.AddMetaAttributeAsync(server.MetaLabelsNode, "label", "value", 1, cancellation.Token),
                () => writer.RemoveMetaAttributeAsync(server.MetaLabelsNode, "label", 1, cancellation.Token),
                () => writer.ReplaceFileDocumentAsync(server.DocumentFile, new byte[] { 1 }, cancellationToken: cancellation.Token),
                () => writer.ReplaceResourceDocumentAsync(server.SchemaCollection, "/teams/team-a", "schemas", "schema-a",
                    ObjectTypeIds.FileType, new byte[] { 1 }, cancellationToken: cancellation.Token),
                async () => { _ = await writer.CreateOrReplaceResourceDocumentAsync(
                    server.GroupNode, server.SchemaCollection, "/teams/team-a", "schemas", "schema-a", ObjectTypeIds.FileType,
                    server.ResourceVersionsType, new byte[] { 1 }, cancellationToken: cancellation.Token); },
                () => writer.CompleteCreatedResourceDocumentAsync(new(connection.Adapter, connection.Adapter.SessionIdentity, server.DocumentFile, 7),
                    new byte[] { 1 }, cancellationToken: cancellation.Token)
            ];
            foreach (var mutation in mutations)
            {
                var failure = await Assert.ThrowsAsync<FederationException>(async () => await mutation());
                await Assert.That(failure!.Code).IsEqualTo(FederationErrorCode.PolicyDenied);
            }
            await Assert.That(server.DeleteInvocations).IsEqualTo(0);
            await Assert.That(server.AttributeMethodInvocations).IsEqualTo(0);
            var unchanged = await connection.Adapter.ReadJsonValueAsync(server.WriteProbe, cancellation.Token);
            await Assert.That(unchanged.Value.GetString()).IsEqualTo("before");
            _ = await connection.Reader.ReadFileAsync(server.DocumentFile, cancellation.Token);
            return;
        }
        await writer.WritePropertyAsync(
            server.WriteProbe,
            new OpcUaJsonValue(value.RootElement.Clone(), BuiltInType.String),
            cancellation.Token);
        var written = await connection.Adapter.ReadJsonValueAsync(server.WriteProbe, cancellation.Token);

        await Assert.That(written.BuiltInType).IsEqualTo(BuiltInType.String);
        await Assert.That(written.Value.GetString()).IsEqualTo("after");
        await writer.DeleteAsync(connection.RegistryRoot, 5, cancellation.Token);
        await Assert.That(server.DeleteInvocations).IsEqualTo(1);
        await Assert.That(server.DeleteExpectedEpoch).IsEqualTo(5u);
        await writer.DeleteAsync(connection.RegistryRoot, cancellationToken: cancellation.Token);
        await Assert.That(server.DeleteInvocations).IsEqualTo(2);
        await Assert.That(server.DeleteExpectedEpoch).IsEqualTo(0u);
        var unsupported = await Assert.ThrowsAsync<FederationException>(async () =>
            await writer.DeleteAsync(connection.RegistryRoot, 0u, cancellation.Token));
        await Assert.That(unsupported!.Code).IsEqualTo(FederationErrorCode.UnsupportedOperation);
        await Assert.That(server.DeleteInvocations).IsEqualTo(2);
        await Assert.That(server.DeleteExpectedEpoch).IsEqualTo(0u);
        await writer.DeleteAsync(connection.RegistryRoot, uint.MaxValue, cancellation.Token);
        await Assert.That(server.DeleteInvocations).IsEqualTo(3);
        await Assert.That(server.DeleteExpectedEpoch).IsEqualTo(uint.MaxValue);

        var group = await writer.CreateGroupAsync(connection.RegistryRoot, "team-a", cancellation.Token);
        var resolvedGroup = await writer.GetOrCreateGroupAsync(connection.RegistryRoot, "team-a",
            cancellation.Token);
        await Assert.That(group).IsEqualTo(server.GroupNode);
        await Assert.That(resolvedGroup.GroupNode).IsEqualTo(server.GroupNode);
        await Assert.That(resolvedGroup.Created).IsTrue();

        var createdResource = await writer.CreateResourceAsync(group, "schema-a", "v1", true,
            cancellation.Token);
        await Assert.That(createdResource.ResourceNode).IsEqualTo(server.DocumentVersionFile);
        await Assert.That(createdResource.VersionId).IsEqualTo("v1");
        await Assert.That(createdResource.FileHandle).IsGreaterThan(0u);
        byte[] createdDocument = "created resource document"u8.ToArray();
        await writer.CompleteCreatedResourceDocumentAsync(
            createdResource.OpenedFile!, createdDocument, cancellationToken: cancellation.Token);
        var createdReadback = await connection.Reader.ReadFileAsync(server.DocumentFile, cancellation.Token);
        await Assert.That(Convert.ToHexString(createdReadback)).IsEqualTo(Convert.ToHexString(createdDocument));

        var resolvedResource = await writer.GetOrCreateResourceAsync(group, "schema-a", "v1", true,
            cancellation.Token);
        await Assert.That(resolvedResource.ResourceNode).IsEqualTo(server.DocumentVersionFile);
        await Assert.That(resolvedResource.VersionId).IsEqualTo("v1");
        await Assert.That(resolvedResource.Created).IsFalse();
        byte[] resolvedDocument = "short"u8.ToArray();
        await writer.CompleteCreatedResourceDocumentAsync(
            resolvedResource.OpenedFile!, resolvedDocument, cancellationToken: cancellation.Token);
        var resolvedReadback = await connection.Reader.ReadFileAsync(server.DocumentFile, cancellation.Token);
        await Assert.That(Convert.ToHexString(resolvedReadback)).IsEqualTo(Convert.ToHexString(resolvedDocument));

        foreach (var requestedVersion in new string?[] { null, "v1" })
        {
            byte[] replacement = requestedVersion is null ? "composed replacement"u8.ToArray() : "exact"u8.ToArray();
            var replaced = await writer.CreateOrReplaceResourceDocumentAsync(
                group, server.SchemaCollection, "/teams/team-a", "schemas", "schema-a", ObjectTypeIds.FileType,
                server.ResourceVersionsType, replacement, requestedVersion, cancellationToken: cancellation.Token);
            await Assert.That(replaced.ResourceNode).IsEqualTo(server.DocumentVersionFile);
            await Assert.That(replaced.VersionId).IsEqualTo("v1");
            await Assert.That(replaced.Created).IsFalse();
            await Assert.That(replaced.FileHandle).IsEqualTo(0u);
            var replacementReadback = await connection.Reader.ReadFileAsync(
                server.DocumentVersionFile, cancellation.Token);
            await Assert.That(Convert.ToHexString(replacementReadback))
                .IsEqualTo(Convert.ToHexString(replacement));
        }

        var absent = await Assert.ThrowsAsync<FederationException>(async () =>
            await connection.Reader.ResolveResourceNodeAsync(server.SchemaCollection, "/teams/team-a", "schemas", "new-schema",
                ObjectTypeIds.FileType, cancellationToken: cancellation.Token));
        await Assert.That(absent!.Code).IsEqualTo(FederationErrorCode.NotFound);
        foreach (var firstCreation in new[] { true, false })
        {
            byte[] replacement = firstCreation ? "new resource document"u8.ToArray() : "new"u8.ToArray();
            var replaced = await writer.CreateOrReplaceResourceDocumentAsync(
                group, server.SchemaCollection, "/teams/team-a", "schemas", "new-schema", ObjectTypeIds.FileType,
                server.ResourceVersionsType, replacement, cancellationToken: cancellation.Token);
            await Assert.That(replaced.Created).IsEqualTo(firstCreation);
            await Assert.That(replaced.VersionId).IsEqualTo("v1");
            await Assert.That(replaced.FileHandle).IsEqualTo(0u);
            var selected = await connection.Reader.ResolveResourceNodeAsync(
                server.SchemaCollection, "/teams/team-a", "schemas", "new-schema", ObjectTypeIds.FileType, "v1",
                server.ResourceVersionsType, cancellation.Token);
            await Assert.That(replaced.ResourceNode).IsEqualTo(selected);
            var replacementReadback = await connection.Reader.ReadFileAsync(selected, cancellation.Token);
            await Assert.That(Convert.ToHexString(replacementReadback))
                .IsEqualTo(Convert.ToHexString(replacement));
            var unchangedOriginal = await connection.Reader.ReadFileAsync(server.DocumentFile, cancellation.Token);
            await Assert.That(Convert.ToHexString(unchangedOriginal))
                .IsEqualTo(Convert.ToHexString("exact"u8.ToArray()));
        }

        await writer.AddAttributeAsync(server.LabelsNode, "team", "alpha", 1, cancellation.Token);
        await writer.RemoveAttributeAsync(server.LabelsNode, "team", 2, cancellation.Token);
        await writer.AddMetaAttributeAsync(server.MetaLabelsNode, "region", "west", 3, cancellation.Token);
        await writer.RemoveMetaAttributeAsync(server.MetaLabelsNode, "region", 4, cancellation.Token);
        await Assert.That(server.AttributeMethodInvocations).IsEqualTo(4);

        byte[] resourceDocument = "resource document replacement"u8.ToArray();
        await writer.ReplaceResourceDocumentAsync(server.SchemaCollection, "/teams/team-a", "schemas", "schema-a",
            ObjectTypeIds.FileType, resourceDocument, cancellationToken: cancellation.Token);
        var resourceReadback = await connection.Reader.ReadFileAsync(server.DocumentFile, cancellation.Token);
        await Assert.That(Convert.ToHexString(resourceReadback)).IsEqualTo(Convert.ToHexString(resourceDocument));

        byte[] document = "replacement document"u8.ToArray();
        await writer.ReplaceFileDocumentAsync(server.DocumentFile, document, cancellationToken: cancellation.Token);
        var readback = await connection.Reader.ReadFileAsync(server.DocumentFile, cancellation.Token);
        await Assert.That(Convert.ToHexString(readback)).IsEqualTo(Convert.ToHexString(document));
    }

    private static OpcUaFederationTarget CreateTarget(string endpoint, CancellationToken cancellationToken = default) =>
        CreateTarget(endpoint, null, cancellationToken);

    private static OpcUaFederationTarget CreateTarget(string endpoint, string? applicationUri,
        CancellationToken cancellationToken)
    {
        var profile = new JsonObject
        {
            ["binding"] = "opcua",
            ["endpoint"] = endpoint,
            ["parameters"] = new JsonObject
            {
                ["registryroot"] = $"nsu={Uri.EscapeDataString(InProcessRegistryServer.NamespaceUri)};s=Registry",
            },
        };
        if (applicationUri is not null) { profile["parameters"]!["applicationuri"] = applicationUri; }
        var catalog = new JsonObject { ["federationprofiles"] = new JsonArray(profile) };
        return OpcUaFederationTarget.FromAdvertisement(CatalogDescription.Parse(
            Encoding.UTF8.GetBytes(catalog.ToJsonString()), cancellationToken: cancellationToken)
            .Select(new(["opcua"]), cancellationToken));
    }

    private static OpcUaRegistryTypeMap CreateMetadataTypeMap(InProcessRegistryServer server)
    {
        string groupCollection = server.AlternateModelLayout ? "departments" : "teams";
        string versionedCollection = server.AlternateModelLayout ? "artifacts" : "versioned";
        return new(
            new Dictionary<string, NodeId>(StringComparer.Ordinal)
            {
                [groupCollection] = server.GroupType,
            },
            new Dictionary<(string GroupCollection, string ResourceCollection), OpcUaResourceTypeBinding>
            {
                [(groupCollection, "metadata")] =
                    OpcUaResourceTypeBinding.ForMetadataOnly(server.MetadataResourceType),
                [(groupCollection, versionedCollection)] =
                    new(server.VersionedResourceType, server.ResourceVersionsType),
            },
            new NodeId("AttributesType", server.GroupType.NamespaceIndex), server.GroupCollectionType,
            server.ResourceCollectionType);
    }

    private sealed record DeploymentFixture(OpcUaDeploymentMethodHandler? Handler, byte[] Password, byte[] OtherPassword,
        DeploymentCommitReplyGate CommitReply, OpcUaEntityMethodHandler? Entities = null, OpcUaMetadataWriter? Metadata = null,
        (RegistryJson Initial, OpcUaCapabilitiesWriter Writer)? Capabilities = null,
        Action<IEventMonitoredItem>? ObserveItem = null, OpcUaDocumentFiles? Documents = null);

    private sealed class DeploymentCommitReplyGate(bool holdReply)
    {
        private int commitCalls;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CommitCalls => Volatile.Read(ref commitCalls);

        internal async ValueTask ObserveAsync()
        {
            Interlocked.Increment(ref commitCalls);
            if (!holdReply) { return; }
            Entered.TrySetResult();
            await Release.Task;
        }
    }

    private sealed class DeploymentTestAuthenticator(byte[] expectedPassword, byte[] otherPassword) : IUserTokenAuthenticator
    {
        public UserTokenType TokenType => UserTokenType.UserName;
        public string? IssuedTokenProfileUri => null;

        public ValueTask<AuthenticationResult> AuthenticateAsync(AuthenticationContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(context.EndpointDescription.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                context.TokenHandler is UserNameIdentityTokenHandler { DecryptedPassword: { } password } token &&
                ((token.UserName == "deployer" && CryptographicOperations.FixedTimeEquals(password, expectedPassword)) ||
                    (token.UserName == "other" && CryptographicOperations.FixedTimeEquals(password, otherPassword)))
                ? AuthenticationResult.Accept(new UserIdentity(token))
                : AuthenticationResult.Reject(StatusCodes.BadUserAccessDenied));
        }
    }

    private sealed class InProcessRegistryServer : IAsyncDisposable
    {
        private readonly string pkiRoot;
        private readonly ApplicationInstance application;
        private readonly IntegrationServer server;
        public bool AlternateModelLayout { get; }

        private InProcessRegistryServer(
            string endpoint,
            string applicationUri,
            string pkiRoot,
            ApplicationInstance application,
            IntegrationServer server,
            bool alternateModelLayout)
        {
            Endpoint = endpoint;
            ApplicationUri = applicationUri;
            this.pkiRoot = pkiRoot;
            this.application = application;
            this.server = server;
            AlternateModelLayout = alternateModelLayout;
        }

        public const string NamespaceUri = "urn:xregistry:opcua:integration";
        public const string EventSourceUrl = "https://registry.example.test";

        public string Endpoint { get; }
        public string ApplicationUri { get; }
        public string PkiRoot => pkiRoot;
        public NodeId RegistryType => server.RegistryType;
        public NodeId RegistryUpdatedEventType => server.RegistryUpdatedEventType;
        public NodeId GroupCreatedEventType => server.GroupCreatedEventType;
        public NodeId ForeignGroupCreatedEventType => server.ForeignGroupCreatedEventType;
        public ValueTask InvalidateSessionAsync(NodeId sessionId, CancellationToken cancellationToken) =>
            server.InvalidateSessionAsync(sessionId, cancellationToken);
        public bool HasSubscription(uint subscriptionId) => server.HasSubscription(subscriptionId);
        public IReadOnlyList<uint> SubscriptionIds => server.SubscriptionIds;
        public BaseObjectState RegistryRootState => server.RegistryRootState;
        public void SetMetadataView(string? view) => server.SetMetadataView(view);
        public NodeId GroupType => server.GroupType;
        public NodeId GroupCollectionType => server.GroupCollectionType;
        public NodeId ResourceCollectionType => new("ResourceCollectionType", GroupType.NamespaceIndex);
        public NodeId SchemaCollection => new("Registry.Collection.schemas", GroupType.NamespaceIndex);
        public NodeId MetadataResourceType => server.MetadataResourceType;
        public NodeId MetadataResourceNode => server.MetadataResourceNode;
        public NodeId VersionedResourceType => server.VersionedResourceType;
        public NodeId ResourceVersionsType => server.ResourceVersionsType;
        public NodeId VersionNode => server.VersionNode;
        public NodeId WriteProbe => server.WriteProbe;
        public NodeId DocumentFile => server.DocumentFile;
        public NodeId DocumentVersionFile => server.DocumentVersionFile;
        public NodeId GroupNode => server.GroupNode;
        public NodeId LabelsNode => server.LabelsNode;
        public NodeId MetaLabelsNode => server.MetaLabelsNode;
        public int DeleteInvocations => server.DeleteInvocations;
        public uint? DeleteExpectedEpoch => server.DeleteExpectedEpoch;
        public int AttributeMethodInvocations => server.AttributeMethodInvocations;

        public ValueTask<IReadOnlyList<BaseEventState>> CaptureEventsAsync(
            RegistryEventBatch batch,
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport = null,
            Uri? eventSourceUrl = null,
            CancellationToken cancellationToken = default) =>
            server.CaptureEventsAsync(batch, resolver, onReport, eventSourceUrl, cancellationToken);
        public object? ReadEventField(BaseEventState eventState, string name) =>
            server.ReadEventField(eventState, name);
        public ValueTask<int> DeliverEventBatchesAsync(
            RegistryEngine engine,
            RegistryOperationContext context,
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport = null,
            CancellationToken cancellationToken = default) =>
            server.DeliverEventBatchesAsync(engine, context, resolver, onReport, cancellationToken);
        public Task SubscriptionDeletionEntered => server.SubscriptionDeletionEntered.Task;
        public Task<(SubscriptionAcknowledgement, StatusCode)> EventAcknowledged => server.EventAcknowledged.Task;
        public int HistoryReadRequests => server.HistoryReadRequests;
        public (uint SubscriptionId, NodeId Node, uint Attribute, MonitoringMode Mode, bool HasEventFilter) EventMonitor =>
            server.EventMonitor;
        public int SubscriptionDeletionRequests => server.SubscriptionDeletionRequests;
        public int SubscriptionCreationRequests => server.SubscriptionCreationRequests;
        public int PublishingModeRequests => server.PublishingModeRequests;
        public void BlockSubscriptionDeletion() => server.BlockSubscriptionDeletion = true;
        public void ReleaseSubscriptionDeletion() => server.ContinueSubscriptionDeletion.TrySetResult();
        public void FailNextSubscriptionDeletion(StatusCode? status = null) =>
            server.NextSubscriptionDeletionFailure = status ?? StatusCodes.BadResourceUnavailable;
        public void FailNextMonitoredItemCreation() =>
            server.NextMonitoredItemCreationFailure = StatusCodes.BadResourceUnavailable;
        public void FailNextMonitoredItemStatus(StatusCode? status = null) =>
            server.NextMonitoredItemStatus = status ?? StatusCodes.BadUserAccessDenied;
        public void SetMonitoredItemFilterResult(EventFilterResult result) =>
            server.NextMonitoredItemFilterResult = new ExtensionObject(result);
        public void MakeNextEventFieldUnavailable(int index) => server.MakeNextEventFieldUnavailable(index);
        public void OverrideNextEventSubscriptionId(uint id) => server.OverrideNextEventSubscriptionId(id);
        public void ReuseNextSubscriptionId(uint id) => server.ReuseNextSubscriptionId(id);
        public void RequestFastKeepAliveForNextSubscription() => server.RequestFastKeepAliveForNextSubscription();
        public void OverrideNextCreatedSubscriptionId(uint id) => server.OverrideNextCreatedSubscriptionId(id);
        public void FailNextPublishingMode() =>
            server.NextPublishingModeFailure = StatusCodes.BadResourceUnavailable;
        public void FailNextPublishingModeStatus(StatusCode? status = null, int count = 1)
        {
            server.NextPublishingModeStatus = status ?? StatusCodes.BadResourceUnavailable;
            server.PublishingModeStatusesRemaining = count;
        }
        public void BlockMonitoredItemCreation() => server.BlockMonitoredItemCreation = true;
        public void ReleaseMonitoredItemCreation() => server.ContinueMonitoredItemCreation.TrySetResult();
        public Task MonitoredItemCreationEntered => server.MonitoredItemCreationEntered.Task;
        public void BlockSubscriptionCreationResponse() => server.BlockSubscriptionCreationResponse = true;
        public void ReleaseSubscriptionCreationResponse() => server.ContinueSubscriptionCreation.TrySetResult();
        public Task SubscriptionCreationEntered => server.SubscriptionCreationEntered.Task;
        public void BlockPublishResponse(uint subscriptionId) => server.BlockPublishResponse(subscriptionId);
        public void ReleasePublishResponse() => server.ContinuePublishResponse.TrySetResult();
        public Task PublishResponseEntered => server.PublishResponseEntered.Task;
        public void BlockKeepAliveResponses(uint subscriptionId) => server.BlockKeepAliveResponses(subscriptionId);
        public void ReleaseKeepAliveResponses() => server.ContinueKeepAliveResponses.TrySetResult();
        public Task KeepAliveResponseEntered => server.KeepAliveResponseEntered.Task;
        public void WatchUnexpectedDeletion(uint subscriptionId) =>
            server.UnexpectedDeletionSubscriptionId = subscriptionId;
        public Task UnexpectedDeletionEntered => server.UnexpectedDeletionEntered.Task;
        public void BlockSessionActivation() => server.BlockSessionActivation = true;
        public void ReleaseSessionActivation() => server.ContinueSessionActivation.TrySetResult();
        public Task SessionActivationEntered => server.SessionActivationEntered.Task;
        public void ExpectSubscriptionDeletionToken(NodeId token) => server.ExpectedSubscriptionDeletionToken = token;
        public bool InspectedSubscriptionDeletion => server.InspectedSubscriptionDeletion;
        public bool SubscriptionDeletionUsedExpectedToken => server.SubscriptionDeletionUsedExpectedToken;

        public static async ValueTask<InProcessRegistryServer> StartAsync(
            string? externalServerApplicationUri = null,
            bool alternateModelLayout = false, string? serverApplicationUri = null, bool extraNamespace = false,
            string host = "localhost", Func<int>? portSelector = null, bool useNamedGroupCollection = false,
            bool includeResourceMetaExtensions = false, bool includeResourceIdCollision = false,
            bool includeFileNamedExtension = false, bool includeDataVariableDecoys = false,
            bool useCustomHasPropertySubtype = false, bool includeConditionalModel = false,
            bool includeWildcardExtensions = false, bool includeResourceUrlPair = false,
            bool includePublicationChannel = false, DeploymentFixture? deployment = null,
            Action<ISystemContext, BaseObjectState, ushort>? configureEvents = null)
        {
            const int maxAttempts = 5;
            var applicationUri = serverApplicationUri ??
                "urn:xregistry:opcua:integration:server:" + Guid.NewGuid().ToString("N");
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await StartOnceAsync(externalServerApplicationUri, alternateModelLayout, applicationUri,
                        extraNamespace, host, portSelector ?? GetFreePort, useNamedGroupCollection,
                        includeResourceMetaExtensions, includeResourceIdCollision, includeFileNamedExtension,
                        includeDataVariableDecoys, useCustomHasPropertySubtype, includeConditionalModel,
                        includeWildcardExtensions, includeResourceUrlPair, includePublicationChannel, deployment, configureEvents);
                }
                catch (ServiceResultException failure) when (attempt < maxAttempts && IsAddressInUse(failure))
                {
                    Console.WriteLine($"OPC UA integration server port was in use; retrying startup ({attempt}/{maxAttempts}).");
                }
            }
        }

        private static async ValueTask<InProcessRegistryServer> StartOnceAsync(
            string? externalServerApplicationUri, bool alternateModelLayout, string applicationUri,
            bool extraNamespace, string host, Func<int> portSelector, bool useNamedGroupCollection,
            bool includeResourceMetaExtensions, bool includeResourceIdCollision, bool includeFileNamedExtension,
            bool includeDataVariableDecoys, bool useCustomHasPropertySubtype, bool includeConditionalModel,
            bool includeWildcardExtensions, bool includeResourceUrlPair, bool includePublicationChannel, DeploymentFixture? deployment,
            Action<ISystemContext, BaseObjectState, ushort>? configureEvents)
        {
            var telemetry = DefaultTelemetry.Create(static _ => { });
            var application = new ApplicationInstance(telemetry)
            {
                ApplicationName = "XRegistry OPC UA Integration Server",
                ApplicationType = ApplicationType.Server,
            };
            var pkiRoot = Path.Combine(Path.GetTempPath(), "xregistry-opcua-integration",
                Guid.NewGuid().ToString("N"));
            IntegrationServer? server = null;
            try
            {
                Directory.CreateDirectory(pkiRoot);
                var certificates = ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                    "CN=XRegistry OPC UA Integration Server, O=xregistry-dotnet, DC=localhost",
                    CertificateStoreType.Directory,
                    pkiRoot);
                var configuration = await application
                    .Build(applicationUri, "uri:xregistry.org:opcua:integration:server")
                    .AsServer([$"opc.tcp://{host}:4840/xregistry-integration"])
                    .AddUnsecurePolicyNone()
                    .AddSignAndEncryptPolicies()
                    .SetShutdownDelay(0)
                    .AddSecurityConfiguration(certificates, pkiRoot)
                    .SetAutoAcceptUntrustedCertificates(true)
                    .CreateAsync();
                if (!await application.CheckApplicationInstanceCertificatesAsync(true))
                {
                    throw new InvalidOperationException("The integration server certificate is invalid.");
                }
                var endpoint = $"opc.tcp://{host}:{portSelector()}/xregistry-integration";
                var serverConfiguration = configuration.ServerConfiguration ??
                    throw new InvalidOperationException("The integration server configuration is missing.");
                serverConfiguration.BaseAddresses = [endpoint];
                if (deployment is not null)
                {
                    serverConfiguration.UserTokenPolicies = [new UserTokenPolicy(UserTokenType.UserName)
                    {
                        SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                    }];
                }
                server = new IntegrationServer(telemetry, externalServerApplicationUri, alternateModelLayout,
                    extraNamespace, useNamedGroupCollection, includeResourceMetaExtensions,
                    includeResourceIdCollision, includeFileNamedExtension, includeDataVariableDecoys,
                    useCustomHasPropertySubtype, includeConditionalModel, includeWildcardExtensions,
                    includeResourceUrlPair, includePublicationChannel, deployment) { ConfigureEvents = configureEvents };
                await application.StartAsync(server, CancellationToken.None);
                return new(endpoint, applicationUri, pkiRoot, application, server, alternateModelLayout);
            }
            catch (Exception startupFailure)
            {
                var cleanupFailures = new List<Exception>();
                if (server is not null)
                {
                    try
                    {
                        await server.StopAsync(CancellationToken.None);
                    }
                    catch (Exception failure)
                    {
                        cleanupFailures.Add(failure);
                    }
                }
                try
                {
                    await application.DisposeAsync();
                }
                catch (Exception failure)
                {
                    cleanupFailures.Add(failure);
                }
                try
                {
                    if (Directory.Exists(pkiRoot))
                    {
                        Directory.Delete(pkiRoot, recursive: true);
                    }
                }
                catch (Exception failure)
                {
                    cleanupFailures.Add(failure);
                }
                if (cleanupFailures.Count != 0)
                {
                    throw new AggregateException("OPC UA integration server startup and cleanup failed.",
                        [startupFailure, .. cleanupFailures]);
                }
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await server.StopAsync(CancellationToken.None);
            await application.DisposeAsync();
            if (Directory.Exists(pkiRoot))
            {
                Directory.Delete(pkiRoot, recursive: true);
            }
        }

        public static int GetFreePort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        private static bool IsAddressInUse(Exception failure) => failure switch
        {
            SocketException socket => socket.SocketErrorCode == SocketError.AddressAlreadyInUse,
            AggregateException aggregate => aggregate.InnerExceptions.Count > 0 &&
                aggregate.InnerExceptions.All(IsAddressInUse),
            _ when failure.InnerException is { } inner => IsAddressInUse(inner),
            _ => false,
        };
    }

    private sealed class IntegrationServer(
        ITelemetryContext telemetry,
        string? externalServerApplicationUri,
        bool alternateModelLayout, bool extraNamespace, bool useNamedGroupCollection,
        bool includeResourceMetaExtensions, bool includeResourceIdCollision,
        bool includeFileNamedExtension, bool includeDataVariableDecoys,
        bool useCustomHasPropertySubtype, bool includeConditionalModel,
        bool includeWildcardExtensions, bool includeResourceUrlPair,
        bool includePublicationChannel, DeploymentFixture? deployment) : StandardServer(telemetry)
    {
        private NodeId registryType = NodeId.Null;
        public Action<ISystemContext, BaseObjectState, ushort>? ConfigureEvents { get; init; }
        private NodeId writeProbe = NodeId.Null;
        private IntegrationNodeManager? nodeManager;
        public void SetMetadataView(string? view) => nodeManager!.MetadataView = view;
        public NodeId RegistryType => registryType.IsNull
            ? throw new InvalidOperationException("The RegistryType was not initialized.")
            : registryType;
        public BaseObjectState RegistryRootState => nodeManager?.RegistryRootState ??
            throw new InvalidOperationException("The Registry root was not initialized.");
        public NodeId RegistryUpdatedEventType => nodeManager?.RegistryUpdatedEventType ??
            throw new InvalidOperationException("The RegistryUpdatedEventType was not initialized.");
        public NodeId GroupCreatedEventType => nodeManager?.GroupCreatedEventType ??
            throw new InvalidOperationException("The GroupCreatedEventType was not initialized.");
        public NodeId ForeignGroupCreatedEventType => nodeManager?.ForeignGroupCreatedEventType ??
            throw new InvalidOperationException("The foreign GroupCreatedEventType was not initialized.");
        public NodeId GroupType => nodeManager?.GroupType ??
            throw new InvalidOperationException("The GroupType was not initialized.");
        public NodeId GroupCollectionType => nodeManager?.GroupCollectionType ??
            throw new InvalidOperationException("The GroupCollectionType was not initialized.");
        public NodeId MetadataResourceType => nodeManager?.MetadataResourceType ??
            throw new InvalidOperationException("The MetadataResourceType was not initialized.");
        public NodeId MetadataResourceNode => nodeManager?.MetadataResourceNode ??
            throw new InvalidOperationException("The MetadataResource was not initialized.");
        public NodeId VersionedResourceType => nodeManager?.VersionedResourceType ??
            throw new InvalidOperationException("The VersionedResourceType was not initialized.");
        public NodeId ResourceVersionsType => nodeManager?.ResourceVersionsType ??
            throw new InvalidOperationException("The ResourceVersionsType was not initialized.");
        public NodeId VersionNode => nodeManager?.VersionNode ??
            throw new InvalidOperationException("The Version was not initialized.");
        public NodeId WriteProbe => writeProbe.IsNull
            ? throw new InvalidOperationException("The WriteProbe was not initialized.")
            : writeProbe;
        public NodeId DocumentFile => nodeManager?.DocumentFile ??
            throw new InvalidOperationException("The DocumentFile was not initialized.");
        public NodeId DocumentVersionFile => nodeManager?.DocumentVersionFile ??
            throw new InvalidOperationException("The DocumentVersionFile was not initialized.");
        public NodeId GroupNode => nodeManager?.GroupNode ??
            throw new InvalidOperationException("The GroupNode was not initialized.");
        public NodeId LabelsNode => nodeManager?.LabelsNode ??
            throw new InvalidOperationException("The LabelsNode was not initialized.");
        public NodeId MetaLabelsNode => nodeManager?.MetaLabelsNode ??
            throw new InvalidOperationException("The MetaLabels node was not initialized.");
        public int DeleteInvocations => nodeManager?.DeleteInvocations ?? 0;
        public uint? DeleteExpectedEpoch => nodeManager?.DeleteExpectedEpoch;
        public int AttributeMethodInvocations => nodeManager?.AttributeMethodInvocations ?? 0;
        public bool BlockSubscriptionDeletion { get; set; }
        public StatusCode? NextSubscriptionDeletionFailure { get; set; }
        public StatusCode? NextMonitoredItemCreationFailure { get; set; }
        public StatusCode? NextMonitoredItemStatus { get; set; }
        public ExtensionObject? NextMonitoredItemFilterResult { get; set; }
        public StatusCode? NextPublishingModeFailure { get; set; }
        public StatusCode? NextPublishingModeStatus { get; set; }
        public int PublishingModeStatusesRemaining { get; set; }
        public int PublishingModeRequests { get; private set; }
        public bool BlockMonitoredItemCreation { get; set; }
        public TaskCompletionSource MonitoredItemCreationEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueMonitoredItemCreation { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockSubscriptionCreationResponse { get; set; }
        public TaskCompletionSource SubscriptionCreationEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueSubscriptionCreation { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private uint? blockedPublishSubscriptionId;
        private int blockPublishResponse;
        private long blockedKeepAliveSubscriptionId;
        private int nextUnavailableEventField = -1;
        private long nextEventSubscriptionId;
        private long nextCreatedSubscriptionId;
        private int fastKeepAliveForNextSubscription;
        public TaskCompletionSource PublishResponseEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinuePublishResponse { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource KeepAliveResponseEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueKeepAliveResponses { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public uint? UnexpectedDeletionSubscriptionId { get; set; }
        public TaskCompletionSource UnexpectedDeletionEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SubscriptionDeletionEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<(uint SubscriptionId, uint Sequence)> firstEvent =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<(SubscriptionAcknowledgement, StatusCode)> EventAcknowledged { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public (uint SubscriptionId, NodeId Node, uint Attribute, MonitoringMode Mode, bool HasEventFilter) EventMonitor { get; private set; }
        public TaskCompletionSource ContinueSubscriptionDeletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int subscriptionDeletionRequests;
        public int SubscriptionDeletionRequests => Volatile.Read(ref subscriptionDeletionRequests);
        private int subscriptionCreationRequests;
        public int SubscriptionCreationRequests => Volatile.Read(ref subscriptionCreationRequests);
        public bool BlockSessionActivation { get; set; }
        public TaskCompletionSource SessionActivationEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueSessionActivation { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public NodeId? ExpectedSubscriptionDeletionToken { get; set; }
        public bool InspectedSubscriptionDeletion { get; private set; }
        public bool SubscriptionDeletionUsedExpectedToken { get; private set; }

        public ValueTask InvalidateSessionAsync(NodeId sessionId, CancellationToken cancellationToken) =>
            CurrentInstance.CloseSessionAsync(null!, sessionId, false, cancellationToken);
        public bool HasSubscription(uint subscriptionId) =>
            CurrentInstance.SubscriptionManager.TryGetSubscription(subscriptionId, out _);
        public IReadOnlyList<uint> SubscriptionIds =>
            CurrentInstance.SubscriptionManager.GetSubscriptions().Select(static item => item.Id).ToArray();

        public void BlockPublishResponse(uint subscriptionId)
        {
            blockedPublishSubscriptionId = subscriptionId;
            Volatile.Write(ref blockPublishResponse, 1);
        }

        public void BlockKeepAliveResponses(uint subscriptionId) =>
            Interlocked.Exchange(ref blockedKeepAliveSubscriptionId, subscriptionId);

        public void MakeNextEventFieldUnavailable(int index) => Volatile.Write(ref nextUnavailableEventField, index);
        public void OverrideNextEventSubscriptionId(uint id) => Interlocked.Exchange(ref nextEventSubscriptionId, id);
        public void OverrideNextCreatedSubscriptionId(uint id) =>
            Interlocked.Exchange(ref nextCreatedSubscriptionId, id);

        public void ReuseNextSubscriptionId(uint id)
        {
            if (CurrentInstance.SubscriptionManager is not SubscriptionManager manager)
            {
                throw new InvalidOperationException("The SDK Subscription ID counter is unavailable.");
            }
            LastSubscriptionId(manager) = checked(id - 1);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_lastSubscriptionId")]
        private static extern ref uint LastSubscriptionId(SubscriptionManager manager);

        public void RequestFastKeepAliveForNextSubscription() =>
            Volatile.Write(ref fastKeepAliveForNextSubscription, 1);

        public override async ValueTask<PublishResponse> PublishAsync(
            SecureChannelContext secureChannelContext, RequestHeader? requestHeader,
            ArrayOf<SubscriptionAcknowledgement> subscriptionAcknowledgements, RequestLifetime requestLifetime)
        {
            var response = await base.PublishAsync(
                secureChannelContext, requestHeader, subscriptionAcknowledgements, requestLifetime);
            if (firstEvent.Task.IsCompletedSuccessfully && !EventAcknowledged.Task.IsCompleted)
            {
                var sent = await firstEvent.Task;
                for (var index = 0; index < subscriptionAcknowledgements.Count; index++)
                {
                    var acknowledgement = subscriptionAcknowledgements[index];
                    if (acknowledgement.SubscriptionId == sent.SubscriptionId && acknowledgement.SequenceNumber == sent.Sequence)
                    {
                        EventAcknowledged.TrySetResult((acknowledgement, response.Results[index]));
                    }
                }
            }
            foreach (var notification in response.NotificationMessage.NotificationData)
            {
                if (!notification.TryGetValue<EventNotificationList>(out var eventList))
                {
                    continue;
                }
                firstEvent.TrySetResult((response.SubscriptionId, response.NotificationMessage.SequenceNumber));
                var overrideId = Interlocked.Exchange(ref nextEventSubscriptionId, 0);
                if (overrideId != 0)
                {
                    response.SubscriptionId = checked((uint)overrideId);
                }
                foreach (var eventFields in eventList.Events)
                {
                    var index = Volatile.Read(ref nextUnavailableEventField);
                    if (index < 0 || Interlocked.CompareExchange(ref nextUnavailableEventField, -1, index) != index)
                    {
                        continue;
                    }
                    var fields = eventFields.EventFields.ToArray() ??
                        throw new InvalidOperationException("The event notification has no fields.");
                    fields[index] = new Variant(StatusCodes.BadUserAccessDenied);
                    eventFields.EventFields = new ArrayOf<Variant>(fields);
                }
            }
            if (response.SubscriptionId == blockedPublishSubscriptionId &&
                response.NotificationMessage.NotificationData.Count > 0 &&
                Interlocked.Exchange(ref blockPublishResponse, 0) == 1)
            {
                PublishResponseEntered.TrySetResult();
                await ContinuePublishResponse.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            if (response.SubscriptionId == Interlocked.Read(ref blockedKeepAliveSubscriptionId) &&
                response.NotificationMessage.NotificationData.Count == 0)
            {
                KeepAliveResponseEntered.TrySetResult();
                await ContinueKeepAliveResponses.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            return response;
        }

        public override ValueTask<DeleteSubscriptionsResponse> DeleteSubscriptionsAsync(
            SecureChannelContext secureChannelContext, RequestHeader? requestHeader,
            ArrayOf<uint> subscriptionIds, RequestLifetime requestLifetime)
        {
            if (UnexpectedDeletionSubscriptionId is { } watched && subscriptionIds.Contains(watched))
            {
                UnexpectedDeletionEntered.TrySetResult();
            }
            if (ExpectedSubscriptionDeletionToken is { } expected)
            {
                InspectedSubscriptionDeletion = true;
                SubscriptionDeletionUsedExpectedToken = requestHeader?.AuthenticationToken == expected;
            }
            return base.DeleteSubscriptionsAsync(secureChannelContext, requestHeader, subscriptionIds,
                requestLifetime);
        }

        public override async ValueTask<CreateSubscriptionResponse> CreateSubscriptionAsync(
            SecureChannelContext secureChannelContext, RequestHeader? requestHeader,
            double requestedPublishingInterval, uint requestedLifetimeCount, uint requestedMaxKeepAliveCount,
            uint maxNotificationsPerPublish, bool publishingEnabled, byte priority, RequestLifetime requestLifetime)
        {
            Interlocked.Increment(ref subscriptionCreationRequests);
            if (Interlocked.Exchange(ref fastKeepAliveForNextSubscription, 0) == 1)
            {
                requestedPublishingInterval = 10;
                requestedMaxKeepAliveCount = 1;
            }
            var response = await base.CreateSubscriptionAsync(secureChannelContext, requestHeader,
                requestedPublishingInterval, requestedLifetimeCount, requestedMaxKeepAliveCount,
                maxNotificationsPerPublish, publishingEnabled, priority, requestLifetime);
            var overrideId = Interlocked.Exchange(ref nextCreatedSubscriptionId, 0);
            if (overrideId != 0)
            {
                response.SubscriptionId = checked((uint)overrideId);
            }
            if (BlockSubscriptionCreationResponse)
            {
                BlockSubscriptionCreationResponse = false;
                SubscriptionCreationEntered.TrySetResult();
                await ContinueSubscriptionCreation.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            return response;
        }

        public override async ValueTask<CreateMonitoredItemsResponse> CreateMonitoredItemsAsync(
            SecureChannelContext secureChannelContext, RequestHeader? requestHeader, uint subscriptionId,
            TimestampsToReturn timestampsToReturn, ArrayOf<MonitoredItemCreateRequest> itemsToCreate,
            RequestLifetime requestLifetime)
        {
            var response = await base.CreateMonitoredItemsAsync(secureChannelContext, requestHeader, subscriptionId,
                timestampsToReturn, itemsToCreate, requestLifetime);
            if (itemsToCreate.Count == 1)
            {
                var item = itemsToCreate[0];
                EventMonitor = (subscriptionId, item.ItemToMonitor.NodeId, item.ItemToMonitor.AttributeId,
                    item.MonitoringMode, item.RequestedParameters.Filter.TryGetValue<EventFilter>(out _));
            }
            if (NextMonitoredItemStatus is { } status)
            {
                NextMonitoredItemStatus = null;
                response.Results[0].StatusCode = status;
            }
            if (NextMonitoredItemFilterResult is { } filterResult)
            {
                NextMonitoredItemFilterResult = null;
                response.Results[0].FilterResult = filterResult;
            }
            return response;
        }

        public override async ValueTask<SetPublishingModeResponse> SetPublishingModeAsync(
            SecureChannelContext secureChannelContext, RequestHeader? requestHeader, bool publishingEnabled,
            ArrayOf<uint> subscriptionIds, RequestLifetime requestLifetime)
        {
            PublishingModeRequests++;
            var response = await base.SetPublishingModeAsync(secureChannelContext, requestHeader, publishingEnabled,
                subscriptionIds, requestLifetime);
            if (NextPublishingModeStatus is { } status)
            {
                if (--PublishingModeStatusesRemaining == 0)
                {
                    NextPublishingModeStatus = null;
                }
                response.Results = [status];
            }
            return response;
        }

        private int historyReadRequests;
        public int HistoryReadRequests => Volatile.Read(ref historyReadRequests);

        protected override async ValueTask OnRequestValidatedAsync(OperationContext context)
        {
            await base.OnRequestValidatedAsync(context);
            if (context.RequestType == RequestType.HistoryRead)
            {
                Interlocked.Increment(ref historyReadRequests);
            }
            else if (context.RequestType == RequestType.ActivateSession && BlockSessionActivation)
            {
                BlockSessionActivation = false;
                SessionActivationEntered.TrySetResult();
                await ContinueSessionActivation.Task.WaitAsync(TimeSpan.FromSeconds(10));
                throw new ServiceResultException(StatusCodes.BadSessionIdInvalid);
            }
            else if (context.RequestType == RequestType.CreateMonitoredItems)
            {
                if (BlockMonitoredItemCreation)
                {
                    MonitoredItemCreationEntered.TrySetResult();
                    await ContinueMonitoredItemCreation.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                if (NextMonitoredItemCreationFailure is { } creationFailure)
                {
                    NextMonitoredItemCreationFailure = null;
                    throw new ServiceResultException(creationFailure);
                }
            }
            else if (context.RequestType == RequestType.SetPublishingMode &&
                NextPublishingModeFailure is { } publishingFailure)
            {
                NextPublishingModeFailure = null;
                throw new ServiceResultException(publishingFailure);
            }
            else if (context.RequestType == RequestType.DeleteSubscriptions)
            {
                Interlocked.Increment(ref subscriptionDeletionRequests);
                if (NextSubscriptionDeletionFailure is { } failure)
                {
                    NextSubscriptionDeletionFailure = null;
                    throw new ServiceResultException(failure);
                }
                if (BlockSubscriptionDeletion)
                {
                    SubscriptionDeletionEntered.TrySetResult();
                    await ContinueSubscriptionDeletion.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }

        public ValueTask<IReadOnlyList<BaseEventState>> CaptureEventsAsync(
            RegistryEventBatch batch,
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport = null,
            Uri? eventSourceUrl = null,
            CancellationToken cancellationToken = default) =>
            (nodeManager ?? throw new InvalidOperationException("The node manager was not initialized."))
                .CaptureEventsAsync(batch, resolver, onReport, eventSourceUrl, cancellationToken);

        public object? ReadEventField(BaseEventState eventState, string name) =>
            (nodeManager ?? throw new InvalidOperationException("The node manager was not initialized."))
                .ReadEventField(eventState, name);

        public ValueTask<int> DeliverEventBatchesAsync(
            RegistryEngine engine,
            RegistryOperationContext context,
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport = null,
            CancellationToken cancellationToken = default) =>
            (nodeManager ?? throw new InvalidOperationException("The node manager was not initialized."))
                .DeliverEventBatchesAsync(engine, context, resolver, onReport, cancellationToken);

        protected override void OnServerStarted(IServerInternal server)
        {
            base.OnServerStarted(server);
            if (deployment is not null)
            {
                server.IdentityRegistry.Register(new DeploymentTestAuthenticator(deployment.Password, deployment.OtherPassword));
            }
        }

        protected override IMasterNodeManager CreateMasterNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration)
        {
            if (extraNamespace)
            {
                server.NamespaceUris.GetIndexOrAppend("urn:xregistry:integration:namespace-padding");
            }
            var factory = new IntegrationNodeManagerFactory(
                deployment is not null,
                (factoryServer, factoryConfiguration) =>
                {
                    nodeManager = new IntegrationNodeManager(
                        factoryServer, factoryConfiguration, externalServerApplicationUri, alternateModelLayout,
                        useNamedGroupCollection, includeResourceMetaExtensions, includeResourceIdCollision,
                        includeFileNamedExtension, includeDataVariableDecoys, useCustomHasPropertySubtype,
                        includeConditionalModel, includeWildcardExtensions, includeResourceUrlPair,
                        includePublicationChannel, deployment) { ConfigureEvents = ConfigureEvents };
                    registryType = nodeManager.RegistryType;
                    writeProbe = nodeManager.WriteProbe;
                    return nodeManager.ToAsyncNodeManager();
                });
            return new MasterNodeManager(server, configuration, null, [factory]);
        }

        private sealed class IntegrationNodeManagerFactory(
            bool includeDeploymentNamespace,
            Func<IServerInternal, ApplicationConfiguration, IAsyncNodeManager> create)
            : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => includeDeploymentNamespace
                ? [InProcessRegistryServer.NamespaceUri, CompanionNamespaceUri, OpcUaDeploymentAddressSpace.NamespaceUri]
                : [InProcessRegistryServer.NamespaceUri, CompanionNamespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                IServerInternal server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default) =>
                ValueTask.FromResult(create(server, configuration));
        }
    }

    private sealed class IntegrationNodeManager : CustomNodeManager2, ICallAsyncNodeManager
    {
        public volatile string? MetadataView = "full";
        private readonly List<OpcUaRegistryLayout> _layouts = [];

        protected override ServiceResult SubscribeToEvents(ServerSystemContext context, NodeState source,
            IEventMonitoredItem monitoredItem, bool unsubscribe)
        {
            var result = base.SubscribeToEvents(context, source, monitoredItem, unsubscribe);
            if (!unsubscribe && ServiceResult.IsGood(result)) { deployment?.ObserveItem?.Invoke(monitoredItem); }
            return result;
        }

        public override void SessionClosing(OperationContext context, NodeId sessionId, bool deleteSubscriptions)
        {
            foreach (var layout in _layouts) { layout.CloseSession(sessionId); }
            deployment?.Documents?.CloseSession(SystemContext, sessionId);
            base.SessionClosing(context, sessionId, deleteSubscriptions);
        }
        public Action<ISystemContext, BaseObjectState, ushort>? ConfigureEvents { get; init; }
        private const string SpecVersion = "1.0";
        private const string ModelJson =
            """{"groups":{"teams":{"singular":"team","attributes":{"region":{"type":"string","required":true}},"resources":{"schemas":{"singular":"schema","hasdocument":true},"metadata":{"singular":"metadata","hasdocument":false,"maxversions":1},"versioned":{"singular":"versioned","hasdocument":true,"maxversions":1}}}}}""";
        private const string ModelWithResourceMetaExtensionsJson =
            """{"groups":{"teams":{"singular":"team","attributes":{"region":{"type":"string","required":true}},"resources":{"schemas":{"singular":"schema","hasdocument":true,"attributes":{"policy":"string","metapolicy":"string"},"metaattributes":{"policy":"string"}}}}}}""";
        private const string ModelWithFileNamedExtensionJson =
            """{"groups":{"teams":{"singular":"team","attributes":{"region":{"type":"string","required":true}},"resources":{"schemas":{"singular":"schema","hasdocument":true,"attributes":{"size":{"type":"string","required":true}}}}}}}""";
        private const string ModelWithConditionalDefaultJson =
            """{"groups":{"teams":{"singular":"team","attributes":{"region":{"type":"string","required":true}},"resources":{"schemas":{"singular":"schema","hasdocument":true,"attributes":{"isdefault":{"ifvalues":{"true":{"siblingattributes":{"size":{"type":"string","required":true}}}}}}}}}}}""";
        private const string ModelWithWildcardExtensionsJson =
            """{"attributes":{"*":"string"},"groups":{"teams":{"singular":"team","attributes":{"region":"string","*":"string"},"resources":{"schemas":{"singular":"schema","hasdocument":true,"attributes":{"*":"string"},"metaattributes":{"*":"string"}}}}}}""";
        private const string AlternateModelJson =
            """{"groups":{"departments":{"singular":"department","attributes":{"region":{"type":"string","required":true}},"resources":{"metadata":{"singular":"metadata","hasdocument":false,"maxversions":1},"artifacts":{"singular":"artifact","hasdocument":true,"maxversions":1}}}}}""";
        private const string AlternatePublicationModelJson =
            """{"groups":{"departments":{"singular":"department","attributes":{"region":{"type":"string","required":true}},"resources":{"metadata":{"singular":"metadata","hasdocument":false,"maxversions":1},"artifacts":{"singular":"artifact","hasdocument":true,"maxversions":1},"channels":{"singular":"channel","hasdocument":false,"maxversions":1,"metaattributes":{"scope":"uri","head":{"type":"object","attributes":{"reference":"any","digest":"string","size":"uinteger"}}}}}}}}""";
        private readonly IServerInternal server;
        private readonly Dictionary<uint, MemoryStream> openFiles = [];
        private readonly string? externalServerApplicationUri;
        private readonly bool alternateModelLayout;
        private readonly bool useNamedGroupCollection;
        private readonly bool includeResourceMetaExtensions;
        private readonly bool includeResourceIdCollision;
        private readonly bool includeFileNamedExtension;
        private readonly bool includeDataVariableDecoys;
        private readonly bool useCustomHasPropertySubtype;
        private readonly bool includeConditionalModel;
        private readonly bool includeWildcardExtensions;
        private readonly bool includeResourceUrlPair;
        private readonly bool includePublicationChannel;
        private readonly DeploymentFixture? deployment;
        private BaseObjectState? registryRoot;
        private readonly Dictionary<string, byte[]> documentContents = new(StringComparer.Ordinal);
        private FileState? createdDocumentResource;
        private uint nextFileHandle;
        public int DeleteInvocations { get; private set; }
        public uint? DeleteExpectedEpoch { get; private set; }
        public int AttributeMethodInvocations { get; private set; }

        async ValueTask ICallAsyncNodeManager.CallAsync(OperationContext context, ArrayOf<CallMethodRequest> methodsToCall,
            IList<CallMethodResult> results, IList<ServiceResult> errors, CancellationToken cancellationToken)
        {
            if (deployment is not null)
            {
                await CallAsync(context, methodsToCall, results, errors, cancellationToken);
                if ((methodsToCall.ToArray() ?? []).Any(request => request.MethodId.TryGetValue(out string? identifier) &&
                        identifier == "Registry.Deployment.Commit"))
                {
                    await deployment.CommitReply.ObserveAsync();
                }
                return;
            }
            Call(context, methodsToCall, results, errors);
        }

        public IntegrationNodeManager(
            IServerInternal server,
            ApplicationConfiguration configuration,
            string? externalServerApplicationUri,
            bool alternateModelLayout,
            bool useNamedGroupCollection,
            bool includeResourceMetaExtensions,
            bool includeResourceIdCollision,
            bool includeFileNamedExtension,
            bool includeDataVariableDecoys,
            bool useCustomHasPropertySubtype,
            bool includeConditionalModel,
            bool includeWildcardExtensions,
            bool includeResourceUrlPair,
            bool includePublicationChannel, DeploymentFixture? deployment)
            : base(server, configuration, deployment is null
                ? [InProcessRegistryServer.NamespaceUri, CompanionNamespaceUri]
                : [InProcessRegistryServer.NamespaceUri, CompanionNamespaceUri, OpcUaDeploymentAddressSpace.NamespaceUri])
        {
            this.server = server;
            this.externalServerApplicationUri = externalServerApplicationUri;
            this.alternateModelLayout = alternateModelLayout;
            this.useNamedGroupCollection = useNamedGroupCollection;
            this.includeResourceMetaExtensions = includeResourceMetaExtensions;
            this.includeResourceIdCollision = includeResourceIdCollision;
            this.includeFileNamedExtension = includeFileNamedExtension;
            this.includeDataVariableDecoys = includeDataVariableDecoys;
            this.useCustomHasPropertySubtype = useCustomHasPropertySubtype;
            this.includeConditionalModel = includeConditionalModel;
            this.includeWildcardExtensions = includeWildcardExtensions;
            this.includeResourceUrlPair = includeResourceUrlPair;
            this.includePublicationChannel = includePublicationChannel;
            this.deployment = deployment;
        }

        public NodeId RegistryType => new("RegistryType", NamespaceIndex);
        public NodeId RegistryUpdatedEventType => new("RegistryUpdatedEventType", EventNamespaceIndex);
        public NodeId GroupCreatedEventType => new("GroupCreatedEventType", EventNamespaceIndex);
        public NodeId ForeignGroupCreatedEventType => new("VendorGroupCreatedEventType", NamespaceIndex);
        private ushort EventNamespaceIndex => NamespaceIndexes[1];
        public BaseObjectState RegistryRootState => registryRoot ??
            throw new InvalidOperationException("The Registry root was not initialized.");
        public NodeId GroupType =>
            new(alternateModelLayout ? "MappedTeamGroupType" : "TeamGroupType", NamespaceIndex);
        public NodeId GroupCollectionType => new("GroupCollectionType", NamespaceIndex);
        public NodeId MetadataResourceType =>
            new(alternateModelLayout ? "MappedMetadataResourceType" : "MetadataResourceType", NamespaceIndex);
        public NodeId MetadataResourceNode => new("Registry.MetadataResource", NamespaceIndex);
        public NodeId VersionedResourceType =>
            new(alternateModelLayout ? "MappedVersionedResourceType" : "VersionedResourceType", NamespaceIndex);
        public NodeId ResourceVersionsType =>
            new(alternateModelLayout ? "MappedResourceVersionsType" : "ResourceVersionsType", NamespaceIndex);
        public NodeId VersionedResourceNode => new("Registry.VersionedResource", NamespaceIndex);
        public NodeId VersionNode => new("Registry.VersionedResource.Versions.v1", NamespaceIndex);
        public NodeId WriteProbe => new("Registry.WriteProbe", NamespaceIndex);
        public NodeId DocumentFile => new("Registry.Document", NamespaceIndex);
        public NodeId DocumentVersionFile => new("Registry.Document.Versions.v1", NamespaceIndex);
        public NodeId GroupNode => new("Registry.Group", NamespaceIndex);
        public NodeId LabelsNode => new("Registry.Group.Labels", NamespaceIndex);
        public NodeId MetaLabelsNode => new("Registry.Group.MetaLabels", NamespaceIndex);

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            base.CreateAddressSpace(externalReferences);

            var registryType = new BaseObjectTypeState()
            {
                NodeId = RegistryType,
                BrowseName = new QualifiedName("RegistryType", NamespaceIndex),
                DisplayName = new LocalizedText("RegistryType"),
                IsAbstract = false,
            };
            registryType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType);
            var customHasProperty = new ReferenceTypeState
            {
                NodeId = new NodeId("CustomHasProperty", NamespaceIndex),
                BrowseName = new QualifiedName("CustomHasProperty", NamespaceIndex),
                DisplayName = new LocalizedText("CustomHasProperty"),
                InverseName = new LocalizedText("CustomPropertyOf"),
                SuperTypeId = ReferenceTypeIds.HasProperty,
                IsAbstract = false,
                Symmetric = false,
            };
            customHasProperty.AddReference(ReferenceTypeIds.HasSubtype, true, ReferenceTypeIds.HasProperty);
            var registryEventType = new BaseObjectTypeState()
            {
                NodeId = new NodeId("XRegistryEventType", EventNamespaceIndex),
                BrowseName = new QualifiedName("XRegistryEventType", EventNamespaceIndex),
                DisplayName = new LocalizedText("XRegistryEventType"),
                IsAbstract = true,
            };
            registryEventType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseEventType);
            BaseObjectTypeState CreateEventType(string name, BaseObjectTypeState? declaringType = null)
            {
                var eventType = new BaseObjectTypeState()
                {
                    NodeId = new NodeId(name, EventNamespaceIndex),
                    BrowseName = new QualifiedName(name, EventNamespaceIndex),
                    DisplayName = new LocalizedText(name),
                    IsAbstract = false,
                };
                eventType.AddReference(ReferenceTypeIds.HasSubtype, true, registryEventType.NodeId);
                AddEventField(eventType, "SourceUrl", DataTypeIds.String);
                AddEventField(eventType, "Subject", DataTypeIds.String);
                AddEventField(eventType, "Epoch", DataTypeIds.UInt32);
                AddEventField(eventType, "MetaEpoch", DataTypeIds.UInt32);
                AddEventField(eventType, "Changed", DataTypeIds.String, ValueRanks.OneDimension);
                AddEventField(eventType, "TxId", DataTypeIds.String);
                (declaringType ?? registryType).AddReference(ReferenceTypeIds.GeneratesEvent, false, eventType.NodeId);
                return eventType;
            }
            var registryUpdatedEventType = CreateEventType("RegistryUpdatedEventType");
            var groupCreatedEventType = CreateEventType("GroupCreatedEventType");
            var foreignGroupCreatedEventType = new BaseObjectTypeState()
            {
                NodeId = ForeignGroupCreatedEventType,
                BrowseName = new QualifiedName("GroupCreatedEventType", NamespaceIndex),
                DisplayName = new LocalizedText("GroupCreatedEventType"),
                IsAbstract = false,
            };
            foreignGroupCreatedEventType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseEventType);
            registryType.AddReference(ReferenceTypeIds.GeneratesEvent, false, foreignGroupCreatedEventType.NodeId);

            NodeId CompanionBase(string name, NodeId parent)
            {
                var declaration = new BaseObjectTypeState
                {
                    NodeId = new NodeId(name, EventNamespaceIndex),
                    BrowseName = new QualifiedName(name, EventNamespaceIndex),
                    DisplayName = new LocalizedText(name),
                    SuperTypeId = parent,
                    IsAbstract = true
                };
                declaration.AddReference(ReferenceTypeIds.HasSubtype, true, declaration.SuperTypeId);
                AddPredefinedNode(SystemContext, declaration);
                return declaration.NodeId;
            }
            var groupType = new BaseObjectTypeState()
            {
                NodeId = GroupType,
                SuperTypeId = CompanionBase("GroupType", ObjectTypeIds.FolderType),
                BrowseName = new QualifiedName(GroupType.IdentifierAsString, NamespaceIndex),
                DisplayName = new LocalizedText(GroupType.IdentifierAsString),
                IsAbstract = false,
            };
            groupType.AddReference(ReferenceTypeIds.HasSubtype, true, groupType.SuperTypeId);
            var groupCollectionType = new BaseObjectTypeState()
            {
                NodeId = GroupCollectionType,
                BrowseName = new QualifiedName("GroupCollectionType", NamespaceIndex),
                DisplayName = new LocalizedText("GroupCollectionType"),
                IsAbstract = false,
            };
            groupCollectionType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType);
            var resourceCollectionType = new BaseObjectTypeState
            {
                NodeId = new NodeId("ResourceCollectionType", NamespaceIndex),
                BrowseName = new QualifiedName("ResourceCollectionType", NamespaceIndex),
                DisplayName = new LocalizedText("ResourceCollectionType")
            };
            resourceCollectionType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType);
            var domainCollectionType = new BaseObjectTypeState()
            {
                NodeId = new NodeId("DomainGroupCollectionType", NamespaceIndex),
                BrowseName = new QualifiedName("DomainGroupCollectionType", NamespaceIndex),
                DisplayName = new LocalizedText("DomainGroupCollectionType"),
                IsAbstract = false,
            };
            domainCollectionType.AddReference(ReferenceTypeIds.HasSubtype, true, groupCollectionType.NodeId);

            var metadataResourceType = new BaseObjectTypeState()
            {
                NodeId = MetadataResourceType,
                BrowseName = new QualifiedName(MetadataResourceType.IdentifierAsString, NamespaceIndex),
                DisplayName = new LocalizedText(MetadataResourceType.IdentifierAsString),
                IsAbstract = false,
            };
            metadataResourceType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType);
            var versionedResourceType = new BaseObjectTypeState()
            {
                NodeId = VersionedResourceType,
                BrowseName = new QualifiedName(VersionedResourceType.IdentifierAsString, NamespaceIndex),
                DisplayName = new LocalizedText(VersionedResourceType.IdentifierAsString),
                IsAbstract = false,
            };
            versionedResourceType.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.FileType);
            var resourceVersionsType = new BaseObjectTypeState()
            {
                NodeId = ResourceVersionsType,
                SuperTypeId = CompanionBase("ResourceVersionsType", ObjectTypeIds.BaseObjectType),
                BrowseName = new QualifiedName(ResourceVersionsType.IdentifierAsString, NamespaceIndex),
                DisplayName = new LocalizedText(ResourceVersionsType.IdentifierAsString),
                IsAbstract = false,
            };
            resourceVersionsType.AddReference(ReferenceTypeIds.HasSubtype, true, resourceVersionsType.SuperTypeId);

            var root = new BaseObjectState(null)
            {
                NodeId = new NodeId("Registry", NamespaceIndex),
                BrowseName = new QualifiedName("Registry", NamespaceIndex),
                DisplayName = new LocalizedText("Registry"),
                TypeDefinitionId = registryType.NodeId,
                EventNotifier = ConfigureEvents is null ? EventNotifiers.SubscribeToEvents : (byte)0,
            };
            root.AddReference(ReferenceTypeIds.HasTypeDefinition, false, registryType.NodeId);
            if (ConfigureEvents is null) { root.AddReference(ReferenceTypeIds.HasNotifier, true, ObjectIds.Server); }
            root.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
            var specVersion = PropertyState<string>.With<VariantBuilder>(root, SpecVersion);
            specVersion.NodeId = new NodeId("Registry.SpecVersion", NamespaceIndex);
            specVersion.BrowseName = new QualifiedName("SpecVersion", NamespaceIndex);
            specVersion.DisplayName = new LocalizedText("SpecVersion");
            specVersion.ReferenceTypeId = useCustomHasPropertySubtype
                ? customHasProperty.NodeId : ReferenceTypeIds.HasProperty;
            specVersion.TypeDefinitionId = VariableTypeIds.PropertyType;
            specVersion.DataType = DataTypeIds.String;
            specVersion.ValueRank = ValueRanks.Scalar;
            root.AddChild(specVersion);
            if (includeDataVariableDecoys)
            {
                AddDataVariable(root, "SpecVersion", "invalid-version");
            }
            AddGroupProperty(root, "RegistryId", "registry-a", DataTypeIds.String);
            AddGroupProperty(root, "Xid", "/", DataTypeIds.String);
            AddGroupProperty(root, "Epoch", 1u, DataTypeIds.UInt32);
            AddGroupProperty(root, "CreatedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(root, "ModifiedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(root, "Name", "Integration Registry", DataTypeIds.String);
            if (includeWildcardExtensions)
            {
                AddGroupProperty(root, "VendorCode", "registry-vendor", DataTypeIds.String);
                AddGroupProperty(root, "EventSourceUrl", InProcessRegistryServer.EventSourceUrl, DataTypeIds.String);
                var domainEventSource = new BaseDataVariableState(root)
                {
                    NodeId = new NodeId("Registry.DomainEventSourceUrl", NamespaceIndex),
                    BrowseName = new QualifiedName("EventSourceUrl", EventNamespaceIndex),
                    DisplayName = new LocalizedText("EventSourceUrl"),
                    ReferenceTypeId = ReferenceTypeIds.HasProperty,
                    TypeDefinitionId = VariableTypeIds.PropertyType,
                    DataType = DataTypeIds.String,
                    ValueRank = ValueRanks.Scalar,
                    Value = new Variant("domain-value")
                };
                root.AddChild(domainEventSource);
            }
            var writeProbe = PropertyState<string>.With<VariantBuilder>(root, "before");
            writeProbe.NodeId = WriteProbe;
            writeProbe.BrowseName = new QualifiedName("WriteProbe", NamespaceIndex);
            writeProbe.DisplayName = new LocalizedText("WriteProbe");
            writeProbe.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            writeProbe.TypeDefinitionId = VariableTypeIds.PropertyType;
            writeProbe.DataType = DataTypeIds.String;
            writeProbe.ValueRank = ValueRanks.Scalar;
            writeProbe.AccessLevel = AccessLevels.CurrentReadOrWrite;
            writeProbe.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            root.AddChild(writeProbe);
            AddMethod(root, "Delete",
                [CreateArgument("expectedEpoch", DataTypeIds.UInt32)],
                [],
                (_, _, inputs, _) =>
                {
                    if (inputs.Count != 1 || !inputs[0].TryGetValue(out uint expectedEpoch))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    DeleteExpectedEpoch = expectedEpoch;
                    DeleteInvocations++;
                    return ServiceResult.Good;
                });
            AddMethod(root, "CreateGroup",
                [CreateArgument("groupId", DataTypeIds.String)],
                [CreateArgument("groupNode", DataTypeIds.NodeId)],
                (_, _, inputs, outputs) =>
                {
                    if (inputs.Count != 1 || !inputs[0].TryGetValue(out string? groupId) || groupId != "team-a")
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    outputs[0] = new Variant(GroupNode);
                    return ServiceResult.Good;
                });
            AddMethod(root, "GetOrCreateGroup",
                [CreateArgument("groupId", DataTypeIds.String)],
                [CreateArgument("groupNode", DataTypeIds.NodeId), CreateArgument("created", DataTypeIds.Boolean)],
                (_, _, inputs, outputs) =>
                {
                    if (inputs.Count != 1 || !inputs[0].TryGetValue(out string? groupId) || groupId != "team-a")
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    outputs[0] = new Variant(GroupNode);
                    outputs[1] = new Variant(true);
                    return ServiceResult.Good;
                });
            var groupParent = new BaseObjectState(root)
            {
                NodeId = new NodeId("Registry.GroupCollection", NamespaceIndex),
                BrowseName = new QualifiedName("domain-view", NamespaceIndex),
                DisplayName = new LocalizedText("domain-view"),
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = useNamedGroupCollection ? domainCollectionType.NodeId : GroupCollectionType,
            };
            groupParent.AddReference(ReferenceTypeIds.HasTypeDefinition, false, groupParent.TypeDefinitionId);
            root.AddChild(groupParent);
            AddGroupProperty(groupParent, "CollectionName",
                alternateModelLayout ? "departments" : "teams", DataTypeIds.String);
            var group = new BaseObjectState(groupParent)
            {
                NodeId = GroupNode,
                BrowseName = new QualifiedName("team-a", NamespaceIndex),
                DisplayName = new LocalizedText("team-a"),
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = GroupType,
            };
            group.AddReference(ReferenceTypeIds.HasTypeDefinition, false, GroupType);
            groupParent.AddChild(group);
            var groupXid = alternateModelLayout ? "/departments/team-a" : "/teams/team-a";
            AddGroupProperty(group, "Xid", groupXid, DataTypeIds.String);
            AddGroupProperty(group, "Epoch", 1u, DataTypeIds.UInt32);
            AddGroupProperty(group, "CreatedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(group, "ModifiedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            if (!useNamedGroupCollection)
            {
                AddGroupProperty(group, "Name", "Team A", DataTypeIds.String);
            }
            AddGroupProperty(group, "Region", "west", DataTypeIds.String);
            if (includeWildcardExtensions)
            {
                AddGroupProperty(group, "VendorCode", "group-vendor", DataTypeIds.String);
                AddGroupProperty(group, "Unrelated", "not-mapped", DataTypeIds.String);
            }
            BaseObjectState AddCollection(string key)
            {
                var folder = new BaseObjectState(group)
                {
                    NodeId = new NodeId($"Registry.Collection.{key}", NamespaceIndex),
                    BrowseName = new QualifiedName($"folder-{key}", NamespaceIndex),
                    DisplayName = new LocalizedText(key),
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    TypeDefinitionId = resourceCollectionType.NodeId
                };
                folder.AddReference(ReferenceTypeIds.HasTypeDefinition, false, resourceCollectionType.NodeId);
                group.AddChild(folder);
                AddGroupProperty(folder, "CollectionName", key, DataTypeIds.String);
                return folder;
            }
            var schemas = AddCollection("schemas");
            var metadataCollection = AddCollection("metadata");
            var metadataResource = new BaseObjectState(metadataCollection)
            {
                NodeId = MetadataResourceNode,
                BrowseName = new QualifiedName("metadata-a", NamespaceIndex),
                DisplayName = new LocalizedText("metadata-a"),
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = MetadataResourceType,
            };
            metadataResource.AddReference(ReferenceTypeIds.HasTypeDefinition, false, MetadataResourceType);
            metadataCollection.AddChild(metadataResource);
            AddGroupProperty(metadataResource, "ResourceId", "metadata-a", DataTypeIds.String);
            AddGroupProperty(metadataResource, "Xid", $"{groupXid}/metadata/metadata-a", DataTypeIds.String);
            if (includeDataVariableDecoys)
            {
                AddDataVariable(metadataResource, "Xid", "/wrong/metadata/identity");
            }
            AddGroupProperty(metadataResource, "Epoch", 1u, DataTypeIds.UInt32);
            AddGroupProperty(metadataResource, "CreatedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(metadataResource, "ModifiedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(metadataResource, "Name", "Metadata A", DataTypeIds.String);
            if (!string.IsNullOrEmpty(externalServerApplicationUri))
            {
                var serverIndex = server.ServerUris.GetIndexOrAppend(externalServerApplicationUri);
                var externalNode = new ExpandedNodeId(
                    MetadataResourceNode, InProcessRegistryServer.NamespaceUri, serverIndex);
                AddGroupProperty(metadataResource, "ExternalReference",
                    new Variant(externalNode), DataTypeIds.ExpandedNodeId);
            }
            AddReadOnlyFile(metadataResource,
                new NodeId("Registry.MetadataResource.Metadata", NamespaceIndex), "Metadata", "{}"u8.ToArray());
            if (includePublicationChannel)
            {
                var channelType = new BaseObjectTypeState
                {
                    NodeId = new NodeId(ChannelMetadataType, NamespaceIndex),
                    BrowseName = new QualifiedName(ChannelMetadataType, NamespaceIndex),
                    DisplayName = new LocalizedText(ChannelMetadataType),
                    IsAbstract = false,
                };
                channelType.AddReference(ReferenceTypeIds.HasSubtype, true, metadataResourceType.NodeId);
                AddPredefinedNode(SystemContext, channelType);
                var channels = AddCollection("channels");
                var channel = new BaseObjectState(channels)
                {
                    NodeId = new NodeId("Registry.Channel", NamespaceIndex),
                    BrowseName = new QualifiedName("stable", NamespaceIndex),
                    DisplayName = new LocalizedText("stable"),
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    TypeDefinitionId = channelType.NodeId,
                };
                channel.AddReference(ReferenceTypeIds.HasTypeDefinition, false, channelType.NodeId);
                channels.AddChild(channel);
                AddGroupProperty(channel, "ResourceId", "stable", DataTypeIds.String);
                AddGroupProperty(channel, "Xid", $"{groupXid}/channels/stable", DataTypeIds.String);
                AddGroupProperty(channel, "Epoch", 17u, DataTypeIds.UInt32);
                var digest = new string('a', 64);
                var metadata = $$$$"""
                    {"meta":{"scope":"urn:example:release","epoch":17,"head":{
                      "reference":{"registry":{"binding":"http","endpoint":"https://publisher.example.test"},
                        "version":"/publications/team/snapshots/{{{{digest}}}}/versions/manifest"},
                      "digest":"sha256:{{{{digest}}}}","size":10}}}
                    """;
                AddReadOnlyFile(channel, new NodeId("Registry.Channel.Metadata", NamespaceIndex),
                    "Metadata", Encoding.UTF8.GetBytes(metadata));
            }
            var versionedCollection = AddCollection(alternateModelLayout ? "artifacts" : "versioned");
            var versionedResource = new BaseObjectState(versionedCollection)
            {
                NodeId = VersionedResourceNode,
                BrowseName = new QualifiedName("versioned-a", NamespaceIndex),
                DisplayName = new LocalizedText("versioned-a"),
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = VersionedResourceType,
            };
            versionedResource.AddReference(ReferenceTypeIds.HasTypeDefinition, false, VersionedResourceType);
            versionedCollection.AddChild(versionedResource);
            AddResourceCoreProperties(versionedResource,
                $"{groupXid}/{(alternateModelLayout ? "artifacts" : "versioned")}/versioned-a", "Versioned A",
                includePublicationChannel ? "v1" : null);
            if (includePublicationChannel)
            {
                var timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                AddGroupProperty(versionedResource, "MetaEpoch", 1u, DataTypeIds.UInt32);
                AddGroupProperty(versionedResource, "MetaCreatedAt", timestamp, DataTypeIds.DateTime);
                AddGroupProperty(versionedResource, "MetaModifiedAt", timestamp, DataTypeIds.DateTime);
                AddGroupProperty(versionedResource, "MetaReadonly", new Variant(false), DataTypeIds.Boolean);
            }
            var versions = new BaseObjectState(versionedResource)
            {
                NodeId = new NodeId("Registry.VersionedResource.Versions", NamespaceIndex),
                BrowseName = new QualifiedName("Versions", NamespaceIndex),
                DisplayName = new LocalizedText("Versions"),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = ResourceVersionsType,
            };
            versions.AddReference(ReferenceTypeIds.HasTypeDefinition, false, ResourceVersionsType);
            versionedResource.AddChild(versions);
            var version = AddReadOnlyFile(
                versions, VersionNode, "v1", ExpectedVersionDocument, VersionedResourceType);
            AddResourceCoreProperties(version,
                $"{groupXid}/{(alternateModelLayout ? "artifacts" : "versioned")}/versioned-a/versions/v1",
                "Versioned A v1");
            if (includeDataVariableDecoys)
            {
                AddDataVariable(version, "Xid", "/wrong/version/identity");
            }
            AddGroupProperty(version, "ContentType", "application/octet-stream", DataTypeIds.String);
            if (!string.IsNullOrEmpty(externalServerApplicationUri))
            {
                var serverIndex = server.ServerUris.GetIndexOrAppend(externalServerApplicationUri);
                var externalNode = new ExpandedNodeId(
                    VersionNode, InProcessRegistryServer.NamespaceUri, serverIndex);
                AddGroupProperty(version, "ExternalReference",
                    new Variant(externalNode), DataTypeIds.ExpandedNodeId);
            }
            AddMethod(group, "CreateResource",
                [
                    CreateArgument("resourceId", DataTypeIds.String),
                    CreateArgument("versionId", DataTypeIds.String),
                    CreateArgument("requestFileOpen", DataTypeIds.Boolean),
                ],
                [
                    CreateArgument("resourceNode", DataTypeIds.NodeId),
                    CreateArgument("versionId", DataTypeIds.String),
                    CreateArgument("fileHandle", DataTypeIds.UInt32),
                ],
                (_, _, inputs, outputs) =>
                {
                    if (!IsExpectedResourceCall(inputs))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    outputs[0] = new Variant(DocumentVersionFile);
                    outputs[1] = new Variant("v1");
                    outputs[2] = new Variant(inputs[2].TryGetValue(out bool requestOpen) && requestOpen
                        ? OpenDocumentForWrite() : 0u);
                    return ServiceResult.Good;
                });
            AddMethod(group, "GetOrCreateResource",
                [
                    CreateArgument("resourceId", DataTypeIds.String),
                    CreateArgument("versionId", DataTypeIds.String),
                    CreateArgument("requestFileOpen", DataTypeIds.Boolean),
                ],
                [
                    CreateArgument("resourceNode", DataTypeIds.NodeId),
                    CreateArgument("versionId", DataTypeIds.String),
                    CreateArgument("fileHandle", DataTypeIds.UInt32),
                    CreateArgument("created", DataTypeIds.Boolean),
                ],
                (_, _, inputs, outputs) =>
                {
                    if (inputs.Count == 3 &&
                        inputs[0].TryGetValue(out string? resourceId) && resourceId == "new-schema" &&
                        inputs[1].TryGetValue(out string? versionId) && versionId is "" or "v1" &&
                        inputs[2].TryGetValue(out bool requestNewOpen))
                    {
                        var created = createdDocumentResource is null;
                        if (createdDocumentResource is null)
                        {
                            createdDocumentResource = AddDocumentResource(
                                schemas, new NodeId("Registry.CreatedDocument", NamespaceIndex), resourceId, groupXid);
                            AddPredefinedNode(SystemContext, createdDocumentResource);
                        }
                        outputs[0] = new Variant(
                            new NodeId(createdDocumentResource.NodeId.IdentifierAsString + ".Versions.v1", NamespaceIndex));
                        outputs[1] = new Variant("v1");
                        outputs[2] = new Variant(requestNewOpen ? OpenDocumentForWrite(resourceId) : 0u);
                        outputs[3] = new Variant(created);
                        return ServiceResult.Good;
                    }
                    if (!IsExpectedResourceCall(inputs))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    outputs[0] = new Variant(DocumentVersionFile);
                    outputs[1] = new Variant("v1");
                    outputs[2] = new Variant(inputs[2].TryGetValue(out bool requestOpen) && requestOpen
                        ? OpenDocumentForWrite() : 0u);
                    outputs[3] = new Variant(false);
                    return ServiceResult.Good;
                });
            var labels = new BaseObjectState(group)
            {
                NodeId = LabelsNode,
                BrowseName = new QualifiedName("Labels", NamespaceIndex),
                DisplayName = new LocalizedText("Labels"),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = ObjectTypeIds.BaseObjectType,
            };
            labels.AddReference(ReferenceTypeIds.HasTypeDefinition, false, ObjectTypeIds.BaseObjectType);
            group.AddChild(labels);
            if (deployment?.Entities is { } entities)
            {
                foreach (var name in new[] { "AddAttribute", "RemoveAttribute" })
                {
                    var method = new MethodState(labels)
                    {
                        NodeId = new NodeId($"Registry.Group.Labels.{name}", NamespaceIndex),
                        BrowseName = new QualifiedName(name, EventNamespaceIndex),
                        DisplayName = new LocalizedText(name),
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        Executable = true,
                        UserExecutable = true
                    };
                    var key = CreateArgument("Key", DataTypeIds.String);
                    var epoch = CreateArgument("ExpectedEpoch", DataTypeIds.UInt32);
                    method.CreateOrReplaceInputArguments(SystemContext, null).Value = name == "AddAttribute"
                        ? [key, CreateArgument("Value", DataTypeIds.String), epoch] : [key, epoch];
                    entities.Bind(labels.NodeId, RegistryPath.Parse("/teams/team-a"), method);
                    labels.AddChild(method);
                }
            }
            else { AddAttributeMethods(labels); }
            var metaLabels = new BaseObjectState(group)
            {
                NodeId = MetaLabelsNode,
                BrowseName = new QualifiedName("MetaLabels", NamespaceIndex),
                DisplayName = new LocalizedText("MetaLabels"),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
            };
            group.AddChild(metaLabels);
            AddAttributeMethods(metaLabels);
            var modelJson = includeWildcardExtensions ? ModelWithWildcardExtensionsJson
                : includeConditionalModel ? ModelWithConditionalDefaultJson
                : includeFileNamedExtension ? ModelWithFileNamedExtensionJson
                : includeResourceMetaExtensions ? ModelWithResourceMetaExtensionsJson
                : includePublicationChannel ? AlternatePublicationModelJson
                : alternateModelLayout ? AlternateModelJson : ModelJson;
            AddReadOnlyFile(root, new NodeId("Registry.Model", NamespaceIndex), "Model",
                System.Text.Encoding.UTF8.GetBytes(modelJson));
            AddReadOnlyFile(root, new NodeId("Registry.Capabilities", NamespaceIndex), "Capabilities",
                """{"flags":["inline"],"available":{"entities":{"mutable":true},"model":{"mutable":false},"capabilities":{"mutable":false}}}"""u8.ToArray());
            if (includePublicationChannel)
            {
                AddGroupProperty(root, "AuthoredModel", new Variant("{}"), DataTypeIds.String, writable: true);
            }
            var documentResource = AddDocumentResource(schemas, DocumentFile, "schema-a", groupXid);
            if (ConfigureEvents is not null)
            {
                var updated = CreateEventType("VersionUpdatedEventType", versionedResourceType);
                AddPredefinedNode(SystemContext, updated);
                AddPredefinedNode(SystemContext, CreateEventType("RegistryCreatedEventType"));
                AddPredefinedNode(SystemContext, CreateEventType("RegistryDeletedEventType"));
                AddPredefinedNode(SystemContext, CreateEventType("GroupUpdatedEventType", groupType));
                AddPredefinedNode(SystemContext, CreateEventType("GroupDeletedEventType", groupType));
                AddPredefinedNode(SystemContext, CreateEventType("ResourceDeletedEventType", versionedResourceType));
                AddPredefinedNode(SystemContext, CreateEventType("VersionDeletedEventType", versionedResourceType));
                OpcUaRegistryEventSink.LinkNotifier(SystemContext, root, group);
                OpcUaRegistryEventSink.LinkNotifier(SystemContext, group, versionedResource);
                OpcUaRegistryEventSink.LinkNotifier(SystemContext, versionedResource, version);
                OpcUaRegistryEventSink.LinkNotifier(SystemContext, group, metadataResource);
                OpcUaRegistryEventSink.LinkNotifier(SystemContext, group, documentResource);
            }
            if (includeResourceMetaExtensions || includeWildcardExtensions)
            {
                AddResourceProperty(documentResource, "Policy", "version-policy");
                AddResourceProperty(documentResource, "MetaPolicy", "meta-policy");
            }
            if (includeResourceIdCollision)
            {
                AddResourceProperty(documentResource, "SCHEMAID", "schema-a");
            }

            AddPredefinedNode(SystemContext, registryType);
            if (useCustomHasPropertySubtype)
            {
                AddPredefinedNode(SystemContext, customHasProperty);
            }
            AddPredefinedNode(SystemContext, groupType);
            AddPredefinedNode(SystemContext, groupCollectionType);
            AddPredefinedNode(SystemContext, domainCollectionType);
            AddPredefinedNode(SystemContext, resourceCollectionType);
            AddPredefinedNode(SystemContext, metadataResourceType);
            AddPredefinedNode(SystemContext, versionedResourceType);
            AddPredefinedNode(SystemContext, resourceVersionsType);
            if (useNamedGroupCollection)
            {
                BaseObjectTypeState CollectionType(string name)
                {
                    var type = new BaseObjectTypeState
                    {
                        NodeId = new NodeId(name, EventNamespaceIndex),
                        BrowseName = new QualifiedName(name, EventNamespaceIndex),
                        DisplayName = new LocalizedText(name),
                        IsAbstract = false
                    };
                    type.AddReference(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType);
                    AddPredefinedNode(SystemContext, type);
                    return type;
                }
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var revision = new OpcUaEntityRevision(1, now, now);
                var groupsType = CollectionType("GroupCollectionType");
                var resourcesType = CollectionType("ResourceCollectionType");
                var attributesType = CollectionType("AttributesType");
                var snapshotType = new DataTypeState
                {
                    NodeId = new NodeId("CapabilitiesSnapshotDataType", EventNamespaceIndex),
                    BrowseName = new QualifiedName("CapabilitiesSnapshotDataType", EventNamespaceIndex),
                    DisplayName = new LocalizedText("CapabilitiesSnapshotDataType"),
                    SuperTypeId = DataTypeIds.Structure
                };
                var encoding = new BaseObjectState(null)
                {
                    NodeId = new NodeId("SnapshotEncoding", EventNamespaceIndex),
                    BrowseName = new QualifiedName("Default Binary"),
                    DisplayName = new LocalizedText("Default Binary"),
                    TypeDefinitionId = ObjectTypeIds.DataTypeEncodingType
                };
                encoding.AddReference(ReferenceTypeIds.HasEncoding, true, snapshotType.NodeId);
                snapshotType.AddReference(ReferenceTypeIds.HasEncoding, false, encoding.NodeId);
                AddPredefinedNode(SystemContext, snapshotType);
                AddPredefinedNode(SystemContext, encoding);
                if (deployment?.Capabilities is { } writable)
                {
                    var writableLayout = new OpcUaRegistryLayout(SystemContext, RegistryModel.Compile(RegistryJson.Parse("{}")),
                        new NodeId("WritableLayout", NamespaceIndex), RegistryId.Parse("catalog"), "1.0", revision,
                        registryType, groupsType, resourcesType, groupType.SuperTypeId, resourceVersionsType.SuperTypeId,
                        attributesType, writable.Initial, _ => "model", _ => MetadataView,
                        new(snapshotType.NodeId, encoding.NodeId, 20, fields =>
                            Encoding.UTF8.GetBytes("""{"pagination":""" + fields["pagination"].GetRawText() + "}")),
                        writable.Writer);
                    _layouts.Add(writableLayout);
                    AddPredefinedNode(SystemContext, writableLayout.Root);
                }
                foreach (var key in new[] { "SnapshotLayout", "OversizeLayout", "UnavailableLayout" })
                {
                    var capabilities = RegistryJson.Parse("""{"pagination":false,"federation":{"resolution":"producer"}}""");
                    var snapshot = new OpcUaRegistryLayout(SystemContext, RegistryModel.Compile(RegistryJson.Parse("{}")),
                        new NodeId(key, NamespaceIndex), RegistryId.Parse("catalog"), "1.0", revision,
                        registryType, groupsType, resourcesType, groupType.SuperTypeId, resourceVersionsType.SuperTypeId,
                        attributesType, capabilities, _ => "model", _ => MetadataView,
                        new(snapshotType.NodeId, encoding.NodeId, key == "OversizeLayout" ? 19 : 20,
                            fields => key == "UnavailableLayout" ? (ReadOnlyMemory<byte>?)null :
                                Encoding.UTF8.GetBytes("""{"pagination":""" + fields.Single().Value.GetRawText() + "}")));
                    _layouts.Add(snapshot);
                    AddPredefinedNode(SystemContext, snapshot.Root);
                }
                OpcUaRegistryLayout Layout(string id, string model) => new(SystemContext,
                    RegistryModel.Compile(RegistryJson.Parse(model)), new NodeId(id, NamespaceIndex),
                    RegistryId.Parse("catalog"), "1.0", revision, registryType, groupsType, resourcesType,
                    groupType.SuperTypeId, resourceVersionsType.SuperTypeId, attributesType,
                    RegistryJson.Parse(id == "Layout"
                        ? """{"flags":["inline"],"xregistrydotnetexternaldocuments":"locator-only"}"""
                        : """{"flags":["inline"]}"""), _ => "model", _ => "capabilities",
                    collectionReference: (owner, key) => id == "DomainLayout" && key == "teams"
                        ? ReferenceTypeIds.HasComponent : null);
                var empty = Layout("EmptyLayout", "{}");
                _layouts.Add(empty);
                AddPredefinedNode(SystemContext, empty.Root);
                var domain = Layout("DomainLayout", DomainModel);
                domain.AddGroup("teams", RegistryId.Parse("visible"), groupType, revision);
                domain.AddGroup("partners", RegistryId.Parse("view"), groupType, revision);
                const string target = "/teams/visible/schemas/Target";
                const string aliases = "/partners/view/schemas/";
                domain.AddDocumentResource(RegistryPath.Parse(target + "/versions/current"), versionedResourceType,
                    resourceVersionsType, revision, revision, true, "latest"u8.ToArray(), _ => MetadataView, _ => MetadataView);
                domain.AddRetainedVersion(RegistryPath.Parse(target + "/versions/old"), revision, "original"u8.ToArray(),
                    _ => MetadataView);
                foreach (var (id, destination) in new[] { ("alias", target), ("hidden", target),
                    ("missing", "/teams/visible/schemas/target"), ("chain", aliases + "alias") })
                {
                    domain.AddDocumentAlias(RegistryPath.Parse(aliases + id), RegistryPath.Parse(destination),
                        versionedResourceType, id != "hidden", _ => "alias");
                }
                _layouts.Add(domain);
                AddPredefinedNode(SystemContext, domain.Root);
                var layout = Layout("Layout", ModelJson);
                _layouts.Add(layout);
                static Dictionary<string, string> Labels(string value) => new(StringComparer.Ordinal) { ["scope"] = value };
                var team = layout.AddGroup("teams", RegistryId.Parse("A:B"), groupType, revision with
                {
                    Description = "Engineering",
                    Documentation = "https://docs.example/team",
                    Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["site"] = "" }
                });
                AddGroupProperty(team, "Region", "west", DataTypeIds.String);
                layout.AddDocumentResource(RegistryPath.Parse("/teams/A%3AB/schemas/same/versions/current"),
                    versionedResourceType, resourceVersionsType, revision with { Labels = Labels("current") },
                    revision with { Labels = Labels("meta") }, false,
                    "latest"u8.ToArray(), _ => "logical", _ => "current", "application/octet-stream");
                layout.AddRetainedVersion(RegistryPath.Parse("/teams/A%3AB/schemas/same/versions/old"),
                    revision with { Name = "Original", Labels = Labels("old") }, "original"u8.ToArray(), _ => "old", "text/plain");
                layout.AddExternalDocumentResource(RegistryPath.Parse("/teams/A%3AB/schemas/external/versions/v1"),
                    versionedResourceType, resourceVersionsType, revision, revision, false,
                    "https://documents.invalid/plant%2Fv1", _ => "logical", _ => "v1", "application/schema+json");
                layout.AddRetainedExternalVersion(RegistryPath.Parse("/teams/A%3AB/schemas/external/versions/v0"),
                    revision, _ => MetadataView, externalReference: new ExpandedNodeId(new NodeId("file-v0", 0),
                        "urn:fixture:documents", server.ServerUris.GetIndexOrAppend("urn:fixture:provider")));
                var raw = Encoding.UTF8.GetBytes(LayoutMetadata);
                layout.AddMetadataResource(RegistryPath.Parse("/teams/A%3AB/metadata/same/versions/only"),
                    metadataResourceType, revision, raw, _ => MetadataView);
                Array.Clear(raw);
                AddPredefinedNode(SystemContext, layout.Root);
            }
            AddPredefinedNode(SystemContext, registryEventType);
            AddPredefinedNode(SystemContext, registryUpdatedEventType);
            AddPredefinedNode(SystemContext, groupCreatedEventType);
            AddPredefinedNode(SystemContext, foreignGroupCreatedEventType);
            if (deployment?.Entities is { } delete)
            {
                var method = new MethodState(group)
                {
                    NodeId = new NodeId("Registry.Group.Delete", NamespaceIndex),
                    BrowseName = new QualifiedName("Delete", EventNamespaceIndex),
                    DisplayName = new LocalizedText("Delete"),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    Executable = true,
                    UserExecutable = true
                };
                method.CreateOrReplaceInputArguments(SystemContext, null).Value =
                    [CreateArgument("ExpectedEpoch", DataTypeIds.UInt32)];
                delete.Bind(group.NodeId, RegistryPath.Parse("/teams/team-a"), method);
                group.AddChild(method);
            }
            if (deployment?.Metadata is { } metadataWriter)
            {
                var replace = new MethodState(group)
                {
                    NodeId = new NodeId("Registry.Group.ReplaceTeam", NamespaceIndex),
                    BrowseName = new QualifiedName("ReplaceTeam", NamespaceIndex),
                    DisplayName = new LocalizedText("ReplaceTeam"),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent,
                    Executable = true,
                    UserExecutable = true
                };
                replace.CreateOrReplaceInputArguments(SystemContext, null).Value =
                    [CreateArgument("ExpectedEpoch", DataTypeIds.UInt32), CreateArgument("Name", DataTypeIds.String)];
                replace.CreateOrReplaceOutputArguments(SystemContext, null).Value =
                    [CreateArgument("Result", DataTypeIds.ByteString)];
                replace.OnCallMethod2Async = async (context, _, owner, inputs, outputs, token) =>
                {
                    if (owner != group.NodeId || inputs.Count != 2 || !inputs[0].TryGetValue(out uint expected) ||
                        !inputs[1].TryGetValue(out string? name)) { return StatusCodes.BadInvalidArgument; }
                    var record = RegistryJson.Parse(new JsonObject { ["name"] = name }.ToJsonString());
                    outputs[0] = await metadataWriter.WriteAsync(context,
                        new(RegistryPath.Parse("/teams/team-a"), record, expected), result =>
                        {
                            var body = RegistryJson.Create(writer =>
                            {
                                writer.WriteStartObject();
                                writer.WriteNumber("status", (uint)result.StatusCode);
                                writer.WriteStartArray("issues");
                                foreach (var issue in result.Issues) { writer.WriteNumberValue((uint)issue); }
                                writer.WriteEndArray();
                                if (result.CoreErrorCode is { } error) { writer.WriteString("error", error); }
                                if (result.TransactionId is { } transaction) { writer.WriteString("transaction", transaction); }
                                writer.WriteEndObject();
                            });
                            return new Variant(ByteString.From(Encoding.UTF8.GetBytes(body.RootElement.GetRawText())));
                        }, token);
                    return ServiceResult.Good;
                };
                group.AddChild(replace);
            }
            if (deployment?.Handler is not null)
            {
                var deploymentType = OpcUaDeploymentAddressSpace.CreateType(SystemContext, "FederationDeploymentType");
                _ = OpcUaDeploymentAddressSpace.Attach(SystemContext, root, deploymentType, "Registry.Deployment", deployment.Handler);
                AddPredefinedNode(SystemContext, deploymentType);
            }
            if (deployment?.Documents is { } documents)
            {
                var mapped = new Dictionary<string, FileState>(StringComparer.Ordinal);
                foreach (var path in new[] { "/teams/g/docs/a", "/teams/g/docs/a/versions/v1", "/teams/g/docs/a/versions/v2",
                    "/teams/g/docs/a/versions/1", "/teams/g/docs/a/versions/v3" })
                {
                    var file = new FileState(null)
                    {
                        NodeId = new NodeId(path, NamespaceIndex),
                        BrowseName = new QualifiedName(path.Split('/')[^1], EventNamespaceIndex),
                        TypeDefinitionId = ObjectTypeIds.FileType
                    };
                    documents.Bind(SystemContext, file, RegistryPath.Parse(path), writable: !path.EndsWith("/v3", StringComparison.Ordinal));
                    mapped.Add(path, file);
                    AddPredefinedNode(SystemContext, file);
                }
                var owner = new BaseObjectState(null)
                {
                    NodeId = new NodeId("/teams/g", NamespaceIndex),
                    BrowseName = new QualifiedName("g", EventNamespaceIndex),
                    TypeDefinitionId = groupType.NodeId
                };
                foreach (var name in new[] { "CreateResource", "GetOrCreateResource", "CreateDocument" })
                {
                    var get = name == "GetOrCreateResource";
                    var method = new MethodState(owner)
                    {
                        NodeId = new NodeId("/teams/g#" + name, NamespaceIndex),
                        BrowseName = new QualifiedName(name, name == "CreateDocument" ? NamespaceIndex : EventNamespaceIndex),
                        DisplayName = new LocalizedText(name),
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        Executable = true, UserExecutable = true
                    };
                    method.CreateOrReplaceInputArguments(SystemContext, null).Value =
                        [CreateArgument("ResourceId", DataTypeIds.String), CreateArgument("VersionId", DataTypeIds.String),
                            CreateArgument("RequestFileOpen", DataTypeIds.Boolean)];
                    var args = new List<Argument>
                    {
                        CreateArgument("ResourceNodeId", DataTypeIds.NodeId), CreateArgument("AssignedVersionId", DataTypeIds.String),
                        CreateArgument("FileHandle", DataTypeIds.UInt32)
                    };
                    if (get) { args.Add(CreateArgument("Created", DataTypeIds.Boolean)); }
                    method.CreateOrReplaceOutputArguments(SystemContext, null).Value = args.ToArray();
                    documents.BindCreation(owner.NodeId, RegistryPath.Parse("/teams/g/docs"), method, get,
                        target => target.ResourceId!.Value == "unallocated" ? null : RegistryId.Parse("a"),
                        target => mapped.GetValueOrDefault(target.ToXid(), mapped["/teams/g/docs/a/versions/v1"]));
                    owner.AddChild(method);
                }
                AddPredefinedNode(SystemContext, owner);
            }
            ConfigureEvents?.Invoke(SystemContext, root, EventNamespaceIndex);
            AddPredefinedNode(SystemContext, root);
            registryRoot = root;
            AddRootNotifier(root);
            if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out var references))
            {
                externalReferences[ObjectIds.ObjectsFolder] = references = [];
            }
            references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, root.NodeId));
            AddReverseReferences(externalReferences);
        }

        public async ValueTask<IReadOnlyList<BaseEventState>> CaptureEventsAsync(
            RegistryEventBatch batch,
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport = null,
            Uri? eventSourceUrl = null,
            CancellationToken cancellationToken = default)
        {
            var reported = new List<BaseEventState>();
            var sink = CreateEventSink(resolver, (notifier, eventState) =>
            {
                reported.Add(eventState);
                onReport?.Invoke(notifier, eventState);
            }, eventSourceUrl);
            await sink.PublishAsync(batch, cancellationToken);
            return reported;
        }

        public ValueTask<int> DeliverEventBatchesAsync(
            RegistryEngine engine,
            RegistryOperationContext context,
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport = null,
            CancellationToken cancellationToken = default) =>
            engine.DeliverEventBatchesAsync(CreateEventSink(resolver, onReport), context,
                cancellationToken: cancellationToken);

        public object? ReadEventField(BaseEventState eventState, string name)
        {
            var property = eventState.FindChild(SystemContext, new QualifiedName(name, eventState.NodeId.NamespaceIndex))
                as BaseDataVariableState;
            return property?.Value is Variant value ? value.AsBoxedObject() : property?.Value;
        }

        private OpcUaRegistryEventSink CreateEventSink(
            IOpcUaRegistryEventRouteResolver resolver,
            Action<NodeState, BaseEventState>? onReport,
            Uri? eventSourceUrl = null) =>
            new(SystemContext, eventSourceUrl ?? new Uri(InProcessRegistryServer.EventSourceUrl, UriKind.Absolute), resolver,
                (context, notifier, eventState) =>
                {
                    onReport?.Invoke(notifier, eventState);
                    notifier.ReportEvent(context, eventState);
                });

        private FileState AddDocumentResource(BaseObjectState group, NodeId node, string resourceId, string groupXid)
        {
            documentContents.Add(resourceId, resourceId == "schema-a" ? InitialWritableDocument.ToArray() : []);
            var document = AddDocumentFile(group, node, resourceId, resourceId);
            var versions = new BaseObjectState(document)
            {
                NodeId = new NodeId(node.IdentifierAsString + ".Versions", NamespaceIndex),
                BrowseName = new QualifiedName("Versions", NamespaceIndex),
                DisplayName = new LocalizedText("Versions"),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = ResourceVersionsType,
            };
            versions.AddReference(ReferenceTypeIds.HasTypeDefinition, false, ResourceVersionsType);
            document.AddChild(versions);
            var exact = AddDocumentFile(versions,
                new NodeId(node.IdentifierAsString + ".Versions.v1", NamespaceIndex), "v1", resourceId);
            if (ConfigureEvents is not null) { OpcUaRegistryEventSink.LinkNotifier(SystemContext, document, exact); }
            AddResourceProperty(exact, "Xid", $"{groupXid}/schemas/{resourceId}/versions/v1");
            if (includeWildcardExtensions)
            {
                AddResourceProperty(exact, "MetaPolicy", "exact-policy");
            }
            return document;
        }

        private FileState AddDocumentFile(BaseObjectState parent, NodeId node, string browseName, string resourceId)
        {
            var file = new FileState(parent)
            {
                NodeId = node,
                BrowseName = new QualifiedName(browseName, NamespaceIndex),
                DisplayName = new LocalizedText(browseName),
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                TypeDefinitionId = ObjectTypeIds.FileType,
            };
            if (browseName == resourceId)
            {
                AddResourceProperty(file, "VersionId", "v1");
            }
            AddResourceProperty(file, "Name", "Schema A");
            if (includeResourceUrlPair)
            {
                AddResourceProperty(file, "ResourceUrl", "opc.tcp://provider.example:4840");
                var domainUrl = new BaseDataVariableState(file)
                {
                    NodeId = new NodeId(node.IdentifierAsString + ".DomainResourceUrl", NamespaceIndex),
                    BrowseName = new QualifiedName("ResourceUrl", EventNamespaceIndex),
                    DisplayName = new LocalizedText("ResourceUrl"),
                    ReferenceTypeId = ReferenceTypeIds.HasProperty,
                    TypeDefinitionId = VariableTypeIds.PropertyType,
                    DataType = DataTypeIds.String,
                    ValueRank = ValueRanks.Scalar,
                    Value = new Variant("domain-value")
                };
                file.AddChild(domainUrl);
            }
            if (includeDataVariableDecoys)
            {
                AddDataVariable(file, "ResourceId", "wrong-resource");
            }
            file.Size = PropertyState<ulong>.With<VariantBuilder>(file, 0UL);
            file.Size.NodeId = new NodeId(node.IdentifierAsString + ".Size", NamespaceIndex);
            file.Size.BrowseName = new QualifiedName(BrowseNames.Size);
            file.Size.DisplayName = new LocalizedText(BrowseNames.Size);
            file.Size.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            file.Size.TypeDefinitionId = VariableTypeIds.PropertyType;
            file.Size.DataType = DataTypeIds.UInt64;
            file.Size.ValueRank = ValueRanks.Scalar;
            file.Size.AccessLevel = AccessLevels.CurrentRead;
            file.Size.UserAccessLevel = AccessLevels.CurrentRead;
            file.Size.OnSimpleReadValue = (ISystemContext _, NodeState _, ref Variant value) =>
            {
                value = new Variant((ulong)documentContents[resourceId].Length);
                return ServiceResult.Good;
            };
            if (includeFileNamedExtension || includeConditionalModel)
            {
                AddResourceProperty(file, "Size", "domain-size", "DomainSize");
                if (includeDataVariableDecoys)
                {
                    AddDataVariable(file, "Size", "wrong-size");
                }
            }
            file.MaxByteStringLength = PropertyState<uint>.With<VariantBuilder>(file, 3u);
            file.MaxByteStringLength.NodeId = new NodeId(node.IdentifierAsString + ".MaxByteStringLength", NamespaceIndex);
            file.MaxByteStringLength.BrowseName = new QualifiedName(BrowseNames.MaxByteStringLength);
            file.MaxByteStringLength.DisplayName = new LocalizedText(BrowseNames.MaxByteStringLength);
            file.MaxByteStringLength.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            file.MaxByteStringLength.TypeDefinitionId = VariableTypeIds.PropertyType;
            file.MaxByteStringLength.DataType = DataTypeIds.UInt32;
            file.MaxByteStringLength.ValueRank = ValueRanks.Scalar;
            file.MaxByteStringLength.AccessLevel = AccessLevels.CurrentRead;
            file.MaxByteStringLength.UserAccessLevel = AccessLevels.CurrentRead;
            file.Open = new OpenMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (ISystemContext _, MethodState _, NodeId _, byte mode, ref uint handle) =>
                {
                    handle = ++nextFileHandle;
                    var stream = (mode & 2) == 0
                        ? new MemoryStream(documentContents[resourceId].ToArray(), writable: false)
                        : new MemoryStream();
                    if ((mode & 8) != 0)
                    {
                        stream.Position = stream.Length;
                    }
                    openFiles.Add(handle, stream);
                    return ServiceResult.Good;
                },
            };
            file.Open.Create(SystemContext, new NodeId(node.IdentifierAsString + ".Open", NamespaceIndex),
                new QualifiedName(BrowseNames.Open), new LocalizedText(BrowseNames.Open), false);
            file.Open.MethodDeclarationId = MethodIds.FileType_Open;

            file.Write = new WriteMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (_, _, _, handle, data) =>
                {
                    if (!openFiles.TryGetValue(handle, out var stream) || !stream.CanWrite)
                    {
                        return new ServiceResult(StatusCodes.BadInvalidState);
                    }

                    var bytes = data.ToArray();
                    if (bytes.Length > 3)
                    {
                        return new ServiceResult(StatusCodes.BadEncodingLimitsExceeded);
                    }
                    stream.Write(bytes, 0, bytes.Length);
                    return ServiceResult.Good;
                },
            };
            file.Write.Create(SystemContext, new NodeId(node.IdentifierAsString + ".Write", NamespaceIndex),
                new QualifiedName(BrowseNames.Write), new LocalizedText(BrowseNames.Write), false);
            file.Write.MethodDeclarationId = MethodIds.FileType_Write;

            file.Read = new ReadMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (ISystemContext _, MethodState _, NodeId _, uint handle, int length,
                    ref ByteString data) =>
                {
                    if (!openFiles.TryGetValue(handle, out var stream) || !stream.CanRead || length <= 0 || length > 3)
                    {
                        return new ServiceResult(StatusCodes.BadInvalidState);
                    }

                    var buffer = new byte[length];
                    var read = stream.Read(buffer, 0, length);
                    data = ByteString.From(buffer.AsSpan(0, read).ToArray());
                    return ServiceResult.Good;
                },
            };
            file.Read.Create(SystemContext, new NodeId(node.IdentifierAsString + ".Read", NamespaceIndex),
                new QualifiedName(BrowseNames.Read), new LocalizedText(BrowseNames.Read), false);
            file.Read.MethodDeclarationId = MethodIds.FileType_Read;

            file.Close = new CloseMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (_, _, _, handle) =>
                {
                    if (!openFiles.Remove(handle, out var stream))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidState);
                    }

                    if (stream.CanWrite)
                    {
                        documentContents[resourceId] = stream.ToArray();
                    }

                    stream.Dispose();
                    return ServiceResult.Good;
                },
            };
            file.Close.Create(SystemContext, new NodeId(node.IdentifierAsString + ".Close", NamespaceIndex),
                new QualifiedName(BrowseNames.Close), new LocalizedText(BrowseNames.Close), false);
            file.Close.MethodDeclarationId = MethodIds.FileType_Close;

            file.SetPosition = new SetPositionMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (_, _, _, handle, position) =>
                {
                    if (!openFiles.TryGetValue(handle, out var stream) || position > (ulong)stream.Length)
                    {
                        return new ServiceResult(StatusCodes.BadInvalidState);
                    }

                    stream.Position = (long)position;
                    return ServiceResult.Good;
                },
            };
            file.SetPosition.Create(SystemContext, new NodeId(node.IdentifierAsString + ".SetPosition", NamespaceIndex),
                new QualifiedName(BrowseNames.SetPosition), new LocalizedText(BrowseNames.SetPosition), false);
            file.SetPosition.MethodDeclarationId = MethodIds.FileType_SetPosition;

            parent.AddChild(file);
            return file;
        }

        private void AddResourceProperty(FileState resource, string name, string value, string? nodeIdName = null)
        {
            var property = PropertyState<string>.With<VariantBuilder>(resource, value);
            property.NodeId = new NodeId($"{resource.NodeId.IdentifierAsString}.{nodeIdName ?? name}", NamespaceIndex);
            property.BrowseName = new QualifiedName(name, NamespaceIndex);
            property.DisplayName = new LocalizedText(name);
            property.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            property.TypeDefinitionId = VariableTypeIds.PropertyType;
            property.DataType = DataTypeIds.String;
            property.ValueRank = ValueRanks.Scalar;
            resource.AddChild(property);
        }

        private void AddDataVariable(BaseObjectState owner, string name, string value)
        {
            var variable = new BaseDataVariableState(owner)
            {
                NodeId = new NodeId($"{owner.NodeId.IdentifierAsString}.Data{name}", NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                TypeDefinitionId = VariableTypeIds.BaseDataVariableType,
                DataType = DataTypeIds.String,
                ValueRank = ValueRanks.Scalar,
                Value = new Variant(value),
            };
            owner.AddChild(variable);
        }

        private void AddResourceCoreProperties(
            BaseObjectState resource,
            string xid,
            string name,
            string? versionId = null)
        {
            AddGroupProperty(resource, "Xid", xid, DataTypeIds.String);
            AddGroupProperty(resource, "Epoch", 1u, DataTypeIds.UInt32);
            AddGroupProperty(resource, "CreatedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(resource, "ModifiedAt",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), DataTypeIds.DateTime);
            AddGroupProperty(resource, "Name", name, DataTypeIds.String);
            if (versionId is not null)
            {
                AddGroupProperty(resource, "VersionId", versionId, DataTypeIds.String);
            }
        }

        private void AddGroupProperty(BaseObjectState group, string name, string value, NodeId dataType) =>
            AddGroupProperty(group, name, new Variant(value), dataType);

        private void AddGroupProperty(BaseObjectState group, string name, uint value, NodeId dataType) =>
            AddGroupProperty(group, name, Variant.From(value), dataType);

        private void AddGroupProperty(BaseObjectState group, string name, DateTime value, NodeId dataType) =>
            AddGroupProperty(group, name, Variant.From(value), dataType);

        private void AddGroupProperty(BaseObjectState group, string name, Variant value, NodeId dataType,
            bool writable = false)
        {
            var property = new BaseDataVariableState(group)
            {
                NodeId = new NodeId($"{group.NodeId.IdentifierAsString}.{name}", NamespaceIndex),
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                TypeDefinitionId = VariableTypeIds.PropertyType,
                DataType = dataType,
                ValueRank = ValueRanks.Scalar,
                Value = value,
            };
            if (writable)
            {
                property.AccessLevel = AccessLevels.CurrentReadOrWrite;
                property.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            }
            group.AddChild(property);
        }

        private FileState AddReadOnlyFile(
            BaseObjectState parent,
            NodeId nodeId,
            string browseName,
            byte[] contents,
            NodeId? typeDefinitionId = null)
        {
            var file = new FileState(parent)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName(browseName, NamespaceIndex),
                DisplayName = new LocalizedText(browseName),
                ReferenceTypeId = typeDefinitionId.HasValue ? ReferenceTypeIds.Organizes : ReferenceTypeIds.HasComponent,
                TypeDefinitionId = typeDefinitionId ?? ObjectTypeIds.FileType,
            };
            file.Size = PropertyState<ulong>.With<VariantBuilder>(file, (ulong)contents.Length);
            file.Size.NodeId = new NodeId(nodeId.IdentifierAsString + ".Size", NamespaceIndex);
            file.Size.BrowseName = new QualifiedName(BrowseNames.Size);
            file.Size.DisplayName = new LocalizedText(BrowseNames.Size);
            file.Size.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            file.Size.TypeDefinitionId = VariableTypeIds.PropertyType;
            file.Size.DataType = DataTypeIds.UInt64;
            file.Size.ValueRank = ValueRanks.Scalar;
            file.Size.AccessLevel = AccessLevels.CurrentRead;
            file.Size.UserAccessLevel = AccessLevels.CurrentRead;
            file.Open = new OpenMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (ISystemContext _, MethodState _, NodeId _, byte mode, ref uint handle) =>
                {
                    if (mode != 1)
                    {
                        return new ServiceResult(StatusCodes.BadNotSupported);
                    }

                    handle = ++nextFileHandle;
                    openFiles.Add(handle, new MemoryStream(contents.ToArray(), writable: false));
                    return ServiceResult.Good;
                },
            };
            file.Open.Create(SystemContext, new NodeId($"{nodeId.IdentifierAsString}.Open", NamespaceIndex),
                new QualifiedName(BrowseNames.Open), new LocalizedText(BrowseNames.Open), false);
            file.Open.MethodDeclarationId = MethodIds.FileType_Open;
            file.Read = new ReadMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (ISystemContext _, MethodState _, NodeId _, uint handle, int length,
                    ref ByteString data) =>
                {
                    if (!openFiles.TryGetValue(handle, out var stream) || !stream.CanRead || length <= 0)
                    {
                        return new ServiceResult(StatusCodes.BadInvalidState);
                    }

                    var buffer = new byte[length];
                    var read = stream.Read(buffer, 0, length);
                    data = ByteString.From(buffer.AsSpan(0, read).ToArray());
                    return ServiceResult.Good;
                },
            };
            file.Read.Create(SystemContext, new NodeId($"{nodeId.IdentifierAsString}.Read", NamespaceIndex),
                new QualifiedName(BrowseNames.Read), new LocalizedText(BrowseNames.Read), false);
            file.Read.MethodDeclarationId = MethodIds.FileType_Read;
            file.Close = new CloseMethodState(file)
            {
                Executable = true,
                UserExecutable = true,
                OnCall = (_, _, _, handle) =>
                {
                    if (!openFiles.Remove(handle, out var stream))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidState);
                    }

                    stream.Dispose();
                    return ServiceResult.Good;
                },
            };
            file.Close.Create(SystemContext, new NodeId($"{nodeId.IdentifierAsString}.Close", NamespaceIndex),
                new QualifiedName(BrowseNames.Close), new LocalizedText(BrowseNames.Close), false);
            file.Close.MethodDeclarationId = MethodIds.FileType_Close;
            parent.AddChild(file);
            return file;
        }

        private uint OpenDocumentForWrite(string resourceId = "schema-a")
        {
            uint handle = ++nextFileHandle;
            var stream = new MemoryStream();
            stream.Write(documentContents[resourceId]);
            stream.Position = 0;
            openFiles.Add(handle, stream);
            return handle;
        }

        private void AddAttributeMethods(BaseObjectState target)
        {
            AddMethod(target, "AddAttribute",
                [
                    CreateArgument("key", DataTypeIds.String),
                    CreateArgument("value", DataTypeIds.String),
                    CreateArgument("expectedEpoch", DataTypeIds.UInt32),
                ],
                [],
                (_, _, inputs, _) =>
                {
                    if (!IsExpectedAttributeCall(target, "AddAttribute", inputs))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    AttributeMethodInvocations++;
                    return ServiceResult.Good;
                });
            AddMethod(target, "RemoveAttribute",
                [
                    CreateArgument("key", DataTypeIds.String),
                    CreateArgument("expectedEpoch", DataTypeIds.UInt32),
                ],
                [],
                (_, _, inputs, _) =>
                {
                    if (!IsExpectedAttributeCall(target, "RemoveAttribute", inputs))
                    {
                        return new ServiceResult(StatusCodes.BadInvalidArgument);
                    }

                    AttributeMethodInvocations++;
                    return ServiceResult.Good;
                });
        }

        private static bool IsExpectedResourceCall(ArrayOf<Variant> inputs) =>
            inputs.Count == 3 &&
            inputs[0].TryGetValue(out string? resourceId) && resourceId == "schema-a" &&
            inputs[1].TryGetValue(out string? versionId) && versionId is "" or "v1" &&
            inputs[2].TryGetValue(out bool _);

        private bool IsExpectedAttributeCall(BaseObjectState target, string method, ArrayOf<Variant> inputs)
        {
            bool isMeta = target.NodeId == MetaLabelsNode;
            string expectedKey = isMeta ? "region" : "team";
            uint expectedEpoch = method == "AddAttribute" ? (isMeta ? 3u : 1u) : (isMeta ? 4u : 2u);
            if (method == "AddAttribute")
            {
                string expectedValue = isMeta ? "west" : "alpha";
                return inputs.Count == 3 &&
                    inputs[0].TryGetValue(out string? key) && key == expectedKey &&
                    inputs[1].TryGetValue(out string? value) && value == expectedValue &&
                    inputs[2].TryGetValue(out uint epoch) && epoch == expectedEpoch;
            }

            return inputs.Count == 2 &&
                inputs[0].TryGetValue(out string? removeKey) && removeKey == expectedKey &&
                inputs[1].TryGetValue(out uint removeEpoch) && removeEpoch == expectedEpoch;
        }

        private void AddMethod(BaseObjectState target, string name, Argument[] inputs, Argument[] outputs,
            GenericMethodCalledEventHandler onCall)
        {
            var methodId = new NodeId($"{target.NodeId.IdentifierAsString}.{name}", NamespaceIndex);
            var method = new MethodState(target)
            {
                NodeId = methodId,
                BrowseName = new QualifiedName(name, NamespaceIndex),
                DisplayName = new LocalizedText(name),
                ReferenceTypeId = ReferenceTypeIds.HasComponent,
                Executable = true,
                UserExecutable = true,
                OnCallMethod = onCall,
            };
            if (inputs.Length > 0)
            {
                method.CreateOrReplaceInputArguments(SystemContext, null).Value = inputs;
            }
            if (outputs.Length > 0)
            {
                method.CreateOrReplaceOutputArguments(SystemContext, null).Value = outputs;
            }
            target.AddChild(method);
        }

        private static Argument CreateArgument(string name, NodeId dataType) =>
            new()
            {
                Name = name,
                DataType = dataType,
                ValueRank = ValueRanks.Scalar,
            };

        private void AddEventField(BaseObjectTypeState eventType, string name, NodeId dataType,
            int valueRank = ValueRanks.Scalar)
        {
            var field = new BaseDataVariableState(eventType);
            if (dataType == DataTypeIds.UInt32)
            {
                field.Value = 0u;
            }
            else if (valueRank == ValueRanks.OneDimension)
            {
                field.Value = new Variant(Array.Empty<string>());
            }
            else
            {
                field.Value = string.Empty;
            }

            field.NodeId = new NodeId($"{eventType.BrowseName.Name}.{name}", EventNamespaceIndex);
            field.BrowseName = new QualifiedName(name, EventNamespaceIndex);
            field.DisplayName = new LocalizedText(name);
            field.ReferenceTypeId = ReferenceTypeIds.HasProperty;
            field.TypeDefinitionId = VariableTypeIds.PropertyType;
            field.DataType = dataType;
            field.ValueRank = valueRank;
            eventType.AddChild(field);
        }
    }
}
