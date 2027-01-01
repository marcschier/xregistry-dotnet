// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Security.Claims;
using Opc.Ua;
using TUnit.Assertions;
using TUnit.Core;
using XRegistry.Bindings.OpcUa;
using XRegistry.Bindings.OpcUa.Server;
using XRegistry.Federation;
using XRegistry.Server;

namespace XRegistry.OpcUa.Tests;

public sealed class OpcUaDeploymentMethodHandlerTests
{
    [Test]
    public async Task ServerHandlerSeparatesUnauthorizedCallsFromTypedDeploymentOperationErrors()
    {
        var staging = Directory.CreateTempSubdirectory("xregistry-ua-deployment-handler-");
        try
        {
            var group = RegistryPath.Parse("/gs/g");
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r"}}}}}"""))
            }, new InMemoryRegistryPersistence(), new TestPolicy());
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(caller));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "opcua-deploy/1:test",
                StagingDirectory = staging.FullName,
                MaxChunkBytes = 2
            });
            _ = await receiver.ProvisionGrantAsync(new("deployer", group, "rs", ["r"], []));
            var principal = new OpcUaDeploymentPrincipal("deployer", caller);
            var handler = new OpcUaDeploymentMethodHandler(receiver,
                (_, _) => throw new InvalidOperationException("An unauthenticated Call must not reach the resolver."), 4096);
            var context = new SystemContext(DefaultTelemetry.Create(static _ => { }))
            {
                NamespaceUris = new NamespaceTable(["http://opcfoundation.org/UA/", "http://opcfoundation.org/UA/RegistryFederation/", "urn:test:registry"])
            };
            var registry = new BaseObjectState(null) { NodeId = new NodeId("registry", 2) };
            var type = OpcUaDeploymentAddressSpace.CreateType(context, "deployment-type");
            await Assert.That(type.SuperTypeId).IsEqualTo(ObjectTypeIds.BaseObjectType);
            await Assert.That(type.ReferenceExists(ReferenceTypeIds.HasSubtype, true, ObjectTypeIds.BaseObjectType)).IsTrue();
            var deployment = OpcUaDeploymentAddressSpace.Attach(context, registry, type, "deployment", handler);
            await Assert.That(deployment.TypeDefinitionId).IsEqualTo(type.NodeId);
            await Assert.That(deployment.ReferenceTypeId).IsEqualTo(ReferenceTypeIds.HasComponent);
            await Assert.That(deployment.BrowseName).IsEqualTo(new QualifiedName("Deployment", 1));
            var children = new List<BaseInstanceState>();
            deployment.GetChildren(context, children);
            var methods = children.OfType<MethodState>().ToDictionary(
                static child => child.BrowseName.Name ?? throw new InvalidOperationException("The generated Method has no name."),
                StringComparer.Ordinal);
            await Assert.That(methods.Keys.ToArray()).IsEquivalentTo(
                ["GetLimits", "InspectTarget", "Begin", "InspectStage", "Append", "Commit", "Abort"],
                StringComparer.Ordinal);
            await Assert.That(methods["InspectTarget"].InputArguments!.Value[1].ValueRank).IsEqualTo(ValueRanks.OneDimension);
            var append = methods["Append"].InputArguments!.Value;
            await Assert.That(append[0].DataType).IsEqualTo(DataTypeIds.String);
            await Assert.That(append[1].DataType).IsEqualTo(DataTypeIds.UInt64);
            await Assert.That(append[2].DataType).IsEqualTo(DataTypeIds.ByteString);
            foreach (var native in methods.Values)
            {
                await Assert.That(native.BrowseName.NamespaceIndex).IsEqualTo((ushort)1);
                await Assert.That(native.OutputArguments!.Value[0].DataType).IsEqualTo(DataTypeIds.StatusCode);
                await Assert.That(native.OutputArguments!.Value[1].DataType).IsEqualTo(DataTypeIds.String);
            }
            _ = await Assert.That(() => OpcUaDeploymentAddressSpace.Attach(context, registry, type, "other", handler))
                .Throws<ArgumentException>();
            var objectId = deployment.NodeId;
            var method = methods["GetLimits"];
            var outputs = new List<Variant>();
            var call = method.OnCallMethod2Async ?? throw new InvalidOperationException("The deployment Method was not bound.");
            var wrongObject = await call(context, method, new NodeId("other", 1), [], outputs, CancellationToken.None);
            await Assert.That(wrongObject.StatusCode).IsEqualTo(StatusCodes.BadMethodInvalid);
            var denied = await call(context, method, objectId, [], outputs, CancellationToken.None);
            await Assert.That(denied.StatusCode).IsEqualTo(StatusCodes.BadUserAccessDenied);
            await Assert.That(outputs.Count).IsEqualTo(0);

            var badType = await handler.ExecuteAuthorizedAsync("Append", [new Variant("stage"), new Variant(0u),
                new Variant(new ByteString(new byte[] { 1 }))], outputs, principal, CancellationToken.None);
            await Assert.That(badType.StatusCode).IsEqualTo(StatusCodes.BadInvalidArgument);
            await Assert.That(outputs.Count).IsEqualTo(0);
            var oversized = new DeploymentRequest.Append("stage", 0, new byte[] { 1, 2, 3 });
            var (_, chunk) = OpcUaDeploymentMethodCodec.Encode(oversized, new(), 3);
            var result = await handler.ExecuteAuthorizedAsync("Append", chunk, outputs, principal, CancellationToken.None);
            var error = (HttpsDeploymentReply.Error)OpcUaDeploymentMethodCodec.Decode(oversized, result.StatusCode, outputs, new());
            await Assert.That(error.Code).IsEqualTo("limit_exceeded");
            await Assert.That(error.NextOffset).IsNull();
            await Assert.That(outputs[0].TryGetValue(out StatusCode status) && status == StatusCodes.BadEncodingLimitsExceeded).IsTrue();

            var limitsCall = await handler.ExecuteAuthorizedAsync("GetLimits", [], outputs, principal, CancellationToken.None);
            var limits = (HttpsDeploymentReply.Limits)OpcUaDeploymentMethodCodec.Decode(new DeploymentRequest.Limits(),
                limitsCall.StatusCode, outputs, new());
            await Assert.That(limits.MaxChunkBytes).IsEqualTo(2UL);

            const string errorResult = """{"error":{"code":"limit_exceeded"}}""";
            var bounded = new OpcUaDeploymentMethodHandler(receiver, (_, _) => throw new InvalidOperationException(), errorResult.Length);
            var sizeFailure = await bounded.ExecuteAuthorizedAsync("GetLimits", [], outputs, principal, CancellationToken.None);
            await Assert.That(sizeFailure.StatusCode).IsEqualTo(StatusCodes.Good);
            await Assert.That(outputs[0].TryGetValue(out StatusCode size) && size == StatusCodes.BadEncodingLimitsExceeded).IsTrue();
            await Assert.That(outputs[1].TryGetValue(out string? text) && text == errorResult).IsTrue();
            var oversizedError = await bounded.ExecuteAuthorizedAsync("Commit",
                [new Variant("stage"), new Variant("token"), new Variant("[]")], outputs, principal, CancellationToken.None);
            await Assert.That(oversizedError.StatusCode).IsEqualTo(StatusCodes.Good);
            await Assert.That(outputs[0].TryGetValue(out size) && size == StatusCodes.BadEncodingLimitsExceeded).IsTrue();
            await Assert.That(outputs[1].TryGetValue(out text) && text == errorResult).IsTrue();
            var tooSmall = new OpcUaDeploymentMethodHandler(receiver, (_, _) => throw new InvalidOperationException(), errorResult.Length - 1);
            var noReply = await tooSmall.ExecuteAuthorizedAsync("GetLimits", [], outputs, principal, CancellationToken.None);
            await Assert.That(noReply.StatusCode).IsEqualTo(StatusCodes.BadEncodingLimitsExceeded);
            await Assert.That(outputs.Count).IsEqualTo(0);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CommitChecksNegotiatedCapacityBeforePublicationAndNeverGuessesTheOutcome(bool loseReceipt)
    {
        var staging = Directory.CreateTempSubdirectory("xregistry-ua-deployment-commit-");
        try
        {
            var group = RegistryPath.Parse("/gs/g");
            var target = RegistryPath.Parse("/gs/g/rs/r/versions/v");
            var persistence = new ReceiptLossPersistence();
            var engine = new RegistryEngine(new RegistryEngineOptions
            {
                RegistryId = "registry",
                PublicRoot = new("https://registry.example.test"),
                Model = RegistryModel.Compile(RegistryJson.Parse(
                    """{"groups":{"gs":{"singular":"g","resources":{"rs":{"singular":"r","hasdocument":false}}}}}"""))
            }, persistence, new TestPolicy());
            var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "deployer")], "test"));
            await engine.ExecuteAsync(new(RegistryAction.Replace, group) { Metadata = RegistryJson.Parse("{}") }, new(caller));
            using var receiver = new HttpsDeploymentReceiver(engine, new()
            {
                Registry = "registry",
                Binding = "opcua-deploy/1:test",
                StagingDirectory = staging.FullName
            });
            _ = await receiver.ProvisionGrantAsync(new("deployer", group, "rs", ["r"], []));
            var principal = new OpcUaDeploymentPrincipal("deployer", caller);
            var handler = new OpcUaDeploymentMethodHandler(receiver, (_, _) => ValueTask.FromResult<OpcUaDeploymentPrincipal?>(principal), 4096);
            var outputs = new List<Variant>();
            var observed = (HttpsDeploymentReply.Inspection)await Send(new DeploymentRequest.InspectTarget(target, []));
            var stage = (HttpsDeploymentReply.Stage)await Send(new DeploymentRequest.Begin(target, DeploymentMode.Create, null));
            var commit = new DeploymentRequest.Commit(stage.Id, observed.Token!, RegistryJson.Parse("{}").RootElement);
            var (_, arguments) = OpcUaDeploymentMethodCodec.Encode(commit, new(), 1024);
            const string success = """{"outcome":"created","target":"/gs/g/rs/r/versions/v","epoch":"0","descriptor":null}""";
            using var before = await persistence.ReadSnapshotAsync();
            var rejected = await handler.ExecuteAuthorizedAsync("Commit", arguments, outputs, principal, CancellationToken.None,
                success.Length - 1);
            await Assert.That(rejected.StatusCode).IsEqualTo(StatusCodes.Good);
            await Assert.That(outputs[0].TryGetValue(out StatusCode status) && status == StatusCodes.BadEncodingLimitsExceeded).IsTrue();
            await Assert.That(OpcUaDeploymentMethodCodec.Decode(commit, rejected.StatusCode, outputs, new(), stage))
                .IsEqualTo(new HttpsDeploymentReply.Error("limit_exceeded", null, null, null));
            using var unchanged = await persistence.ReadSnapshotAsync();
            await Assert.That(unchanged.Generation).IsEqualTo(before.Generation);
            await Assert.That(unchanged.Find(target.ToXid())).IsNull();
            await Assert.That(await Send(new DeploymentRequest.InspectStage(target, stage.Id))).IsEqualTo(stage);

            persistence.LoseNextReceipt = loseReceipt;
            var call = await handler.ExecuteAuthorizedAsync("Commit", arguments, outputs, principal, CancellationToken.None, success.Length);
            if (loseReceipt)
            {
                await Assert.That(call.StatusCode).IsEqualTo(StatusCodes.BadUnexpectedError);
                await Assert.That(outputs.Count).IsEqualTo(0);
            }
            else
            {
                await Assert.That(call.StatusCode).IsEqualTo(StatusCodes.Good);
                await Assert.That(outputs[0].TryGetValue(out StatusCode operation) && operation == StatusCodes.Good).IsTrue();
                await Assert.That(outputs[1].TryGetValue(out string? result)).IsTrue();
                await Assert.That(result).IsEqualTo(success);
            }
            await Assert.That(await Send(new DeploymentRequest.Abort(target, stage.Id))).IsEqualTo(new HttpsDeploymentReply.Aborted(false));
            var inspection = (HttpsDeploymentReply.Inspection)await Send(new DeploymentRequest.InspectTarget(target, []));
            await Assert.That(inspection.State).IsEqualTo("version_present");

            async ValueTask<HttpsDeploymentReply> Send(DeploymentRequest request)
            {
                var (name, input) = OpcUaDeploymentMethodCodec.Encode(request, new(), 1024);
                var response = await handler.ExecuteAuthorizedAsync(name, input, outputs, principal, CancellationToken.None);
                return OpcUaDeploymentMethodCodec.Decode(request, response.StatusCode, outputs, new());
            }
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    internal sealed class ReceiptLossPersistence : IRegistryPersistence
    {
        private readonly InMemoryRegistryPersistence _store = new();
        public bool LoseNextReceipt { get; set; }
        public bool IsReadOnly => false;
        public ValueTask<IRegistrySnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default) =>
            _store.ReadSnapshotAsync(cancellationToken);

        public async ValueTask<IRegistryCommit> PrepareAsync(long expectedGeneration, IReadOnlyList<RegistryMutation> mutations,
            CancellationToken cancellationToken = default)
        {
            var candidate = await _store.PrepareAsync(expectedGeneration, mutations, cancellationToken);
            if (!LoseNextReceipt) { return candidate; }
            LoseNextReceipt = false;
            return new LostReceipt(candidate);
        }

        private sealed class LostReceipt(IRegistryCommit inner) : IRegistryCommit
        {
            public async ValueTask<long> CommitAsync(CancellationToken cancellationToken = default)
            {
                _ = await inner.CommitAsync(cancellationToken);
                throw new RegistryCommitOutcomeUnknownException("The fixture lost the publication receipt.");
            }

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class TestPolicy : IRegistryAuthorizationPolicy
    {
        public ValueTask<bool> AuthorizeAsync(ClaimsPrincipal caller, RegistryAccess access, RegistryPath path,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }
}
